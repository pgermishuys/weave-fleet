import { describe, expect, test } from "bun:test";
import { createSessionStreamState } from "@fleet/lib/domain-event-reducer";
import type { MessageLifecyclePayload } from "@fleet/lib/domain-events";
import type { SessionSnapshot } from "@fleet/lib/session-snapshot";
import { fileName, MAX_MESSAGES, MAX_SESSIONS, OfflineStore, sessionToSave, WRITE_DELAY_MS, type Disk, type SavedSession } from "./offline-core";

function memoryDisk() {
  const files = new Map<string, string>();
  const disk: Disk = {
    read: async (name) => files.get(name) ?? null,
    write: async (name, text) => void files.set(name, text),
    remove: async (name) => void files.delete(name),
  };
  return { files, disk };
}

function setup() {
  const { files, disk } = memoryDisk();
  const timers: { run: () => void; ms: number; cancelled: boolean }[] = [];
  let clock = 0;
  const store = new OfflineStore(disk, (run, ms) => {
    const timer = { run, ms, cancelled: false };
    timers.push(timer);
    return () => { timer.cancelled = true; };
  }, () => ++clock);
  const fire = async () => {
    for (const t of timers.splice(0)) if (!t.cancelled) t.run();
    await new Promise((r) => setTimeout(r, 0));
  };
  return { files, store, timers, fire };
}

const message = (id: string) => ({
  info: { id, sessionID: "s1", role: "assistant", time: { created: 0 }, agent: null, modelID: null, parentID: null, cost: null, tokens: null },
  parts: [],
}) as unknown as MessageLifecyclePayload;
function saved(count: number, cursor: string | null = "c0"): SavedSession {
  const ids = Array.from({ length: count }, (_, i) => `m${i}`);
  const snapshot = { session: { id: "s1", title: "Plan the weekly shop", status: "idle" }, messages: ids.map(message), delegations: [], activityStatus: "idle", lastEventId: null, hasMore: false, cursor: null, isPartial: false };
  return { title: "Plan the weekly shop", stream: createSessionStreamState(snapshot as SessionSnapshot), cursor, hasMore: true, pages: null };
}

describe("OfflineStore", () => {
  test("a burst of changes is written once, after the delay, as the last one left it", async () => {
    const { files, store, timers, fire } = setup();
    store.saveList("mac1", { items: [], projects: null });
    store.saveList("mac1", { items: [], projects: [] });
    expect(timers).toHaveLength(1);
    expect(timers[0].ms).toBe(WRITE_DELAY_MS);
    expect(files.size).toBe(0);
    await fire();
    expect(await store.readList("mac1")).toEqual({ items: [], projects: [] });
  });

  test("going to the background writes what's waiting at once", async () => {
    const { store } = setup();
    store.saveSession("mac1", "s1", () => saved(2));
    await store.flush();
    expect((await store.readSession("mac1", "s1"))?.stream.messages).toHaveLength(2);
  });

  test("a copy that can't be read, or is from another version, reads as none", async () => {
    const { files, store } = setup();
    files.set(fileName("list-mac1"), "{not json");
    files.set(fileName("list-mac2"), JSON.stringify({ v: 99, value: { items: [], projects: null } }));
    expect(await store.readList("mac1")).toBeNull();
    expect(await store.readList("mac2")).toBeNull();
    expect(await store.readList("mac3")).toBeNull();
  });

  test("opening more conversations than it keeps forgets the one written longest ago", async () => {
    const { files, store } = setup();
    for (let i = 0; i <= MAX_SESSIONS; i += 1) {
      store.saveSession("mac1", `s${i}`, () => saved(1));
      await store.flush();
    }
    expect(files.has(fileName("session-mac1-s0"))).toBe(false);
    expect(files.has(fileName("session-mac1-s1"))).toBe(true);
    expect(files.has(fileName(`session-mac1-s${MAX_SESSIONS}`))).toBe(true);
  });

  test("removing a machine forgets its list and conversations, and no one else's", async () => {
    const { files, store } = setup();
    store.saveList("mac1", { items: [], projects: null });
    store.saveSession("mac1", "s1", () => saved(1));
    store.saveSession("mac2", "s2", () => saved(1));
    await store.flush();
    await store.forgetMachine("mac1");
    expect(files.has(fileName("list-mac1"))).toBe(false);
    expect(files.has(fileName("session-mac1-s1"))).toBe(false);
    expect(files.has(fileName("session-mac2-s2"))).toBe(true);
  });

  test("pages' own state is kept for the newest pages", async () => {
    const { store } = setup();
    for (let i = 0; i < 32; i += 1) await store.savePageState(`p${i}`, { scroll: i });
    await store.savePageState("p5", { scroll: 50 });
    const states = await store.readPageStates();
    expect(Object.keys(states)).toHaveLength(30);
    expect(states.p0).toBeUndefined();
    expect(states.p5).toEqual({ scroll: 50 });
  });
});

describe("sessionToSave", () => {
  test("keeps a conversation whole while it fits", () => {
    expect(sessionToSave(saved(3))).toEqual(saved(3));
  });

  test("keeps the newest messages of a long one, and forgets where the older ones start", () => {
    const cut = sessionToSave(saved(MAX_MESSAGES + 5));
    expect(cut.stream.messages).toHaveLength(MAX_MESSAGES);
    expect(cut.stream.messages[0].messageId).toBe("m5");
    expect(cut).toMatchObject({ cursor: null, hasMore: true });
  });
});

test("file names never carry a path", () => {
  expect(fileName("session-mac/../x")).toBe("session-mac____x.json");
});
