// Which of each session's pages the phone has opened, kept on the phone: what makes a page "new" on the session's row
// ("2 new pages") and in its Canvas. Pure: the storage (Keychain/Keystore on a phone) comes in from outside.
import type { KeyValueStorage } from "~/fleet/machines-core";

/**
 * What the phone has seen of a session's pages: everything shown up to `at` (when it had `count` page tabs), and each
 * page opened since, by key, with the `shownAt` it had when opened (shown again, it's new again).
 */
export interface PagesSeen {
  at: string;
  count: number;
  opened?: Record<string, string>;
}

// Enough for any session's pages; the oldest go first.
const MAX_OPENED = 100;

const SINCE_KEY = "fleet.pages-seen.since";
// SecureStore keys allow letters, digits, ".", "-" and "_".
const safe = (value: string) => value.replace(/[^A-Za-z0-9._-]/g, "_");
const keyOf = (machineId: string, sessionId: string) => `fleet.pages-seen.${safe(machineId)}.${safe(sessionId)}`;
const cacheKey = (machineId: string, sessionId: string) => `${machineId}\n${sessionId}`;

/** Whether one page is new to the phone: shown after `at`, and not opened since it was last shown. */
export function isPageNew(page: { key: string; shownAt: string }, seen: PagesSeen | null, since: string): boolean {
  if (page.shownAt <= (seen?.at ?? since)) return false;
  const opened = seen?.opened?.[page.key];
  return !(opened && opened >= page.shownAt);
}

/**
 * How many of a session's page tabs are new to the phone, from the session list's count and newest page: none when the
 * newest was shown before `at`, else the tabs added since less the ones opened, and at least one while the newest
 * hasn't been opened (the agent showed a page again). A session the phone never opened counts from when it started
 * keeping track. Pages in the conversation (`call:` keys) aren't in the list's count.
 */
export function newPagesOf(item: { pageCount?: number; lastPageShownAt?: string | null }, seen: PagesSeen | null | undefined, since: string): number {
  const count = item.pageCount ?? 0;
  const last = item.lastPageShownAt;
  if (!count || !last) return 0;
  const at = seen?.at ?? since;
  if (last <= at) return 0;
  const opened = Object.entries(seen?.opened ?? {}).filter(([key, shownAt]) => !key.startsWith("call:") && shownAt > at);
  const left = count - (seen?.count ?? 0) - opened.length;
  return opened.some(([, shownAt]) => shownAt >= last) ? Math.max(0, left) : Math.max(1, left);
}

/**
 * Each session's {@link PagesSeen} under its own key, read on demand (SecureStore has no listing) and cached, so the
 * list renders synchronously and fills in as reads land. `since` is when the phone started keeping track: pages shown
 * before it aren't new, so pairing a machine doesn't light up every old session.
 */
export class PagesSeenStore {
  private seen = new Map<string, PagesSeen | null>();
  private reading = new Set<string>();
  private listeners = new Set<() => void>();
  private version = 0;
  since = new Date().toISOString();

  constructor(private storage: KeyValueStorage, private now: () => Date = () => new Date()) {}

  async load(): Promise<void> {
    const kept = await this.storage.get(SINCE_KEY);
    if (kept) this.since = kept;
    else {
      this.since = this.now().toISOString();
      await this.storage.set(SINCE_KEY, this.since);
    }
    this.changed();
  }

  /** What's known now; `undefined` while it's being read (the read starts here). */
  get(machineId: string, sessionId: string): PagesSeen | null | undefined {
    const key = cacheKey(machineId, sessionId);
    if (this.seen.has(key)) return this.seen.get(key);
    if (!this.reading.has(key)) {
      this.reading.add(key);
      void this.storage.get(keyOf(machineId, sessionId))
        .then((raw) => this.seen.set(key, raw ? (JSON.parse(raw) as PagesSeen) : null))
        .catch(() => this.seen.set(key, null))
        .finally(() => { this.reading.delete(key); this.changed(); });
    }
    return undefined;
  }

  /** The phone opened one page, as it was shown at `shownAt`; the session's other pages stay as they were. */
  async markOpened(machineId: string, sessionId: string, page: { key: string; shownAt: string }): Promise<PagesSeen> {
    const key = cacheKey(machineId, sessionId);
    // Not read yet: read it first, so opening a page doesn't drop what was kept.
    let before = this.seen.get(key);
    if (before === undefined) {
      const raw = await this.storage.get(keyOf(machineId, sessionId)).catch(() => null);
      before = this.seen.get(key) ?? (raw ? (JSON.parse(raw) as PagesSeen) : null);
    }
    if (before?.opened?.[page.key] === page.shownAt) return before;
    const opened = Object.entries({ ...before?.opened, [page.key]: page.shownAt })
      .sort(([, a], [, b]) => (a < b ? 1 : a > b ? -1 : 0))
      .slice(0, MAX_OPENED);
    const seen: PagesSeen = { at: before?.at ?? this.since, count: before?.count ?? 0, opened: Object.fromEntries(opened) };
    this.seen.set(key, seen);
    this.changed();
    await this.storage.set(keyOf(machineId, sessionId), JSON.stringify(seen));
    return seen;
  }

  subscribe = (listener: () => void) => {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  };

  /** Changes whenever anything known changes, for useSyncExternalStore. */
  snapshot = () => this.version;

  private changed() {
    this.version++;
    for (const listener of this.listeners) listener();
  }
}
