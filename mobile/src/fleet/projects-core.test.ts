import { describe, expect, test } from "bun:test";
import type { SessionListItem } from "@fleet/api/client";
import { childrenSummary, inProject, NO_PROJECT, pinnedEntries, projectEntries, projectSections, type ProjectSummary } from "./projects-core";

const item = (id: string, over: Partial<SessionListItem> & { updated?: number } = {}): SessionListItem => ({
  instanceId: "i", workspaceId: "w", workspaceDirectory: "/home/me/src/ski", workspaceDisplayName: "ski", isolationStrategy: "existing",
  sessionStatus: "idle", instanceStatus: "running", lifecycleStatus: "running", retentionStatus: "kept", typedInstanceStatus: "running",
  isHidden: false, harnessType: "opencode", tags: [], branch: "main",
  session: { id, title: id, time: { created: 1, updated: over.updated ?? 1 } } as SessionListItem["session"],
  ...over,
} as SessionListItem);

const PROJECTS: ProjectSummary[] = [
  { id: "scratch", name: "Scratch", type: "scratch", position: 1 },
  { id: "ski", name: "SkiGame", type: "user", position: 2 },
  { id: "beat", name: "Beatflip", type: "user", position: 3 },
  { id: "empty", name: "Ekko", type: "user", position: 4 },
];
const machine = (items: SessionListItem[], projects: ProjectSummary[] | null = PROJECTS) => ({ machineId: "m1", machineName: "desk", items, projects });

describe("projectEntries", () => {
  test("projects needing you come first, then working, then by last activity, then the machine's order", () => {
    const entries = projectEntries([machine([
      item("a", { projectId: "beat", updated: 50 }),
      item("b", { projectId: "ski", sessionStatus: "active", updated: 10 }),
      item("c", { projectId: "ski", sessionStatus: "waiting_input", updated: 5 }),
      item("d", { projectId: "scratch", updated: 60 }),
    ])]);
    expect(entries.map((e) => [e.name, e.needsYou, e.working])).toEqual([
      ["SkiGame", 1, 1], ["Scratch", 0, 0], ["Beatflip", 0, 0], ["Ekko", 0, 0],
    ]);
    expect(entries[0]).toMatchObject({ key: "m1:ski", projectId: "ski", lastActivity: 10 });
  });
  test("Scratch shows only while it has sessions; an empty user project still shows", () => {
    expect(projectEntries([machine([])]).map((e) => e.name)).toEqual(["SkiGame", "Beatflip", "Ekko"]);
  });
  test("archived sessions and subagents' hidden sessions don't count", () => {
    const [ski] = projectEntries([machine([
      item("a", { projectId: "ski", sessionStatus: "active", archivedAt: "2026-12-01" }),
      item("b", { projectId: "ski", sessionStatus: "active", parentSessionId: "x" }),
      item("c", { projectId: "ski", sessionStatus: "active", isHidden: true }),
    ])]);
    expect([ski.name, ski.working, ski.lastActivity]).toEqual(["SkiGame", 0, 0]);
  });
  test("a project the list names but the projects don't, and sessions with no project, still get a row", () => {
    const names = projectEntries([machine([item("a", { projectId: "new", projectName: "Helix" }), item("b")], null)]).map((e) => [e.name, e.projectId]);
    expect(names).toEqual([["Helix", "new"], ["Scratch", NO_PROJECT]]);
  });
  test("each machine's projects are its own", () => {
    const entries = projectEntries([machine([item("a", { projectId: "ski" })]), { machineId: "m2", machineName: "server", items: [], projects: [{ id: "ski", name: "SkiGame", type: "user", position: 1 }] }]);
    expect(entries.filter((e) => e.name === "SkiGame").map((e) => e.key)).toEqual(["m1:ski", "m2:ski"]);
  });
});

describe("pinnedEntries", () => {
  test("pinned top-level sessions in pin order", () => {
    const pinned = pinnedEntries([machine([item("a", { pinOrder: 2 }), item("b"), item("c", { pinOrder: 1 }), item("d", { pinOrder: 0, archivedAt: "x" })])]);
    expect(pinned.map((p) => p.item.session.id)).toEqual(["c", "a"]);
  });
});

describe("inProject", () => {
  test("by project id, or no project for NO_PROJECT", () => {
    expect(inProject(item("a", { projectId: "ski" }), "ski")).toBe(true);
    expect(inProject(item("a", { projectId: "ski" }), NO_PROJECT)).toBe(false);
    expect(inProject(item("a"), NO_PROJECT)).toBe(true);
  });
});

describe("projectSections", () => {
  test("only sessions the user started are at the top; what their agents started nests under them", () => {
    const sections = projectSections([
      item("ork", { updated: 5 }),
      item("k1", { spawnedBySessionId: "ork", spawnKind: "api", updated: 4 }),
      item("k2", { spawnedBySessionId: "ork", spawnKind: "api", sessionStatus: "active", updated: 3 }),
      item("k2a", { spawnedBySessionId: "k2", spawnKind: "api", updated: 2 }),
      item("solo", { updated: 9 }),
    ]);
    expect(sections.map((s) => [s.label, s.groups.map((g) => g.root.session.id)])).toEqual([["Working", ["ork"]], ["Recent", ["solo"]]]);
    const ork = sections[0].groups[0];
    // The working child first, with its own child under it, then the rest by time.
    expect(ork.children.map((c) => [c.item.session.id, c.depth, c.kind])).toEqual([["k2", 1, "started"], ["k2a", 2, "started"], ["k1", 1, "started"]]);
    expect(ork.updatedAt).toBe(5);
  });
  test("a child that needs you puts its group under Needs you", () => {
    const sections = projectSections([item("ork"), item("k", { spawnedBySessionId: "ork", sessionStatus: "waiting_input" })]);
    expect(sections.map((s) => s.key)).toEqual(["needs-you"]);
  });
  test("a child whose parent isn't listed, or that the user moved out, stands on its own", () => {
    const sections = projectSections([
      item("k", { spawnedBySessionId: "gone" }),
      item("ork"),
      item("out", { spawnedBySessionId: "ork", lineageDetachedAt: "2026-12-01" }),
    ]);
    expect(sections[0].groups.map((g) => [g.root.session.id, g.children.length])).toEqual([["k", 0], ["ork", 0], ["out", 0]]);
  });
});

describe("childrenSummary", () => {
  test("started and forks", () => {
    const row = (kind: "started" | "fork" | "subagent") => ({ item: item("x"), kind, depth: 1 });
    expect(childrenSummary([row("started"), row("started"), row("fork")])).toBe("2 started · 1 fork");
    expect(childrenSummary([row("fork"), row("fork")])).toBe("2 forks");
    expect(childrenSummary([])).toBe("");
  });
});
