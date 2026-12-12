// One thing the app reads from a machine and keeps (a session's pages, a machine's harnesses): its value, whether a read
// is on its way, and why the last one failed. Screens only read it; the stores load it, change it from events, and read
// it again after a reconnect.

export interface ResourceState<T> {
  /** Undefined until the first read answers. */
  value: T | undefined;
  loading: boolean;
  /** The last read's failure, cleared by the next read that works. */
  error: string | null;
}

export function errorText(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

export class Resource<T> {
  state: ResourceState<T> = { value: undefined, loading: false, error: null };
  private generation = 0;

  constructor(private read: () => Promise<T>, private changed: () => void) {}

  /** Reads it (again). A read already on its way is overtaken: only the newest answer lands. */
  load(): Promise<void> {
    const mine = ++this.generation;
    this.set({ ...this.state, loading: true });
    return this.read().then(
      (value) => { if (mine === this.generation) this.set({ value, loading: false, error: null }); },
      (error: unknown) => { if (mine === this.generation) this.set({ ...this.state, loading: false, error: errorText(error) }); },
    );
  }

  /** Reads it if it never has been: what a screen's first look at it does. */
  ensure(): void {
    if (this.state.value === undefined && !this.state.loading) void this.load();
  }

  /** Reads it again only if something already did: after a reconnect, without fetching what no screen has asked for. */
  refresh(): void {
    if (this.state.value !== undefined || this.state.loading || this.state.error !== null) void this.load();
  }

  /** Shows a value kept from before (the phone's copy) until the first read answers; one already read wins. */
  seed(value: T): void {
    if (this.state.value === undefined) this.set({ ...this.state, value });
  }

  /**
   * Changes the value where it is (an event, an action's answer). A read on its way may predate the change and would
   * undo it when it lands, so the read goes again.
   */
  update(change: (value: T | undefined) => T): void {
    const reading = this.state.loading;
    this.set({ ...this.state, value: change(this.state.value) });
    if (reading) void this.load();
  }

  private set(state: ResourceState<T>) {
    this.state = state;
    this.changed();
  }
}

/** Resources made on first use under a key (a project's sessions, a folder's worktrees), sharing one change listener. */
export class ResourceMap<K, T> {
  private entries = new Map<string, Resource<T>>();

  constructor(private keyOf: (key: K) => string, private read: (key: K) => Promise<T>, private changed: () => void) {}

  get(key: K): Resource<T> {
    const id = this.keyOf(key);
    let entry = this.entries.get(id);
    if (!entry) this.entries.set(id, (entry = new Resource(() => this.read(key), this.changed)));
    return entry;
  }

  refreshAll(): void {
    for (const entry of this.entries.values()) entry.refresh();
  }
}
