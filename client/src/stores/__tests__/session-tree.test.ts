import { createPinia, setActivePinia } from "pinia";
import { beforeEach, describe, expect, it, vi } from "vitest";
import type { SessionTreeItem } from "@/api/client";
import { useSessionTreeStore } from "@/stores/session-tree";
import { useSessionsStore } from "@/stores/sessions";

const { answers, asked } = vi.hoisted(() => ({
  answers: new Map<string, unknown>(),
  asked: [] as string[],
}));

vi.mock("@/lib/api-client", () => ({
  apiFetch: vi.fn(async (path: string) => {
    asked.push(path);
    const body = answers.get(path);
    if (body === undefined) return new Response("", { status: 404 });
    return new Response(JSON.stringify(body), { status: 200 });
  }),
}));

function row(id: string, at: string, extra: Partial<SessionTreeItem> = {}): SessionTreeItem {
  return {
    session: { id, title: `Session ${id}`, time: { created: 1, updated: 1 } },
    projectId: "p-skate",
    retentionStatus: "active",
    treeParentId: null,
    childCount: 0,
    descendantCount: 0,
    liveCount: 0,
    waitingCount: 0,
    treeActivityAt: at,
    ...extra,
  } as SessionTreeItem;
}

const ids = (items: readonly SessionTreeItem[]) => items.map((item) => item.session.id);

beforeEach(() => {
  setActivePinia(createPinia());
  answers.clear();
  asked.length = 0;
  localStorage.clear();
});

describe("session tree store", () => {
  it("lists sessions without a project as Ungrouped, looked for once with the first read of the projects", async () => {
    answers.set("/api/projects", []);
    answers.set("/api/sessions/tree?projectId=__scratch__&limit=200", {
      items: [
        row("old-1", "2026-10-01T10:00:00.000Z", { projectId: null }),
        row("old-2", "2026-10-03T10:00:00.000Z", { projectId: null }),
        row("old-kid", "2026-10-04T10:00:00.000Z", { projectId: null, treeParentId: "old-1" }),
      ],
      nextBefore: null,
    });
    const tree = useSessionTreeStore();
    await tree.loadProjects();
    await tree.loadProjects();

    expect(tree.ungrouped).toMatchObject({ id: "__scratch__", name: "Ungrouped", rootCount: 2, lastActivityAt: "2026-10-03T10:00:00.000Z" });
    expect(asked.filter((path) => path.includes("__scratch__"))).toHaveLength(1);
  });

  it("counts a retrying session or one with running work as live in Ungrouped, as the server does", async () => {
    answers.set("/api/projects", []);
    answers.set("/api/sessions/tree?projectId=__scratch__&limit=200", {
      items: [
        row("busy", "2026-10-01T10:00:00.000Z", { projectId: null, activityStatus: "busy" }),
        row("retry", "2026-10-02T10:00:00.000Z", { projectId: null, activityStatus: "retry" }),
        row("bg", "2026-10-03T10:00:00.000Z", { projectId: null, activityStatus: "idle", runningWorkCount: 2 }),
        row("idle", "2026-10-04T10:00:00.000Z", { projectId: null, activityStatus: "idle" }),
      ],
      nextBefore: null,
    });
    const tree = useSessionTreeStore();
    await tree.loadProjects();

    expect(tree.ungrouped?.liveCount).toBe(3);
  });

  it("has no Ungrouped entry while every session has a project", async () => {
    answers.set("/api/projects", []);
    answers.set("/api/sessions/tree?projectId=__scratch__&limit=200", { items: [], nextBefore: null });
    const tree = useSessionTreeStore();
    await tree.loadProjects();

    expect(tree.ungrouped).toBeNull();
  });

  it("loads a project's roots, with the working sessions under them filed under their parents", async () => {
    answers.set("/api/sessions/tree?projectId=p-skate&limit=10", {
      items: [
        row("r1", "2026-12-11T10:00:00.000Z", { childCount: 3, liveCount: 1 }),
        row("r2", "2026-12-10T10:00:00.000Z"),
        row("c1", "2026-12-11T10:00:00.000Z", { treeParentId: "r1" }),
      ],
      nextBefore: "cursor-1",
    });
    const tree = useSessionTreeStore();
    await tree.loadRoots("p-skate");

    expect(tree.roots.get("p-skate")).toMatchObject({ ids: ["r1", "r2"], nextBefore: "cursor-1", loaded: true });
    expect(tree.children.get("r1")).toMatchObject({ ids: ["c1"], complete: false });
    expect(ids(tree.rowsForProject("p-skate"))).toEqual(["r1", "c1", "r2"]);
  });

  it("loads the next page after the last one, and asks once while a page is loading", async () => {
    answers.set("/api/sessions/tree?projectId=p-skate&limit=10", { items: [row("r1", "2026-12-11T10:00:00.000Z")], nextBefore: "c1" });
    answers.set("/api/sessions/tree?projectId=p-skate&limit=10&before=c1", { items: [row("r0", "2026-11-01T10:00:00.000Z")], nextBefore: null });
    const tree = useSessionTreeStore();
    await Promise.all([tree.loadRoots("p-skate"), tree.loadRoots("p-skate")]);
    await tree.loadRoots("p-skate", { more: true });

    expect(tree.roots.get("p-skate")).toMatchObject({ ids: ["r1", "r0"], nextBefore: null });
    expect(asked.filter((path) => path.startsWith("/api/sessions/tree?projectId"))).toHaveLength(2);
  });

  it("loads an opened session's children, and theirs, so the family shows whole", async () => {
    answers.set("/api/sessions/tree?parentId=r1", { items: [row("c1", "2026-12-01T00:00:00.000Z", { treeParentId: "r1", childCount: 1 })], nextBefore: null });
    answers.set("/api/sessions/tree?parentId=c1", { items: [row("g1", "2026-12-01T00:00:00.000Z", { treeParentId: "c1" })], nextBefore: null });
    const tree = useSessionTreeStore();
    await tree.loadChildren("r1");

    expect(tree.children.get("r1")).toMatchObject({ ids: ["c1"], complete: true });
    expect(tree.children.get("c1")).toMatchObject({ ids: ["g1"], complete: true });
  });

  it("files a session started meanwhile under its loaded parent, and a new root at the top of its project", async () => {
    answers.set("/api/sessions/tree?projectId=p-skate&limit=10", { items: [row("r1", "2026-12-10T00:00:00.000Z", { childCount: 1 })], nextBefore: null });
    answers.set("/api/sessions/tree?parentId=r1", { items: [row("c1", "2026-12-10T00:00:00.000Z", { treeParentId: "r1" })], nextBefore: null });
    answers.set("/api/sessions/tree?ids=c2,r9", {
      items: [row("c2", "2026-12-11T09:00:00.000Z", { treeParentId: "r1" }), row("r9", "2026-12-11T09:00:00.000Z")],
      nextBefore: null,
    });
    const tree = useSessionTreeStore();
    await tree.loadRoots("p-skate");
    await tree.loadChildren("r1");
    await tree.refreshRows(["c2", "r9"]);

    expect(tree.children.get("r1")?.ids).toEqual(["c2", "c1"]);
    expect(tree.roots.get("p-skate")?.ids).toEqual(["r9", "r1"]);
  });

  it("moves a session to the project it was moved to, and drops one Fleet no longer lists", async () => {
    answers.set("/api/sessions/tree?projectId=p-skate&limit=10", {
      items: [row("r1", "2026-12-10T00:00:00.000Z"), row("r2", "2026-12-09T00:00:00.000Z")],
      nextBefore: null,
    });
    answers.set("/api/sessions/tree?projectId=p-docs&limit=10", { items: [], nextBefore: null });
    answers.set("/api/sessions/tree?ids=r1,r2", { items: [row("r1", "2026-12-10T00:00:00.000Z", { projectId: "p-docs" })], nextBefore: null });
    const tree = useSessionTreeStore();
    await tree.loadRoots("p-skate");
    await tree.loadRoots("p-docs");
    await tree.refreshRows(["r1", "r2"]);

    expect(tree.roots.get("p-skate")?.ids).toEqual([]);
    expect(tree.roots.get("p-docs")?.ids).toEqual(["r1"]);
    expect(tree.rowOf("r2")).toBeUndefined();
  });

  it("gets every live patch the sessions store makes, and lends its rows to sessionById", async () => {
    answers.set("/api/sessions/tree?projectId=p-skate&limit=10", { items: [row("r1", "2026-12-10T00:00:00.000Z")], nextBefore: null });
    const tree = useSessionTreeStore();
    await tree.loadRoots("p-skate");
    const sessions = useSessionsStore();

    sessions.patchSession("r1", { activityStatus: "busy" });
    expect(tree.rowOf("r1")?.activityStatus).toBe("busy");
    expect(sessions.sessionById("r1")?.session.title).toBe("Session r1");

    sessions.removeSession("r1");
    expect(tree.roots.get("p-skate")?.ids).toEqual([]);
  });

});
