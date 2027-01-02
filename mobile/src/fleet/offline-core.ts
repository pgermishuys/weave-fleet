// What the phone keeps on its own disk so that what it has already shown opens again without the machine: each
// machine's sessions list, the conversations and pages lists you've opened, and what pages kept of their state. It's a
// copy, never the truth: whatever the machine says next replaces it. No React Native in here; offline.ts gives it the
// disk.
import type { SessionStreamState } from "@fleet/lib/domain-event-reducer";
import type { SessionListItem } from "./api";
import type { SessionPage } from "./pages";
import type { ProjectSummary } from "./projects-core";

/** Files by name, as offline.ts keeps them in the app's own folder. */
export interface Disk {
  read(name: string): Promise<string | null>;
  write(name: string, text: string): Promise<void>;
  remove(name: string): Promise<void>;
}

export interface SavedList {
  items: SessionListItem[];
  projects: ProjectSummary[] | null;
}

export interface SavedSession {
  title: string;
  stream: SessionStreamState;
  /** Where the next older page starts. Null with `hasMore` true when the copy was cut short: where it starts is lost. */
  cursor: string | null;
  hasMore: boolean;
  pages: SessionPage[] | null;
}

/** The most conversations kept; opening another forgets the one opened longest ago. */
export const MAX_SESSIONS = 40;
/** The most messages kept of one conversation, the newest. */
export const MAX_MESSAGES = 600;
/** How long a change waits before it's written, so a streaming turn writes now and then, not every frame. */
export const WRITE_DELAY_MS = 1500;

const VERSION = 1;
const INDEX = "sessions-index";
const PAGE_STATES = "page-states";
const OUTBOX = "outbox";
const PROJECT_OUTBOX = "project-outbox";
const SESSION_OUTBOX = "session-outbox";
const MAX_PAGE_STATES = 30;

/** A file name for a key: ids are uuids and hex, but nothing from a machine should become a path. */
export function fileName(key: string): string {
  return key.replace(/[^A-Za-z0-9_-]/g, "_") + ".json";
}

/** The copy of a conversation to keep: at most the newest MAX_MESSAGES, and no cursor once it cut some. */
export function sessionToSave(saved: SavedSession): SavedSession {
  const messages = saved.stream.messages;
  if (messages.length <= MAX_MESSAGES) return saved;
  return { ...saved, stream: { ...saved.stream, messages: messages.slice(-MAX_MESSAGES) }, cursor: null, hasMore: true };
}

type Schedule = (run: () => void, ms: number) => () => void;
interface Waiting {
  text: () => string;
  after?: () => void;
  cancel: () => void;
}
const later: Schedule = (run, ms) => {
  const id = setTimeout(run, ms);
  return () => clearTimeout(id);
};

export class OfflineStore {
  private waiting = new Map<string, Waiting>();
  /** Session key → when it was last written, oldest first; read from disk on first use. */
  private index: Promise<Map<string, number>> | null = null;
  private pageStates: Record<string, unknown> | null = null;
  private outboxWrites: Promise<void> = Promise.resolve();

  constructor(private disk: Disk, private schedule: Schedule = later, private now: () => number = Date.now) {}

  // ─── Sessions lists ───────────────────────────────────────────────────────

  readList(machineId: string): Promise<SavedList | null> {
    return this.read<SavedList>(`list-${machineId}`);
  }

  saveList(machineId: string, list: SavedList): void {
    this.writeSoon(`list-${machineId}`, () => list);
  }

  // ─── Conversations ────────────────────────────────────────────────────────

  readSession(machineId: string, sessionId: string): Promise<SavedSession | null> {
    return this.read<SavedSession>(sessionKey(machineId, sessionId));
  }

  /** `saved` is called when the write happens, so a burst of changes is copied once. */
  saveSession(machineId: string, sessionId: string, saved: () => SavedSession): void {
    const key = sessionKey(machineId, sessionId);
    this.writeSoon(key, () => sessionToSave(saved()), () => void this.touch(key));
  }

  // ─── Pages' own state ─────────────────────────────────────────────────────

  async readPageStates(): Promise<Record<string, unknown>> {
    this.pageStates ??= (await this.read<Record<string, unknown>>(PAGE_STATES)) ?? {};
    return this.pageStates;
  }

  /** What a page asked Fleet to keep (fleet:page-state), the newest MAX_PAGE_STATES pages. */
  async savePageState(pageId: string, state: unknown): Promise<void> {
    const states = { ...(await this.readPageStates()) };
    delete states[pageId];
    states[pageId] = state;
    const ids = Object.keys(states);
    for (const id of ids.slice(0, Math.max(0, ids.length - MAX_PAGE_STATES))) delete states[id];
    this.pageStates = states;
    this.writeSoon(PAGE_STATES, () => states);
  }

  /** The machine was removed from this phone: what the phone kept of it goes too. */
  async forgetMachine(machineId: string): Promise<void> {
    const list = `list-${machineId}`;
    const prefix = sessionKey(machineId, "");
    for (const [key, w] of this.waiting) if (key === list || key.startsWith(prefix)) { w.cancel(); this.waiting.delete(key); }
    const index = await this.loadIndex();
    const gone = [list, ...[...index.keys()].filter((key) => key.startsWith(prefix))];
    for (const key of gone) {
      index.delete(key);
      await this.disk.remove(fileName(key)).catch(() => {});
    }
    await this.write(INDEX, JSON.stringify({ v: VERSION, value: [...index.entries()] }));
  }

  // ─── Messages waiting to be sent ──────────────────────────────────────────

  async readOutbox<T>(): Promise<T[]> {
    return (await this.read<T[]>(OUTBOX)) ?? [];
  }

  /** Written at once, each write after the last: a message you sent mustn't wait to be kept. */
  saveOutbox(messages: readonly unknown[]): Promise<void> {
    return this.writeNow(OUTBOX, messages);
  }

  // ─── Projects waiting to be made ──────────────────────────────────────────

  async readProjectOutbox<T>(): Promise<T[]> {
    return (await this.read<T[]>(PROJECT_OUTBOX)) ?? [];
  }

  /** Written at once, as the messages are. */
  saveProjectOutbox(projects: readonly unknown[]): Promise<void> {
    return this.writeNow(PROJECT_OUTBOX, projects);
  }

  // ─── New sessions waiting to start ────────────────────────────────────────

  async readSessionOutbox<T>(): Promise<T[]> {
    return (await this.read<T[]>(SESSION_OUTBOX)) ?? [];
  }

  /** Written at once, as the messages are. */
  saveSessionOutbox(sessions: readonly unknown[]): Promise<void> {
    return this.writeNow(SESSION_OUTBOX, sessions);
  }

  private writeNow(key: string, value: unknown): Promise<void> {
    const text = JSON.stringify({ v: VERSION, value });
    this.outboxWrites = this.outboxWrites.then(() => this.write(key, text));
    return this.outboxWrites;
  }

  /** Writes what's waiting now: the app is going to the background, where it may be ended without a word. */
  async flush(): Promise<void> {
    const waiting = [...this.waiting.entries()];
    this.waiting.clear();
    await Promise.all(waiting.map(async ([key, w]) => {
      w.cancel();
      await this.write(key, w.text());
      w.after?.();
    }));
  }

  private async read<T>(key: string): Promise<T | null> {
    try {
      const text = await this.disk.read(fileName(key));
      if (!text) return null;
      const parsed = JSON.parse(text) as { v?: number; value?: T };
      return parsed.v === VERSION && parsed.value !== undefined ? parsed.value : null;
    } catch {
      return null;
    }
  }

  /** Writes `value` within WRITE_DELAY_MS: changes meanwhile replace it, and don't put the write off. */
  private writeSoon(key: string, value: () => unknown, after?: () => void) {
    const text = () => JSON.stringify({ v: VERSION, value: value() });
    const waiting = this.waiting.get(key);
    if (waiting) {
      waiting.text = text;
      waiting.after = after;
      return;
    }
    const entry: Waiting = { text, after, cancel: () => {} };
    entry.cancel = this.schedule(() => {
      this.waiting.delete(key);
      void this.write(key, entry.text()).then(entry.after);
    }, WRITE_DELAY_MS);
    this.waiting.set(key, entry);
  }

  private async write(key: string, text: string) {
    // A full disk or a write the system refuses: the copy is a convenience, so the app carries on without it.
    await this.disk.write(fileName(key), text).catch(() => {});
  }

  /** Marks a conversation as just written and forgets the ones past MAX_SESSIONS. */
  private async touch(key: string) {
    const index = await this.loadIndex();
    index.delete(key);
    index.set(key, this.now());
    const gone = [...index.keys()].slice(0, Math.max(0, index.size - MAX_SESSIONS));
    for (const old of gone) {
      index.delete(old);
      await this.disk.remove(fileName(old)).catch(() => {});
    }
    await this.write(INDEX, JSON.stringify({ v: VERSION, value: [...index.entries()] }));
  }

  private loadIndex(): Promise<Map<string, number>> {
    this.index ??= this.read<[string, number][]>(INDEX).then((entries) => new Map(entries ?? []));
    return this.index;
  }
}

function sessionKey(machineId: string, sessionId: string) {
  return `session-${machineId}-${sessionId}`;
}
