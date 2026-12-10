import { describe, expect, test } from "bun:test";
import type { KeyValueStorage } from "./machines-core";
import { PagesSeenStore, isPageNew, newPagesOf } from "./pages-seen-core";

function memory() {
  const data = new Map<string, string>();
  const storage: KeyValueStorage = {
    get: async (key) => data.get(key) ?? null,
    set: async (key, value) => void data.set(key, value),
    remove: async (key) => void data.delete(key),
  };
  return { data, storage };
}

const since = "2026-10-24T09:00:00.000Z";

describe("newPagesOf", () => {
  test("a session with no pages has none new", () => {
    expect(newPagesOf({ pageCount: 0, lastPageShownAt: null }, null, since)).toBe(0);
    expect(newPagesOf({}, null, since)).toBe(0);
  });
  test("a session the phone never opened counts pages shown since it started keeping track", () => {
    expect(newPagesOf({ pageCount: 2, lastPageShownAt: "2026-10-24T10:00:00.0000000+00:00" }, null, since)).toBe(2);
    expect(newPagesOf({ pageCount: 3, lastPageShownAt: "2026-10-24T08:00:00.0000000+00:00" }, null, since)).toBe(0);
  });
  test("after Pages was opened, only pages shown since are new", () => {
    const seen = { at: "2026-10-24T11:00:00.000Z", count: 2 };
    expect(newPagesOf({ pageCount: 2, lastPageShownAt: "2026-10-24T10:59:00.0000000+00:00" }, seen, since)).toBe(0);
    expect(newPagesOf({ pageCount: 4, lastPageShownAt: "2026-10-24T11:05:00.0000000+00:00" }, seen, since)).toBe(2);
  });
  test("a page shown again, or one closed and another shown, is still one new page", () => {
    const seen = { at: "2026-10-24T11:00:00.000Z", count: 3 };
    expect(newPagesOf({ pageCount: 3, lastPageShownAt: "2026-10-24T11:05:00.0000000+00:00" }, seen, since)).toBe(1);
    expect(newPagesOf({ pageCount: 2, lastPageShownAt: "2026-10-24T11:05:00.0000000+00:00" }, seen, since)).toBe(1);
  });
});

describe("one page at a time", () => {
  const t1 = "2026-10-24T10:00:00.0000000+00:00";
  const t2 = "2026-10-24T10:05:00.0000000+00:00";
  const t3 = "2026-10-24T10:10:00.0000000+00:00";

  test("opening one page clears only that page", () => {
    const seen = { at: since, count: 0, opened: { a: t1 } };
    expect(isPageNew({ key: "a", shownAt: t1 }, seen, since)).toBe(false);
    expect(isPageNew({ key: "b", shownAt: t2 }, seen, since)).toBe(true);
  });
  test("a page shown again after it was opened is new again", () => {
    const seen = { at: since, count: 0, opened: { a: t1 } };
    expect(isPageNew({ key: "a", shownAt: t3 }, seen, since)).toBe(true);
  });
  test("pages shown before the phone kept track, or before `at`, aren't new", () => {
    expect(isPageNew({ key: "a", shownAt: "2026-10-24T08:00:00.0000000+00:00" }, null, since)).toBe(false);
    expect(isPageNew({ key: "a", shownAt: t1 }, { at: "2026-10-24T11:00:00.000Z", count: 2 }, since)).toBe(false);
  });
  test("the row counts the tabs not opened yet", () => {
    // Three tabs, newest at t3; the one shown at t1 was opened.
    expect(newPagesOf({ pageCount: 3, lastPageShownAt: t3 }, { at: since, count: 0, opened: { a: t1 } }, since)).toBe(2);
    // All three opened: none new.
    expect(newPagesOf({ pageCount: 3, lastPageShownAt: t3 }, { at: since, count: 0, opened: { a: t1, b: t2, c: t3 } }, since)).toBe(0);
    // Only the newest opened: the other two are still new.
    expect(newPagesOf({ pageCount: 3, lastPageShownAt: t3 }, { at: since, count: 0, opened: { c: t3 } }, since)).toBe(2);
  });
  test("pages opened in the conversation don't come off the row's count of tabs", () => {
    expect(newPagesOf({ pageCount: 2, lastPageShownAt: t2 }, { at: since, count: 0, opened: { "call:x": t3 } }, since)).toBe(2);
  });
  test("a tab shown again after it was opened counts as new on the row", () => {
    expect(newPagesOf({ pageCount: 1, lastPageShownAt: t3 }, { at: since, count: 0, opened: { a: t1 } }, since)).toBe(1);
  });
});

describe("PagesSeenStore", () => {
  test("starts keeping track once, and keeps that time", async () => {
    const { storage } = memory();
    const first = new PagesSeenStore(storage, () => new Date(since));
    await first.load();
    const again = new PagesSeenStore(storage, () => new Date("2026-10-30T00:00:00.000Z"));
    await again.load();
    expect(again.since).toBe(since);
  });

  test("reads a session's seen time on demand and tells listeners when it lands", async () => {
    const { storage } = memory();
    await storage.set("fleet.pages-seen.box-1.s1", JSON.stringify({ at: "2026-10-24T11:00:00.000Z", count: 2 }));
    const store = new PagesSeenStore(storage);
    let heard = 0;
    store.subscribe(() => heard++);
    expect(store.get("box-1", "s1")).toBeUndefined();
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(store.get("box-1", "s1")).toEqual({ at: "2026-10-24T11:00:00.000Z", count: 2 });
    expect(store.get("box-1", "s2")).toBeUndefined();
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(store.get("box-1", "s2")).toBeNull();
    expect(heard).toBe(2);
  });

  test("opening a page keeps it per machine and session, under a key SecureStore accepts", async () => {
    const { storage, data } = memory();
    const store = new PagesSeenStore(storage);
    await store.load();
    const page = { key: "c1", shownAt: "2026-10-24T12:00:00.0000000+00:00" };
    await store.markOpened("https://box:5441", "s1", page);
    expect(store.get("https://box:5441", "s1")).toEqual({ at: store.since, count: 0, opened: { c1: page.shownAt } });
    expect([...data.keys()]).toContain("fleet.pages-seen.https___box_5441.s1");
    expect(new PagesSeenStore(storage).get("https://box:5441", "s2")).toBeUndefined();
  });

  test("opening a page before the session's record is read keeps what was there", async () => {
    const { storage } = memory();
    await storage.set("fleet.pages-seen.box-1.s1", JSON.stringify({ at: "2026-10-24T11:00:00.000Z", count: 2, opened: { a: "2026-10-24T11:30:00.0000000+00:00" } }));
    const store = new PagesSeenStore(storage);
    const seen = await store.markOpened("box-1", "s1", { key: "b", shownAt: "2026-10-24T11:40:00.0000000+00:00" });
    expect(seen).toEqual({ at: "2026-10-24T11:00:00.000Z", count: 2, opened: { a: "2026-10-24T11:30:00.0000000+00:00", b: "2026-10-24T11:40:00.0000000+00:00" } });
    expect(JSON.parse((await storage.get("fleet.pages-seen.box-1.s1"))!)).toEqual(seen);
  });
});
