import { describe, expect, test } from "bun:test";
import type { DomainEvent, MessageLifecyclePayload } from "@fleet/lib/domain-events";
import type { SessionHistoryPage, SessionSnapshot } from "@fleet/lib/session-snapshot";
import { Resource } from "./resource";
import { createSessionStreamState } from "@fleet/lib/domain-event-reducer";
import type { SavedSession } from "./offline-core";
import type { SessionPage } from "./pages";
import { catchingUp, SessionStore, type SessionApi, type SessionHub, type SessionKeep } from "./session-store";
import type { TerminalSummary } from "./terminal-core";

const tick = () => new Promise((resolve) => setTimeout(resolve, 0));

function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((r) => { resolve = r; });
  return { promise, resolve };
}

describe("Resource", () => {
  test("only the newest read lands", async () => {
    const answers = [deferred<number>(), deferred<number>()];
    let call = 0;
    const r = new Resource(() => answers[call++].promise, () => {});
    void r.load();
    void r.load();
    answers[1].resolve(2);
    await tick();
    answers[0].resolve(1);
    await tick();
    expect(r.state.value).toBe(2);
  });

  test("a change while a read is on its way reads again, so the old answer can't undo it", async () => {
    let value = 1;
    const r = new Resource(async () => value, () => {});
    void r.load();
    value = 5;
    r.update(() => 4);
    expect(r.state.value).toBe(4);
    await tick();
    expect(r.state.value).toBe(5);
  });

  test("refresh reads again only what was read", async () => {
    let reads = 0;
    const r = new Resource(async () => ++reads, () => {});
    r.refresh();
    expect(reads).toBe(0);
    r.ensure();
    await tick();
    r.refresh();
    await tick();
    expect(reads).toBe(2);
  });

  test("a failed read keeps the last value and says why", async () => {
    let fail = false;
    const r = new Resource(async () => { if (fail) throw new Error("Fleet didn't answer."); return 3; }, () => {});
    await r.load();
    fail = true;
    await r.load();
    expect(r.state).toEqual({ value: 3, loading: false, error: "Fleet didn't answer." });
  });
});

function setup(terminals: TerminalSummary[] = [], history: Record<string, SessionHistoryPage | null> = {}, keep?: SessionKeep) {
  let onSnapshot: ((s: SessionSnapshot) => void) | null = null;
  let onEvent: ((e: DomainEvent) => void) | null = null;
  let subscriptions = 0;
  const hub: SessionHub = {
    subscribeSession: (_id, snap, event) => {
      subscriptions += 1;
      onSnapshot = snap;
      onEvent = event;
      return () => { subscriptions -= 1; };
    },
    loadHistory: async (_id, cursor) => history[cursor] ?? null,
  };
  const calls: string[] = [];
  const api: SessionApi = {
    canvases: async () => { calls.push("canvases"); return []; },
    permissions: async () => { calls.push("permissions"); return []; },
    terminals: async () => { calls.push("terminals"); return terminals; },
    openTerminal: async () => ({ id: "t2", title: "pwsh", status: "running", createdAt: "" }),
    closeTerminal: async () => undefined,
    contextBreakdown: async () => { calls.push("breakdown"); return null; },
  };
  const frames: (() => void)[] = [];
  const store = new SessionStore("s1", () => hub, () => api, (run) => { frames.push(run); return () => {}; }, keep);
  return { store, calls, frames, send: (e: unknown) => onEvent!(e as DomainEvent), snapshot: (s: unknown) => onSnapshot!(s as SessionSnapshot), subscriptions: () => subscriptions };
}

describe("SessionStore", () => {
  test("screens on the same session share one subscription, which ends with the last", () => {
    const { store, subscriptions } = setup();
    const a = store.subscribe(() => {});
    const b = store.subscribe(() => {});
    expect(subscriptions()).toBe(1);
    a();
    expect(subscriptions()).toBe(1);
    b();
    expect(subscriptions()).toBe(0);
  });

  test("starting reads the pages and the asks; the terminals only once a screen has asked for them", async () => {
    const { store, calls } = setup();
    store.subscribe(() => {});
    await tick();
    expect(calls.sort()).toEqual(["canvases", "permissions"]);
  });

  test("a permission event reads the asks again", async () => {
    const { store, calls, send } = setup();
    store.subscribe(() => {});
    await tick();
    calls.length = 0;
    send({ type: "permission.asked", payload: {} });
    await tick();
    expect(calls).toEqual(["permissions"]);
  });

  test("terminal events change the list without a read", async () => {
    const { store, calls, send } = setup([{ id: "t1", title: "bash", status: "running", createdAt: "" }]);
    store.subscribe(() => {});
    store.terminals.ensure();
    await tick();
    calls.length = 0;
    send({ type: "terminal.opened", payload: { sessionId: "s1", terminalId: "t2", title: "pwsh" } });
    expect(store.snapshot().terminals.value?.map((t) => t.id)).toEqual(["t1", "t2"]);
    send({ type: "terminal.closed", payload: { sessionId: "s1", terminalId: "t1", title: "bash" } });
    expect(store.snapshot().terminals.value?.map((t) => t.id)).toEqual(["t2"]);
    send({ type: "terminal.opened", payload: { sessionId: "other", terminalId: "t9", title: "x" } });
    expect(store.snapshot().terminals.value?.map((t) => t.id)).toEqual(["t2"]);
    expect(calls).toEqual([]);
  });

  test("a snapshot after a reconnect reads again what was read", async () => {
    const { store, calls, snapshot } = setup();
    store.subscribe(() => {});
    store.terminals.ensure();
    await tick();
    calls.length = 0;
    snapshot({ session: { id: "s1", title: "Fix the export", status: "idle" }, messages: [], delegations: [], activityStatus: "idle", lastEventId: null, hasMore: false, cursor: null, isPartial: false });
    await tick();
    expect(calls.sort()).toEqual(["canvases", "permissions", "terminals"]);
    expect(store.snapshot().title).toBe("Fix the export");
  });

  test("a turn ending reads the context breakdown again, once Usage has read it", async () => {
    const { store, calls, frames, send, snapshot } = setup();
    store.subscribe(() => {});
    snapshot({ session: { id: "s1", title: "t", status: "idle" }, messages: [], delegations: [], activityStatus: "idle", lastEventId: null, hasMore: false, cursor: null, isPartial: false });
    const endTurn = async () => {
      send({ type: "turn.ended", payload: { sessionId: "s1" } });
      frames.splice(0).forEach((run) => run());
      await tick();
    };
    await endTurn();
    expect(calls.filter((c) => c === "breakdown")).toEqual([]);
    await store.breakdown.load();
    await endTurn();
    expect(calls.filter((c) => c === "breakdown")).toEqual(["breakdown", "breakdown"]);
  });

  test("the view is the same object until something changes", () => {
    const { store } = setup();
    const first = store.snapshot();
    expect(store.snapshot()).toBe(first);
    store.terminals.update(() => []);
    expect(store.snapshot()).not.toBe(first);
  });
});

const message = (id: string): MessageLifecyclePayload => ({
  info: { id, sessionID: "s1", role: "assistant", time: { created: 0 }, agent: null, modelID: null, parentID: null, cost: null, tokens: null },
  parts: [],
} as unknown as MessageLifecyclePayload);
const page = (ids: string[], cursor: string | null, hasMore = false) => ({
  session: { id: "s1", title: "Plan the weekly shop", status: "idle" }, messages: ids.map((id) => message(id)), delegations: [],
  activityStatus: "idle", lastEventId: null, hasMore, cursor, isPartial: false,
});
const ids = (store: SessionStore) => store.snapshot().stream?.messages.map((m) => m.messageId);

describe("older messages", () => {
  test("the snapshot is the newest page; reading back puts the page before it ahead of what's shown", async () => {
    const { store, snapshot } = setup([], { c1: { messages: [message("m1"), message("m2")], cursor: null, hasMore: false } });
    store.subscribe(() => {});
    snapshot(page(["m3", "m4"], "c1", true));
    expect(store.snapshot().older).toEqual({ hasMore: true, loading: false, failed: false });
    const reading = store.loadOlder();
    expect(store.snapshot().older.loading).toBe(true);
    await reading;
    expect(ids(store)).toEqual(["m1", "m2", "m3", "m4"]);
    expect(store.snapshot().older).toEqual({ hasMore: false, loading: false, failed: false });
  });

  test("a page that can't be read says so and keeps its cursor, so trying again asks for it again", async () => {
    const history: Record<string, SessionHistoryPage | null> = {};
    const { store, snapshot } = setup([], history);
    store.subscribe(() => {});
    snapshot(page(["m3"], "c1", true));
    await store.loadOlder();
    expect(store.snapshot().older).toEqual({ hasMore: true, loading: false, failed: true });
    history.c1 = { messages: [message("m2")], cursor: null, hasMore: false };
    await store.loadOlder();
    expect(ids(store)).toEqual(["m2", "m3"]);
  });

  test("a snapshot after a reconnect keeps the older pages already read", async () => {
    const { store, snapshot } = setup([], { c1: { messages: [message("m1"), message("m2")], cursor: "c0", hasMore: true } });
    store.subscribe(() => {});
    snapshot(page(["m3", "m4"], "c1", true));
    await store.loadOlder();
    snapshot(page(["m3", "m4", "m5"], "c1", true));
    expect(ids(store)).toEqual(["m1", "m2", "m3", "m4", "m5"]);
    expect(store.snapshot().older.hasMore).toBe(true);
  });

  test("nothing is read when there's nothing older", async () => {
    const { store, snapshot } = setup([], { c1: { messages: [message("m0")], cursor: null, hasMore: false } });
    store.subscribe(() => {});
    snapshot(page(["m3"], null, false));
    await store.loadOlder();
    expect(ids(store)).toEqual(["m3"]);
  });
});

describe("the phone's copy", () => {
  const shown: SessionPage = { key: "cv1", title: "Shopping list", pageId: "p1", entry: "index.html", shownAt: "2026-12-10T09:00:00Z", place: "tab" };
  const copy = (messageIds: string[], cursor: string | null, hasMore: boolean): SavedSession => ({
    title: "Plan the weekly shop", stream: createSessionStreamState(page(messageIds, null) as SessionSnapshot), cursor, hasMore, pages: [shown],
  });
  function keeping(saved: SavedSession | null | Promise<SavedSession | null>) {
    const writes: (() => SavedSession)[] = [];
    return { writes, keep: { read: () => Promise.resolve(saved), save: (s: () => SavedSession) => void writes.push(s) } };
  }

  test("a conversation opened before shows from the copy before the machine answers", async () => {
    const { keep } = keeping(copy(["m1", "m2"], "c0", true));
    const { store } = setup([], {}, keep);
    store.subscribe(() => {});
    await tick();
    expect(ids(store)).toEqual(["m1", "m2"]);
    expect(store.snapshot().title).toBe("Plan the weekly shop");
    expect(store.snapshot().older.hasMore).toBe(true);
  });

  test("with the machine away, the pages it had shown stay, and showing the copy doesn't write it back", async () => {
    const { keep, writes } = keeping(copy(["m1"], null, false));
    const store = new SessionStore("s1", () => undefined, () => undefined, undefined, keep);
    store.subscribe(() => {});
    await tick();
    expect(store.snapshot().pages).toEqual([shown]);
    expect(writes).toHaveLength(0);
  });

  test("the machine's snapshot takes over, keeping the older messages the copy held and where they start", async () => {
    const { keep } = keeping(copy(["m1", "m2", "m3"], "c0", true));
    const { store, snapshot } = setup([], { c0: { messages: [message("m0")], cursor: null, hasMore: false } }, keep);
    store.subscribe(() => {});
    await tick();
    snapshot(page(["m2", "m3", "m4"], "c2", true));
    expect(ids(store)).toEqual(["m1", "m2", "m3", "m4"]);
    await store.loadOlder();
    expect(ids(store)).toEqual(["m0", "m1", "m2", "m3", "m4"]);
  });

  test("a copy cut short starts again from the snapshot, which knows where its older messages start", async () => {
    const { keep } = keeping(copy(["m1", "m2", "m3"], null, true));
    const { store, snapshot } = setup([], {}, keep);
    store.subscribe(() => {});
    await tick();
    snapshot(page(["m3", "m4"], "c3", true));
    expect(ids(store)).toEqual(["m3", "m4"]);
    expect(store.snapshot().older.hasMore).toBe(true);
  });

  test("a snapshot that lands before the copy is read wins", async () => {
    const read = deferred<SavedSession | null>();
    const { keep } = keeping(read.promise);
    const { store, snapshot } = setup([], {}, keep);
    store.subscribe(() => {});
    snapshot(page(["m5"], null));
    read.resolve(copy(["m1"], null, false));
    await tick();
    expect(ids(store)).toEqual(["m5"]);
  });

  test("what the machine sends is written to the copy", async () => {
    const { keep, writes } = keeping(null);
    const { store, snapshot } = setup([], {}, keep);
    store.subscribe(() => {});
    await tick();
    snapshot(page(["m1", "m2"], "c1", true));
    const saved = writes.at(-1)!();
    expect(saved.stream.messages.map((m) => m.messageId)).toEqual(["m1", "m2"]);
    expect(saved).toMatchObject({ title: "Plan the weekly shop", cursor: "c1", hasMore: true });
  });
});

describe("catching up", () => {
  const savedCopy = (): SavedSession => ({
    title: "Plan the weekly shop", stream: createSessionStreamState(page(["m1"], null) as SessionSnapshot), cursor: null, hasMore: false, pages: null,
  });
  const keep = (): SessionKeep => ({ read: () => Promise.resolve(savedCopy()), save: () => {} });

  test("the phone's copy isn't current until the machine's snapshot comes", async () => {
    const { store, snapshot } = setup([], {}, keep());
    store.subscribe(() => {});
    await tick();
    expect(ids(store)).toEqual(["m1"]);
    expect(store.snapshot().current).toBe(false);
    snapshot(page(["m1", "m2"], null));
    expect(store.snapshot().current).toBe(true);
  });

  test("left and opened again, what it showed is no longer current until a new snapshot comes", async () => {
    const { store, snapshot } = setup();
    const leave = store.subscribe(() => {});
    snapshot(page(["m1"], null));
    leave();
    expect(store.snapshot().current).toBe(false);
    store.subscribe(() => {});
    expect(store.snapshot().current).toBe(false);
    expect(ids(store)).toEqual(["m1"]);
    snapshot(page(["m1", "m2"], null));
    expect(store.snapshot().current).toBe(true);
  });

  test("a second screen on a session already followed keeps it current", () => {
    const { store, snapshot } = setup();
    store.subscribe(() => {});
    snapshot(page(["m1"], null));
    store.subscribe(() => {});
    expect(store.snapshot().current).toBe(true);
  });

  const shown = { stream: createSessionStreamState(page(["m1"], null) as SessionSnapshot) };

  test("the line shows while the machine is reached, or reached but its snapshot hasn't come", () => {
    expect(catchingUp({ ...shown, current: false }, "connecting")).toBe(true);
    expect(catchingUp({ ...shown, current: false }, "connected")).toBe(true);
    expect(catchingUp({ ...shown, current: true }, "reconnecting")).toBe(true);
  });

  test("no line once the snapshot is in, with nothing to show yet, or with the machine away", () => {
    expect(catchingUp({ ...shown, current: true }, "connected")).toBe(false);
    expect(catchingUp({ stream: null, current: false }, "connecting")).toBe(false);
    expect(catchingUp({ ...shown, current: false }, "offline")).toBe(false);
    expect(catchingUp({ ...shown, current: false }, "signed-out")).toBe(false);
    expect(catchingUp({ ...shown, current: false }, undefined)).toBe(false);
  });
});
