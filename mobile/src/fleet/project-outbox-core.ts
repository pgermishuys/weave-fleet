// Projects you've made on the phone that their machine hasn't made yet. Create puts one here and it shows in the
// Projects list at once, marked as waiting; the queue makes each machine's projects in order, one at a time, as the
// machine can be reached, and keeps them on the phone until then. The machine doesn't dedupe projects as it does
// prompts, so a try whose answer was lost is checked first: a project of that name the machine didn't have when you
// made yours is taken to be it. No React Native in here: project-outbox.ts gives it the api and the disk.
import { BACKOFF_MS } from "./outbox-core";

export type PendingProjectState = "waiting" | "creating" | "failed";

export interface PendingProject {
  /** The phone's own id for it, until the machine gives it one. */
  id: string;
  machineId: string;
  name: string;
  description: string | null;
  queuedAt: number;
  state: PendingProjectState;
  /** Why the machine refused it, when it did. */
  error: string | null;
  /** A try went out whose answer never came: the machine may have made it. */
  tried: boolean;
  /** The ids of the machine's projects with this name when it was queued (null: the phone didn't know them). */
  existing: string[] | null;
}

export type CreateOutcome =
  | { kind: "created"; projectId: string }
  /** No answer, or the machine away: it goes again later. */
  | { kind: "unreachable" }
  /** The machine said no: it waits for you (Try again or Remove). */
  | { kind: "refused"; error: string };

export interface ProjectOutboxDeps {
  create: (project: PendingProject) => Promise<CreateOutcome>;
  /** The project an earlier try made, if the machine has one: its id, null for none, or unreachable. */
  find: (project: PendingProject) => Promise<string | null | { kind: "unreachable" }>;
  /** It's made: runs (the list read again, say) before it leaves the queue, so the real row takes its place. */
  created?: (project: PendingProject, projectId: string) => Promise<void>;
  load: () => Promise<PendingProject[]>;
  save: (projects: PendingProject[]) => void;
  newId: () => string;
  /** Whether the machine can be reached now; one that can't waits for `nudge`. Every machine is, when not given. */
  reachable?: (machineId: string) => boolean;
  schedule?: (run: () => void, ms: number) => () => void;
  now?: () => number;
}

/** The longest one try (looking for it, or making it) may take before it's given up and the project waits again. */
export const ATTEMPT_WAIT_MS = 30_000;
/** The longest a made project waits for `created` (the list read again) before it leaves the queue anyway. */
export const CREATED_WAIT_MS = 3_000;

const later = (run: () => void, ms: number) => {
  const id = setTimeout(run, ms);
  return () => clearTimeout(id);
};

export class ProjectOutbox {
  private projects: PendingProject[] = [];
  private listeners = new Set<() => void>();
  private madeListeners = new Set<(project: PendingProject, projectId: string) => void>();
  private version = 0;
  private loaded: Promise<void>;
  /** Per machine: how many tries in a row found it away, and the timer for the next. */
  private away = new Map<string, { tries: number; cancel: () => void }>();
  /**
   * Per machine: the try on its way, by number. A try given up on (it took too long, or the machine came back meanwhile)
   * is forgotten here, and its answer, if it ever comes, changes nothing.
   */
  private attempts = new Map<string, number>();
  private lastAttempt = 0;
  /** Machines whose made project is waiting for `created`: coming back doesn't start that one again. */
  private finishing = new Set<string>();
  private schedule: NonNullable<ProjectOutboxDeps["schedule"]>;
  private now: NonNullable<ProjectOutboxDeps["now"]>;
  private reachable: NonNullable<ProjectOutboxDeps["reachable"]>;

  constructor(private deps: ProjectOutboxDeps) {
    this.schedule = deps.schedule ?? later;
    this.now = deps.now ?? Date.now;
    this.reachable = deps.reachable ?? (() => true);
    this.loaded = deps.load().then(
      (saved) => {
        // One on its way when the app closed may have been made: `tried` has it checked before it's sent again.
        const restored = saved.map((p) => (p.state === "creating" ? { ...p, state: "waiting" as const, tried: true } : p));
        this.projects = [...restored, ...this.projects];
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

  /** Hears each project the machine made, with the id it gave it. */
  onCreated(listener: (project: PendingProject, projectId: string) => void): () => void {
    this.madeListeners.add(listener);
    return () => this.madeListeners.delete(listener);
  }

  ready(): Promise<void> {
    return this.loaded;
  }

  all(): readonly PendingProject[] {
    return this.projects;
  }

  get(id: string): PendingProject | undefined {
    return this.projects.find((p) => p.id === id);
  }

  add(machineId: string, name: string, description: string | null, existing: string[] | null): PendingProject {
    const project: PendingProject = {
      id: this.deps.newId(), machineId, name, description, queuedAt: this.now(), state: "waiting", error: null, tried: false, existing,
    };
    this.projects = [...this.projects, project];
    this.changed();
    this.drain();
    return project;
  }

  /** Takes it out of the queue. One on its way can't be called back: false. */
  remove(id: string): boolean {
    const project = this.get(id);
    if (!project || project.state === "creating") return false;
    this.projects = this.projects.filter((p) => p.id !== id);
    this.changed();
    this.wake(project.machineId);
    return true;
  }

  /** Makes it (and what's behind it) now: after a refusal, or without waiting out the pause. */
  retry(id: string): void {
    const project = this.get(id);
    if (!project || project.state === "creating") return;
    this.set(id, { state: "waiting", error: null });
    this.wake(project.machineId);
  }

  /**
   * The machine is back: its projects go now. A try still on its way began before the connection went, and its answer
   * may never come: it's dropped, and the project goes again, looking first for what that try made.
   */
  nudge(machineId: string): void {
    if (!this.projects.some((p) => p.machineId === machineId)) return;
    const first = this.projects.find((p) => p.machineId === machineId);
    if (this.attempts.has(machineId) && !this.finishing.has(machineId) && first?.state === "creating") {
      this.attempts.delete(machineId);
      this.set(first.id, { state: "waiting", tried: true });
    }
    this.wake(machineId);
  }

  private wake(machineId: string) {
    this.away.get(machineId)?.cancel();
    this.away.delete(machineId);
    this.drain();
  }

  /** Each reachable machine makes its first project, when none is on its way, refused or waiting out a pause. */
  private drain() {
    const firsts = new Map<string, PendingProject>();
    for (const p of this.projects) if (!firsts.has(p.machineId)) firsts.set(p.machineId, p);
    for (const [machineId, first] of firsts) {
      if (first.state !== "waiting" || this.attempts.has(machineId) || this.away.has(machineId) || !this.reachable(machineId)) continue;
      void this.makeFirst(first);
    }
  }

  private async makeFirst(project: PendingProject) {
    const { machineId } = project;
    const attempt = ++this.lastAttempt;
    this.attempts.set(machineId, attempt);
    const current = () => this.attempts.get(machineId) === attempt;
    this.set(project.id, { state: "creating", error: null });
    let outcome: CreateOutcome;
    try {
      outcome = await this.attempt(project, current);
    } catch {
      outcome = { kind: "unreachable" };
    }
    // Given up on meanwhile: the try that took its place finishes it.
    if (!current()) return;
    if (outcome.kind === "created") {
      this.away.delete(machineId);
      // The list is read again so the project's own row takes its place, but never for longer than a moment: a read
      // that hangs (another machine offline, say) mustn't hold this one, or the ones behind it.
      this.finishing.add(machineId);
      await this.within(this.deps.created?.(project, outcome.projectId) ?? Promise.resolve(), CREATED_WAIT_MS, undefined);
      this.finishing.delete(machineId);
      this.projects = this.projects.filter((p) => p.id !== project.id);
      this.changed();
      for (const listener of this.madeListeners) listener(project, outcome.projectId);
    } else if (outcome.kind === "refused") {
      this.set(project.id, { state: "failed", error: outcome.error });
    } else {
      this.set(project.id, { state: "waiting", error: null });
      const tries = (this.away.get(machineId)?.tries ?? 0) + 1;
      const cancel = this.schedule(() => {
        const entry = this.away.get(machineId);
        if (entry) this.away.set(machineId, { ...entry, cancel: () => {} });
        this.retryMachine(machineId);
      }, BACKOFF_MS[Math.min(tries - 1, BACKOFF_MS.length - 1)]);
      this.away.set(machineId, { tries, cancel });
    }
    this.attempts.delete(machineId);
    this.drain();
  }

  /**
   * An earlier try that may have arrived is looked for first; then it's made, marked as tried until the answer comes.
   * Each step that takes longer than ATTEMPT_WAIT_MS counts as no answer.
   */
  private async attempt(project: PendingProject, current: () => boolean): Promise<CreateOutcome> {
    const unreachable: CreateOutcome = { kind: "unreachable" };
    if (project.tried || this.get(project.id)?.tried) {
      const found = await this.within(this.deps.find(project), ATTEMPT_WAIT_MS, unreachable);
      if (!current()) return unreachable;
      if (typeof found === "object" && found !== null) return found;
      if (found) return { kind: "created", projectId: found };
    }
    this.set(project.id, { tried: true });
    const outcome = await this.within(this.deps.create(project), ATTEMPT_WAIT_MS, unreachable);
    // Refused, it wasn't made: a Try again needn't look for it.
    if (outcome.kind === "refused" && current()) this.set(project.id, { tried: false });
    return outcome;
  }

  /** What `promise` gives, or `fallback` if it fails or takes longer than `ms`. */
  private within<T>(promise: Promise<T>, ms: number, fallback: T): Promise<T> {
    return new Promise((resolve) => {
      let settled = false;
      const settle = (value: T) => {
        if (settled) return;
        settled = true;
        cancel();
        resolve(value);
      };
      const cancel = this.schedule(() => settle(fallback), ms);
      promise.then(settle, () => settle(fallback));
    });
  }

  /** The pause is over: try the machine's first project again, keeping count of tries. */
  private retryMachine(machineId: string) {
    const first = this.projects.find((p) => p.machineId === machineId);
    if (!first || !this.reachable(machineId)) {
      this.away.delete(machineId);
      return;
    }
    if (first.state === "waiting" && !this.attempts.has(machineId)) void this.makeFirst(first);
  }

  private set(id: string, change: Partial<PendingProject>) {
    if (!this.projects.some((p) => p.id === id)) return;
    this.projects = this.projects.map((p) => (p.id === id ? { ...p, ...change } : p));
    this.changed();
  }

  private changed(save = true) {
    this.version += 1;
    if (save) this.deps.save(this.projects);
    for (const listener of this.listeners) listener();
  }
}

/** The project a lost try made: one with the name that wasn't among the machine's when it was queued. */
export function madeByEarlierTry(project: Pick<PendingProject, "name" | "existing">, projects: readonly { id: string; name: string }[]): string | null {
  const before = new Set(project.existing ?? []);
  return projects.find((p) => p.name === project.name && !before.has(p.id))?.id ?? null;
}

/** What a pending project's row says under its name. */
export function pendingLabel(project: Pick<PendingProject, "state" | "error">, machineName: string, connected: boolean): string {
  if (project.state === "failed") return project.error ? `Not created: ${project.error}` : "Not created";
  if (project.state === "creating") return "Creating…";
  return connected ? "Waiting to be created" : `Waiting for ${machineName}`;
}
