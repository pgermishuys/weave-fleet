// Everything the app keeps about one session: the conversation (the web client's reducer), the pages the agent showed,
// the asks waiting on you, its terminals and what fills its context. One subscription to the machine's hub feeds it,
// however many screens show the session (the session screen and a page beside it share it). Screens read `view` and
// call the actions; the store reads again after a reconnect and changes itself from the session's events.
import { applyDomainEvent, createSessionStreamState, type SessionStreamState } from "@fleet/lib/domain-event-reducer";
import { isCanvasEvent, isTerminalEvent, type DomainEvent } from "@fleet/lib/domain-events";
import type { ContextBreakdown } from "@fleet/lib/context-breakdown";
import type { SessionSnapshot } from "@fleet/lib/session-snapshot";
import type { PermissionAsk } from "./api";
import { applyCanvasEvent, pagesFromCanvases, type SessionPage } from "./pages";
import { Resource, type ResourceState } from "./resource";
import type { TerminalSummary } from "./terminal-core";

/** What the store needs from the machine's api. */
export interface SessionApi {
  canvases: (sessionId: string) => Promise<Parameters<typeof pagesFromCanvases>[0]>;
  permissions: (sessionId: string) => Promise<PermissionAsk[]>;
  terminals: (sessionId: string) => Promise<TerminalSummary[]>;
  openTerminal: (sessionId: string, cols: number, rows: number) => Promise<TerminalSummary>;
  closeTerminal: (sessionId: string, terminalId: string) => Promise<unknown>;
  contextBreakdown: (sessionId: string) => Promise<ContextBreakdown | null>;
}

/** What it needs from the machine's hub. */
export interface SessionHub {
  subscribeSession(sessionId: string, onSnapshot: (snapshot: SessionSnapshot) => void, onEvent: (event: DomainEvent) => void): () => void;
}

export interface SessionView {
  /** Null until the first snapshot. */
  stream: SessionStreamState | null;
  title: string;
  pages: SessionPage[];
  permissions: PermissionAsk[];
  terminals: ResourceState<TerminalSummary[]>;
  breakdown: ResourceState<ContextBreakdown | null>;
}

/** Runs `run` before the next frame; returns a cancel. Events are applied once per frame, as the web client does. */
type Schedule = (run: () => void) => () => void;
const nextFrame: Schedule = (run) => {
  const id = requestAnimationFrame(run);
  return () => cancelAnimationFrame(id);
};

export class SessionStore {
  readonly pages: Resource<SessionPage[]>;
  readonly permissions: Resource<PermissionAsk[]>;
  readonly terminals: Resource<TerminalSummary[]>;
  readonly breakdown: Resource<ContextBreakdown | null>;
  private stream: SessionStreamState | null = null;
  private title = "";
  private view: SessionView;
  private listeners = new Set<() => void>();
  private unsubscribe: (() => void) | null = null;
  private pending: DomainEvent[] = [];
  private cancelFrame: (() => void) | null = null;

  constructor(
    readonly sessionId: string,
    private hub: () => SessionHub | undefined,
    private api: () => SessionApi | undefined,
    private schedule: Schedule = nextFrame,
  ) {
    const call = <T>(read: (api: SessionApi) => Promise<T>) => () => {
      const api = this.api();
      return api ? read(api) : Promise.reject(new Error("The machine isn't connected."));
    };
    const changed = () => this.publish();
    this.pages = new Resource(call(async (api) => pagesFromCanvases(await api.canvases(sessionId))), changed);
    this.permissions = new Resource(call((api) => api.permissions(sessionId)), changed);
    this.terminals = new Resource(call((api) => api.terminals(sessionId)), changed);
    this.breakdown = new Resource(call((api) => api.contextBreakdown(sessionId)), changed);
    this.view = this.makeView();
  }

  subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener);
    if (this.listeners.size === 1) this.start();
    return () => {
      this.listeners.delete(listener);
      if (this.listeners.size === 0) this.stop();
    };
  };

  /** The same object until something changes, as useSyncExternalStore needs. */
  snapshot = (): SessionView => this.view;

  /** Opens a shell in the session's folder; it's in `terminals` when this resolves. */
  async openTerminal(cols: number, rows: number): Promise<TerminalSummary> {
    const api = this.api();
    if (!api) throw new Error("The machine isn't connected.");
    const created = await api.openTerminal(this.sessionId, cols, rows);
    this.terminals.update((list) => (list ?? []).some((t) => t.id === created.id) ? list ?? [] : [...(list ?? []), created]);
    return created;
  }

  /** Ends a shell. It goes from the list at once; if the machine refuses, the list is read again. */
  async closeTerminal(terminalId: string): Promise<void> {
    this.terminals.update((list) => (list ?? []).filter((t) => t.id !== terminalId));
    try {
      await this.api()?.closeTerminal(this.sessionId, terminalId);
    } catch (error) {
      void this.terminals.load();
      throw error;
    }
  }

  private start() {
    const hub = this.hub();
    if (!hub) return;
    this.unsubscribe = hub.subscribeSession(this.sessionId, (snapshot) => this.onSnapshot(snapshot), (event) => this.onEvent(event));
    // What a screen showed before is shown at once and read again; the asks and pages are always wanted.
    void this.pages.load();
    void this.permissions.load();
    this.terminals.refresh();
    this.breakdown.refresh();
  }

  private stop() {
    this.unsubscribe?.();
    this.unsubscribe = null;
    this.cancelFrame?.();
    this.cancelFrame = null;
    this.pending = [];
  }

  /** The first snapshot, and every one after a reconnect: events may have been missed, so the rest is read again. */
  private onSnapshot(snapshot: SessionSnapshot) {
    this.pending = [];
    this.stream = createSessionStreamState(snapshot);
    this.title = snapshot.session.title;
    this.publish();
    if (this.pages.state.value !== undefined) void this.pages.load();
    if (this.permissions.state.value !== undefined) void this.permissions.load();
    this.terminals.refresh();
  }

  private onEvent(event: DomainEvent) {
    if (event.type.startsWith("permission.")) void this.permissions.load();
    if (isCanvasEvent(event)) this.pages.update((pages) => applyCanvasEvent(pages ?? [], event));
    if (isTerminalEvent(event) && event.payload.sessionId === this.sessionId) {
      const { terminalId, title } = event.payload;
      this.terminals.update((list) => {
        const current = list ?? [];
        if (event.type === "terminal.closed") return current.filter((t) => t.id !== terminalId);
        return current.some((t) => t.id === terminalId) ? current : [...current, { id: terminalId, title, status: "running", createdAt: new Date().toISOString() }];
      });
    }
    this.pending.push(event);
    this.cancelFrame ??= this.schedule(() => this.flush());
  }

  private flush() {
    this.cancelFrame = null;
    const events = this.pending.splice(0);
    if (!this.stream || events.length === 0) return;
    const before = this.stream.sessionStatus;
    let next = this.stream;
    for (const event of events) {
      try {
        next = applyDomainEvent(next, event);
      } catch (error) {
        console.warn(`Skipped a ${event.type} event:`, error);
      }
    }
    this.stream = next;
    this.publish();
    // A status change may bring an ask or settle one.
    if (next.sessionStatus !== before) void this.permissions.load();
    // A turn ending changes what fills the context window; Usage shows it without a pull.
    if (events.some((e) => e.type === "turn.ended")) this.breakdown.refresh();
  }

  private makeView(): SessionView {
    return {
      stream: this.stream,
      title: this.title,
      pages: this.pages.state.value ?? [],
      permissions: this.permissions.state.value ?? [],
      terminals: this.terminals.state,
      breakdown: this.breakdown.state,
    };
  }

  private publish() {
    this.view = this.makeView();
    for (const listener of this.listeners) listener();
  }
}
