// Things you've made on the phone that their machine hasn't made yet (projects, sessions). Each shows at once, marked
// as waiting; the queue makes each machine's things in order, one at a time, as the machine can be reached, and keeps
// them on the phone until then. The machine doesn't dedupe these as it does prompts, so a try whose answer was lost is
// looked for first (`find`) before another is made. No try is left waiting for ever: each step has a limit, and the
// machine coming back drops a try still on its way. No React Native in here.
import { BACKOFF_MS } from "./outbox-core";

export interface QueuedMake<B extends string = string> {
  /** The phone's own id for it, until the machine gives it one. */
  id: string;
  machineId: string;
  queuedAt: number;
  /** `waiting` to go (or for its machine), `failed` when the machine refused it, else on its way. */
  state: "waiting" | "failed" | B;
  /** Why the machine refused it, when it did. */
  error: string | null;
  /** A try went out whose answer never came: the machine may have made it. */
  tried: boolean;
}

export type MakeOutcome =
  | { kind: "created"; id: string }
  /** No answer, or the machine away: it goes again later. */
  | { kind: "unreachable" }
  /** The machine said no: it waits for you (Try again or Remove). */
  | { kind: "refused"; error: string };

/** Whether a waiting thing may go now: `wait` holds it (for something it needs), `refused` fails it with the reason. */
export type Gate = { kind: "go" } | { kind: "wait" } | { kind: "refused"; error: string };

export interface MakeQueueDeps<T> {
  create: (item: T) => Promise<MakeOutcome>;
  /** What an earlier try made, if the machine has it: its id, null for none, or unreachable. */
  find: (item: T) => Promise<string | null | { kind: "unreachable" }>;
  /** It's made: runs (the list read again, say) before it leaves the queue, so the real row takes its place. */
  created?: (item: T, id: string) => Promise<void>;
  /** Checked before each try; a thing that may go has it all. */
  gate?: (item: T) => Gate;
  load: () => Promise<T[]>;
  save: (items: T[]) => void;
  /** Whether the machine can be reached now; one that can't waits for `nudge`. Every machine is, when not given. */
  reachable?: (machineId: string) => boolean;
  schedule?: (run: () => void, ms: number) => () => void;
  now?: () => number;
}

/** The longest one try (looking for it, or making it) may take before it's given up and the thing waits again. */
export const ATTEMPT_WAIT_MS = 30_000;
/** The longest a made thing waits for `created` (the list read again) before it leaves the queue anyway. */
export const CREATED_WAIT_MS = 3_000;

const later = (run: () => void, ms: number) => {
  const id = setTimeout(run, ms);
  return () => clearTimeout(id);
};

export class MakeQueue<T extends QueuedMake<B>, B extends string> {
  protected items: T[] = [];
  private listeners = new Set<() => void>();
  private madeListeners = new Set<(item: T, id: string) => void>();
  private version = 0;
  private loaded: Promise<void>;
  /** Per machine: how many tries in a row found it away, the timer for the next, and whether it's still pausing. */
  private away = new Map<string, { tries: number; cancel: () => void; pausing: boolean }>();
  /**
   * Per machine: the try on its way, by number. A try given up on (it took too long, or the machine came back meanwhile)
   * is forgotten here, and its answer, if it ever comes, changes nothing.
   */
  private attempts = new Map<string, number>();
  private lastAttempt = 0;
  /** Machines whose made thing is waiting for `created`: coming back doesn't start that one again. */
  private finishing = new Set<string>();
  protected schedule: NonNullable<MakeQueueDeps<T>["schedule"]>;
  protected now: NonNullable<MakeQueueDeps<T>["now"]>;
  private reachable: NonNullable<MakeQueueDeps<T>["reachable"]>;

  /** `busy` is the state a thing on its way is in ("creating", "starting"). */
  constructor(private deps: MakeQueueDeps<T>, private busy: B) {
    this.schedule = deps.schedule ?? later;
    this.now = deps.now ?? Date.now;
    this.reachable = deps.reachable ?? (() => true);
    this.loaded = deps.load().then(
      (saved) => {
        // One on its way when the app closed may have been made: `tried` has it looked for before it's made again.
        const restored = saved.map((item) => (item.state === busy ? { ...item, state: "waiting" as const, tried: true } : item));
        this.items = [...restored, ...this.items];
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

  /** Hears each thing the machine made, with the id it gave it. */
  onCreated(listener: (item: T, id: string) => void): () => void {
    this.madeListeners.add(listener);
    return () => this.madeListeners.delete(listener);
  }

  ready(): Promise<void> {
    return this.loaded;
  }

  all(): readonly T[] {
    return this.items;
  }

  get(id: string): T | undefined {
    return this.items.find((item) => item.id === id);
  }

  protected enqueue(item: T): T {
    this.items = [...this.items, item];
    this.changed();
    this.drain();
    return item;
  }

  /** Changes a waiting or refused thing (what it needs turned up, say). One on its way is left as it is. */
  update(id: string, change: Partial<T>): void {
    const item = this.get(id);
    if (!item || item.state === this.busy) return;
    this.set(id, change);
  }

  /** Takes it out of the queue. One on its way can't be called back: false. */
  remove(id: string): boolean {
    const item = this.get(id);
    if (!item || item.state === this.busy) return false;
    this.items = this.items.filter((i) => i.id !== id);
    this.changed();
    this.wake(item.machineId);
    return true;
  }

  /** Makes it (and what's behind it) now: after a refusal, or without waiting out the pause. */
  retry(id: string): void {
    const item = this.get(id);
    if (!item || item.state === this.busy) return;
    this.set(id, { state: "waiting", error: null } as Partial<T>);
    this.wake(item.machineId);
  }

  /** Something a waiting thing needed turned up: the machine's queue looks again, without dropping a try. */
  poke(machineId: string): void {
    if (this.items.some((item) => item.machineId === machineId)) this.wake(machineId);
  }

  /**
   * The machine is back: its things go now. A try still on its way began before the connection went, and its answer
   * may never come: it's dropped, and the thing goes again, looking first for what that try made.
   */
  nudge(machineId: string): void {
    const first = this.items.find((item) => item.machineId === machineId);
    if (!first) return;
    if (this.attempts.has(machineId) && !this.finishing.has(machineId) && first.state === this.busy) {
      this.attempts.delete(machineId);
      this.set(first.id, { state: "waiting", tried: true } as Partial<T>);
    }
    this.wake(machineId);
  }

  private wake(machineId: string) {
    this.away.get(machineId)?.cancel();
    this.away.delete(machineId);
    this.drain();
  }

  /** Each reachable machine makes its first thing, when none is on its way, refused, held or waiting out a pause. */
  private drain() {
    const firsts = new Map<string, T>();
    for (const item of this.items) if (!firsts.has(item.machineId)) firsts.set(item.machineId, item);
    for (const [machineId, first] of firsts) {
      if (first.state !== "waiting" || this.attempts.has(machineId) || this.away.get(machineId)?.pausing || !this.reachable(machineId)) continue;
      const gate = this.deps.gate?.(first) ?? { kind: "go" };
      if (gate.kind === "wait") continue;
      if (gate.kind === "refused") {
        this.set(first.id, { state: "failed", error: gate.error } as Partial<T>);
        continue;
      }
      void this.makeFirst(this.get(first.id) ?? first);
    }
  }

  private async makeFirst(item: T) {
    const { machineId } = item;
    const attempt = ++this.lastAttempt;
    this.attempts.set(machineId, attempt);
    const current = () => this.attempts.get(machineId) === attempt;
    this.set(item.id, { state: this.busy, error: null } as Partial<T>);
    let outcome: MakeOutcome;
    try {
      outcome = await this.attempt(item, current);
    } catch {
      outcome = { kind: "unreachable" };
    }
    // Given up on meanwhile: the try that took its place finishes it.
    if (!current()) return;
    if (outcome.kind === "created") {
      this.away.delete(machineId);
      // The list is read again so the real row takes its place, but never for longer than a moment: a read that hangs
      // (another machine offline, say) mustn't hold this one, or the ones behind it.
      this.finishing.add(machineId);
      await this.within(this.deps.created?.(item, outcome.id) ?? Promise.resolve(), CREATED_WAIT_MS, undefined);
      this.finishing.delete(machineId);
      // Heard before it leaves: what waited for it (a session in this project) takes its id, rather than finding it gone.
      for (const listener of this.madeListeners) listener(item, outcome.id);
      this.items = this.items.filter((i) => i.id !== item.id);
      this.changed();
    } else if (outcome.kind === "refused") {
      this.set(item.id, { state: "failed", error: outcome.error } as Partial<T>);
    } else {
      this.set(item.id, { state: "waiting", error: null } as Partial<T>);
      const tries = (this.away.get(machineId)?.tries ?? 0) + 1;
      const cancel = this.schedule(() => {
        const entry = this.away.get(machineId);
        if (entry) this.away.set(machineId, { ...entry, cancel: () => {}, pausing: false });
        this.retryMachine(machineId);
      }, BACKOFF_MS[Math.min(tries - 1, BACKOFF_MS.length - 1)]);
      this.away.set(machineId, { tries, cancel, pausing: true });
    }
    this.attempts.delete(machineId);
    this.drain();
  }

  /**
   * An earlier try that may have arrived is looked for first; then it's made, marked as tried until the answer comes.
   * Each step that takes longer than ATTEMPT_WAIT_MS counts as no answer.
   */
  private async attempt(item: T, current: () => boolean): Promise<MakeOutcome> {
    const unreachable: MakeOutcome = { kind: "unreachable" };
    if (item.tried || this.get(item.id)?.tried) {
      const found = await this.within(this.deps.find(item), ATTEMPT_WAIT_MS, unreachable);
      if (!current()) return unreachable;
      if (typeof found === "object" && found !== null) return found;
      if (found) return { kind: "created", id: found };
    }
    this.set(item.id, { tried: true } as Partial<T>);
    const outcome = await this.within(this.deps.create(this.get(item.id) ?? item), ATTEMPT_WAIT_MS, unreachable);
    // Refused, it wasn't made: a Try again needn't look for it.
    if (outcome.kind === "refused" && current()) this.set(item.id, { tried: false } as Partial<T>);
    return outcome;
  }

  /** What `promise` gives, or `fallback` if it fails or takes longer than `ms`. */
  private within<V>(promise: Promise<V>, ms: number, fallback: V): Promise<V> {
    return new Promise((resolve) => {
      let settled = false;
      const settle = (value: V) => {
        if (settled) return;
        settled = true;
        cancel();
        resolve(value);
      };
      const cancel = this.schedule(() => settle(fallback), ms);
      promise.then(settle, () => settle(fallback));
    });
  }

  /** The pause is over: try the machine's first thing again, keeping count of tries. */
  private retryMachine(machineId: string) {
    const first = this.items.find((item) => item.machineId === machineId);
    if (!first || !this.reachable(machineId)) {
      this.away.delete(machineId);
      return;
    }
    if (first.state === "waiting" && !this.attempts.has(machineId)) this.drain();
  }

  protected set(id: string, change: Partial<T>) {
    if (!this.items.some((item) => item.id === id)) return;
    this.items = this.items.map((item) => (item.id === id ? { ...item, ...change } : item));
    this.changed();
  }

  private changed(save = true) {
    this.version += 1;
    if (save) this.deps.save(this.items);
    for (const listener of this.listeners) listener();
  }
}
