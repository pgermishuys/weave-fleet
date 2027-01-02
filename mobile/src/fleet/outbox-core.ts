// Messages you've sent that the machine hasn't taken yet. Send puts a message here and it shows in the conversation at
// once; the outbox sends each session's messages in order, one at a time, and keeps them on the phone until the machine
// takes them. Each goes under its own id (the correlation id), every try, so the machine takes it once even when the
// phone never heard the answer to an earlier try. No React Native in here: outbox.ts gives it the api and the disk.
import { untilAborted } from "./reach-core";

/** `sent`: the machine took it, and it stays until the conversation shows the message it made (`settle`). */
export type QueuedState = "waiting" | "sending" | "failed" | "sent";

export interface QueuedMessage {
  /** The correlation id the machine dedupes on. */
  id: string;
  machineId: string;
  sessionId: string;
  text: string;
  queuedAt: number;
  state: QueuedState;
  /** Why the machine refused it, when it did. */
  error: string | null;
  /** The message the machine made of it, once sent: the conversation shows that one in its place. */
  messageId?: string | null;
}

export type SendOutcome =
  | { kind: "sent"; messageId?: string | null }
  /** It may not have arrived (no answer, the machine away): it goes again later, under the same id. */
  | { kind: "unreachable" }
  /** The machine said no: it waits for you (Try again, Edit or Remove). */
  | { kind: "refused"; error: string };

export interface OutboxDeps {
  send: (message: QueuedMessage) => Promise<SendOutcome>;
  load: () => Promise<QueuedMessage[]>;
  save: (messages: QueuedMessage[]) => void;
  newId: () => string;
  /**
   * Whether the machine can be reached now (its connection is up). One that can't isn't tried: its messages wait,
   * without a spinner, until `nudge` says it's back. Every machine is, when it isn't given.
   */
  reachable?: (machineId: string) => boolean;
  schedule?: (run: () => void, ms: number) => () => void;
  now?: () => number;
}

/** How long an unreachable session waits before the next try, by try: then a minute each time. */
export const BACKOFF_MS = [2_000, 5_000, 15_000, 30_000, 60_000];

/** How long a sent message waits for the conversation to show it before it goes anyway. */
export const SENT_KEEP_MS = 60_000;

const later = (run: () => void, ms: number) => {
  const id = setTimeout(run, ms);
  return () => clearTimeout(id);
};

const sessionKey = (m: { machineId: string; sessionId: string }) => `${m.machineId}\n${m.sessionId}`;

export class Outbox {
  private messages: QueuedMessage[] = [];
  private listeners = new Set<() => void>();
  private version = 0;
  private loaded: Promise<void>;
  /** Per session: how many tries in a row found the machine away, and the timer for the next. */
  private away = new Map<string, { tries: number; cancel: () => void }>();
  /** Per session: the send on its way, by number. One dropped (the machine came back meanwhile) is forgotten here. */
  private attempts = new Map<string, number>();
  private lastAttempt = 0;
  private schedule: NonNullable<OutboxDeps["schedule"]>;
  private now: NonNullable<OutboxDeps["now"]>;
  private reachable: NonNullable<OutboxDeps["reachable"]>;

  constructor(private deps: OutboxDeps) {
    this.schedule = deps.schedule ?? later;
    this.now = deps.now ?? Date.now;
    this.reachable = deps.reachable ?? (() => true);
    this.loaded = deps.load().then(
      (saved) => {
        // One that was on its way when the app closed may or may not have arrived: its id makes sending it again safe.
        // One already sent is in the conversation by now.
        const restored = saved
          .filter((m) => m.state !== "sent")
          .map((m) => (m.state === "sending" ? { ...m, state: "waiting" as const } : m));
        this.messages = [...restored, ...this.messages];
        this.changed(false);
        this.drain();
      },
      () => {},
    );
  }

  subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  };

  snapshot = (): number => this.version;

  /** Read once the saved queue is back: for tests, and before anything needs all of it. */
  ready(): Promise<void> {
    return this.loaded;
  }

  forSession(machineId: string, sessionId: string): QueuedMessage[] {
    return this.messages.filter((m) => m.machineId === machineId && m.sessionId === sessionId);
  }

  add(machineId: string, sessionId: string, text: string): QueuedMessage {
    const message: QueuedMessage = { id: this.deps.newId(), machineId, sessionId, text, queuedAt: this.now(), state: "waiting", error: null };
    this.messages = [...this.messages, message];
    this.changed();
    this.drain();
    return message;
  }

  /** Takes a message out of the queue. One on its way or sent can't be called back: false. */
  remove(id: string): boolean {
    const message = this.messages.find((m) => m.id === id);
    if (!message || message.state === "sending" || message.state === "sent") return false;
    this.messages = this.messages.filter((m) => m.id !== id);
    this.changed();
    // What was behind it goes now, without waiting out a pause the removed one was in.
    this.wake(sessionKey(message));
    return true;
  }

  /** Sends it (and what's behind it) now: after a refusal, or without waiting out the pause. */
  retry(id: string): void {
    const message = this.messages.find((m) => m.id === id);
    if (!message || message.state === "sending" || message.state === "sent") return;
    this.set(id, { state: "waiting", error: null });
    this.wake(sessionKey(message));
  }

  /** The conversation shows these sent messages now: their place-holders go. */
  settle(ids: readonly string[]): void {
    const settled = new Set(ids);
    if (!this.messages.some((m) => m.state === "sent" && settled.has(m.id))) return;
    this.messages = this.messages.filter((m) => !(m.state === "sent" && settled.has(m.id)));
    this.changed();
  }

  /**
   * The machine is back: its sessions' queues go now. A send still on its way began before the connection went, and
   * its answer may never come: it's dropped, and the message goes again under the same id (the machine takes it once).
   */
  nudge(machineId: string): void {
    for (const key of new Set(this.messages.filter((m) => m.machineId === machineId).map(sessionKey))) {
      const first = this.messages.find((m) => m.state !== "sent" && sessionKey(m) === key);
      if (first?.state === "sending" && this.attempts.has(key)) {
        this.attempts.delete(key);
        this.set(first.id, { state: "waiting", error: null });
      }
      this.wake(key);
    }
  }

  private wake(key: string) {
    this.away.get(key)?.cancel();
    this.away.delete(key);
    this.drain();
  }

  /**
   * Each session sends its first message, when nothing of it is on its way, refused or waiting out a pause, and its
   * machine can be reached.
   */
  private drain() {
    const firsts = new Map<string, QueuedMessage>();
    for (const m of this.messages) if (m.state !== "sent" && !firsts.has(sessionKey(m))) firsts.set(sessionKey(m), m);
    for (const [key, first] of firsts) {
      if (first.state !== "waiting" || this.away.has(key) || !this.reachable(first.machineId)) continue;
      void this.sendFirst(key, first);
    }
  }

  private async sendFirst(key: string, message: QueuedMessage) {
    const attempt = ++this.lastAttempt;
    this.attempts.set(key, attempt);
    this.set(message.id, { state: "sending", error: null });
    let outcome: SendOutcome;
    try {
      outcome = await this.deps.send(message);
    } catch {
      outcome = { kind: "unreachable" };
    }
    // Dropped meanwhile: the send that took its place finishes it.
    if (this.attempts.get(key) !== attempt) return;
    this.attempts.delete(key);
    if (!this.messages.some((m) => m.id === message.id)) return;
    if (outcome.kind === "sent") {
      this.away.delete(key);
      if (outcome.messageId) {
        // It stays, sent, until the conversation shows the message it became, so it doesn't blink out first.
        this.set(message.id, { state: "sent", error: null, messageId: outcome.messageId });
        this.schedule(() => this.settle([message.id]), SENT_KEEP_MS);
      } else {
        this.messages = this.messages.filter((m) => m.id !== message.id);
        this.changed();
      }
      this.drain();
    } else if (outcome.kind === "refused") {
      this.set(message.id, { state: "failed", error: outcome.error });
    } else {
      this.set(message.id, { state: "waiting", error: null });
      const tries = (this.away.get(key)?.tries ?? 0) + 1;
      const cancel = this.schedule(() => {
        const entry = this.away.get(key);
        if (entry) this.away.set(key, { ...entry, cancel: () => {} });
        this.retrySession(key);
      }, BACKOFF_MS[Math.min(tries - 1, BACKOFF_MS.length - 1)]);
      this.away.set(key, { tries, cancel });
    }
  }

  /** The pause is over: try the session's first message again, keeping count of tries. */
  private retrySession(key: string) {
    const first = this.messages.find((m) => m.state !== "sent" && sessionKey(m) === key);
    if (!first || !this.reachable(first.machineId)) {
      // Gone, or its machine with it: `nudge` sends it when the machine is back.
      this.away.delete(key);
      return;
    }
    if (first.state === "waiting") void this.sendFirst(key, first);
  }

  private set(id: string, change: Partial<QueuedMessage>) {
    this.messages = this.messages.map((m) => (m.id === id ? { ...m, ...change } : m));
    this.changed();
  }

  private changed(save = true) {
    this.version += 1;
    if (save) this.deps.save(this.messages);
    for (const listener of this.listeners) listener();
  }
}

/** What a failed send means for the queue: no answer, or an answer that says try later, is "unreachable". */
export function outcomeOf(error: unknown): SendOutcome {
  const status = typeof error === "object" && error !== null && "status" in error ? Number((error as { status: unknown }).status) : 0;
  if (status === 0 || status === 401 || status === 408 || status === 429 || status >= 500) return { kind: "unreachable" };
  return { kind: "refused", error: error instanceof Error ? error.message : String(error) };
}

/**
 * A session's queue against its conversation: the messages still to draw at the newest end, and the sent ones the
 * conversation now shows (settle them). A sent message stays drawn until then, so it never vanishes and comes back.
 */
export function againstConversation(queued: readonly QueuedMessage[], inConversation: ReadonlySet<string>) {
  const show: QueuedMessage[] = [];
  const settled: string[] = [];
  for (const message of queued) {
    if (message.state === "sent" && message.messageId && inConversation.has(message.messageId)) settled.push(message.id);
    else show.push(message);
  }
  return { show, settled };
}

/**
 * How a message goes to its session: steered where the session's harness steers by default, as the desktop's Enter
 * sends it. A prompt that isn't steered waits on the machine for a running turn to end, so its send stays open the
 * whole turn. Steered, the machine answers at once (an idle session takes it as a turn of its own). Undefined where the
 * harness doesn't steer by default, or the phone doesn't know it yet: sent as usual.
 */
export function deliveryFor(
  harnessType: string | undefined,
  harnesses: readonly { type: string; capabilities: { supportsSteering?: boolean; steersByDefault?: boolean } }[] | undefined,
): "steer" | undefined {
  const caps = harnessType ? harnesses?.find((h) => h.type === harnessType)?.capabilities : undefined;
  return caps?.supportsSteering === true && caps.steersByDefault === true ? "steer" : undefined;
}

/**
 * One try of a queued message: what outbox.ts does with the machine's api. Everything it waits on (the harness lookup
 * that decides steering, then the send) gives up as soon as `reach` says the machine can't be reached, even where the
 * request itself doesn't hear the abort: a lookup with its own timeouts and retries once held a message "sending" for
 * half a minute after the probe had found the machine gone.
 */
export async function sendQueued(deps: {
  reach: { signal: AbortSignal; done: () => void };
  delivery: () => Promise<"steer" | undefined>;
  prompt: (delivery: "steer" | undefined, signal: AbortSignal) => Promise<{ messageId?: string | null } | undefined>;
}): Promise<SendOutcome> {
  const { reach } = deps;
  try {
    const delivery = await untilAborted(deps.delivery(), reach.signal);
    const receipt = await untilAborted(deps.prompt(delivery, reach.signal), reach.signal);
    return { kind: "sent", messageId: receipt?.messageId ?? null };
  } catch (error) {
    return reach.signal.aborted ? { kind: "unreachable" } : outcomeOf(error);
  } finally {
    reach.done();
  }
}
