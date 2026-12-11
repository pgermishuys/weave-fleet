import { describe, expect, it } from "vitest";
import type { SessionTreeItem } from "@/api/client";
import { compareRoots, insertSorted, loadedAncestors, projectKeyOf, rowsUnder, SCRATCH_PROJECT_KEY } from "@/lib/session-tree";

function row(id: string, at: string | null, extra: Partial<SessionTreeItem> = {}): SessionTreeItem {
  return {
    session: { id, title: id, time: { created: 1, updated: 1 } },
    projectId: "p-skate",
    treeParentId: null,
    childCount: 0,
    descendantCount: 0,
    liveCount: 0,
    waitingCount: 0,
    treeActivityAt: at,
    ...extra,
  } as SessionTreeItem;
}

describe("session tree order", () => {
  it("puts pinned sessions first by pin order, then the newest activity", () => {
    const rows = [row("old", "2026-12-01T00:00:00.000Z"), row("pin-2", "2026-11-01T00:00:00.000Z", { pinOrder: 2 }),
      row("new", "2026-12-10T00:00:00.000Z"), row("pin-1", "2026-10-01T00:00:00.000Z", { pinOrder: 1 })];
    expect([...rows].sort(compareRoots).map((r) => r.session.id)).toEqual(["pin-1", "pin-2", "new", "old"]);
  });

  it("files a session without a project under Scratch's key", () => {
    expect(projectKeyOf({ projectId: null })).toBe(SCRATCH_PROJECT_KEY);
    expect(projectKeyOf({ projectId: "p-skate" })).toBe("p-skate");
  });
});

describe("insertSorted", () => {
  const rows = new Map([
    ["a", row("a", "2026-12-10T00:00:00.000Z")],
    ["b", row("b", "2026-12-05T00:00:00.000Z")],
  ]);
  const rowOf = (id: string) => rows.get(id);

  it("puts a new row where its activity belongs", () => {
    rows.set("c", row("c", "2026-12-07T00:00:00.000Z"));
    expect(insertSorted(["a", "b"], rows.get("c")!, rowOf, compareRoots)).toEqual(["a", "c", "b"]);
  });

  it("leaves a row that's already listed where it is, so the list doesn't move under the reader", () => {
    rows.set("b", row("b", "2026-12-11T00:00:00.000Z"));
    expect(insertSorted(["a", "b"], rows.get("b")!, rowOf, compareRoots)).toEqual(["a", "b"]);
  });

  it("keeps out a row older than the last loaded one while older pages aren't loaded", () => {
    rows.set("d", row("d", "2026-11-01T00:00:00.000Z"));
    expect(insertSorted(["a", "b"], rows.get("d")!, rowOf, compareRoots, false)).toEqual(["a", "b"]);
    expect(insertSorted(["a", "b"], rows.get("d")!, rowOf, compareRoots, true)).toEqual(["a", "b", "d"]);
  });
});

describe("rowsUnder", () => {
  it("hands over the roots and everything loaded under them, each once, even in a loop", () => {
    const rows = new Map([["r", row("r", null)], ["c", row("c", null)], ["g", row("g", null)]]);
    const kids = new Map([["r", ["c"]], ["c", ["g", "r"]]]);
    expect(rowsUnder(["r"], (id) => kids.get(id), (id) => rows.get(id)).map((r) => r.session.id)).toEqual(["r", "c", "g"]);
  });
});

describe("loadedAncestors", () => {
  it("walks up the loaded parents, nearest first, and stops at one that isn't loaded", () => {
    const rows = new Map([
      ["g", row("g", null, { treeParentId: "c" })],
      ["c", row("c", null, { treeParentId: "r" })],
      ["r", row("r", null, { treeParentId: "gone" })],
    ]);
    expect(loadedAncestors("g", (id) => rows.get(id))).toEqual(["c", "r"]);
  });
});
