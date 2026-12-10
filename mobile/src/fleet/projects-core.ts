// Projects first: the list of projects across machines, and one project's sessions with the sessions their agents
// started nested under them. Pure, so the screens and the tests read them the same way.
import type { ProjectResponse, SessionListItem } from "@fleet/api/client";
import { isTopLevel, sessionBucket, sessionUpdatedAt, type SessionBucket } from "@fleet/lib/needs-you";
import { lineageDescendants, nestLineage, type LineageChild, type LineageKind } from "@fleet/lib/session-lineage";
import type { SessionEntry } from "~/fleet/session-list";

/** What a project row needs to know about a project. */
export type ProjectSummary = Pick<ProjectResponse, "id" | "name" | "type" | "position">;

export interface MachineLists {
  machineId: string;
  machineName: string;
  items: readonly SessionListItem[];
  /** The machine's projects, or null before they've been read (or when it couldn't say). */
  projects: readonly ProjectSummary[] | null;
}

/** The key a project's route and row use for sessions with no project. */
export const NO_PROJECT = "none";

export interface ProjectEntry {
  key: string;
  machineId: string;
  machineName: string;
  /** The project's id, or {@link NO_PROJECT} for sessions that have none. */
  projectId: string;
  name: string;
  scratch: boolean;
  needsYou: number;
  working: number;
  /** When a session in it last changed (ms), or 0 when none of the recent sessions are in it. */
  lastActivity: number;
  position: number;
}

const listed = (item: SessionListItem) => isTopLevel(item) && !item.archivedAt;

/**
 * Every machine's projects, the ones with something going on first: needs you, then working, then by when a session in
 * them last changed, then in the machine's own order. Scratch shows only while it has sessions; a user's project shows
 * even when none of the recent sessions are in it, as the desktop's list does.
 */
export function projectEntries(lists: readonly MachineLists[]): ProjectEntry[] {
  const entries: ProjectEntry[] = [];
  for (const { machineId, machineName, items, projects } of lists) {
    const byId = new Map<string, ProjectEntry>();
    const entry = (projectId: string, name: string, scratch: boolean, position: number) => {
      const existing = byId.get(projectId);
      if (existing) return existing;
      const made: ProjectEntry = { key: `${machineId}:${projectId}`, machineId, machineName, projectId, name, scratch, needsYou: 0, working: 0, lastActivity: 0, position };
      byId.set(projectId, made);
      return made;
    };
    for (const project of projects ?? []) {
      if (project.type !== "scratch") entry(project.id, project.name, false, project.position);
    }
    const scratch = projects?.find((project) => project.type === "scratch");
    for (const item of items) {
      if (!listed(item)) continue;
      const known = item.projectId ? projects?.find((project) => project.id === item.projectId) : undefined;
      const target = known
        ? entry(known.id, known.name, known.type === "scratch", known.position)
        : item.projectId
          ? entry(item.projectId, item.projectName?.trim() || "Project", false, Number.MAX_SAFE_INTEGER)
          : entry(NO_PROJECT, scratch ? "No project" : "Scratch", false, Number.MAX_SAFE_INTEGER);
      const bucket = sessionBucket(item);
      if (bucket === "needs-you") target.needsYou += 1;
      else if (bucket === "working") target.working += 1;
      target.lastActivity = Math.max(target.lastActivity, sessionUpdatedAt(item));
    }
    entries.push(...byId.values());
  }
  return entries.sort((a, b) =>
    Number(b.needsYou > 0) - Number(a.needsYou > 0)
    || Number(b.working > 0) - Number(a.working > 0)
    || b.lastActivity - a.lastActivity
    || a.position - b.position
    || a.name.localeCompare(b.name));
}

/** The pinned sessions across machines, in the order the user pinned them. */
export function pinnedEntries(lists: readonly Pick<MachineLists, "machineId" | "machineName" | "items">[]): SessionEntry[] {
  return lists
    .flatMap(({ machineId, machineName, items }) => items
      .filter((item) => listed(item) && item.pinOrder !== null && item.pinOrder !== undefined)
      .map((item) => ({ key: `${machineId}:${item.session.id}`, machineId, machineName, item, bucket: sessionBucket(item) })))
    .sort((a, b) => (a.item.pinOrder ?? 0) - (b.item.pinOrder ?? 0));
}

/** Whether a session belongs in the project with this key. */
export function inProject(item: SessionListItem, projectId: string): boolean {
  return projectId === NO_PROJECT ? !item.projectId : item.projectId === projectId;
}

export interface NestedRow {
  item: SessionListItem;
  kind: LineageKind;
  /** 1 for a session the top one started, 2 for one that one started, … */
  depth: number;
}

/** A session the user started, with every session its agents started under it. */
export interface ProjectGroup {
  key: string;
  root: SessionListItem;
  children: NestedRow[];
  /** The most pressing of the root's and its children's: a child that needs you puts the group under Needs you. */
  bucket: SessionBucket;
  updatedAt: number;
}

export interface ProjectSection {
  key: SessionBucket;
  label: string;
  groups: ProjectGroup[];
}

const LABELS: Record<SessionBucket, string> = { "needs-you": "Needs you", working: "Working", recent: "Recent" };
const RANK: Record<SessionBucket, number> = { "needs-you": 0, working: 1, recent: 2 };

/**
 * One project's sessions: only the ones the user started at the top level, each with the sessions its agents started
 * (and forks) nested under it, in Needs you, Working and Recent. A child whose parent isn't in the list stands on its
 * own. Children that need you or are working come first, then the newest.
 */
export function projectSections(items: readonly SessionListItem[]): ProjectSection[] {
  const { roots, childrenOf } = nestLineage(items.filter(listed));
  const order = (a: LineageChild<SessionListItem>, b: LineageChild<SessionListItem>) =>
    RANK[sessionBucket(a.item)] - RANK[sessionBucket(b.item)] || sessionUpdatedAt(b.item) - sessionUpdatedAt(a.item);
  const sorted = new Map([...childrenOf].map(([id, children]) => [id, [...children].sort(order)]));

  const groups: ProjectGroup[] = roots.map((root) => {
    const children = lineageDescendants(root, sorted).map(({ item, kind, depth }) => ({ item, kind, depth }));
    const all = [root, ...children.map((child) => child.item)];
    const bucket = all.map((item) => sessionBucket(item)).sort((a, b) => RANK[a] - RANK[b])[0];
    return { key: root.session.id, root, children, bucket, updatedAt: Math.max(...all.map(sessionUpdatedAt)) };
  });

  return (["needs-you", "working", "recent"] as const)
    .map((key) => ({ key, label: LABELS[key], groups: groups.filter((group) => group.bucket === key).sort((a, b) => b.updatedAt - a.updatedAt) }))
    .filter((section) => section.groups.length > 0);
}

/** "14 started", "2 started · 1 fork": what a group's children are. */
export function childrenSummary(children: readonly NestedRow[]): string {
  const started = children.filter((child) => child.kind === "started").length;
  const forks = children.filter((child) => child.kind === "fork").length;
  return [started ? `${started} started` : "", forks ? `${forks} ${forks === 1 ? "fork" : "forks"}` : ""].filter(Boolean).join(" · ");
}

/**
 * A project's sessions: those in the app's live list (which events keep current), then the older ones read for the
 * project that the live list doesn't have.
 */
export function mergeProjectItems(live: readonly SessionListItem[], read: readonly SessionListItem[], projectId: string): SessionListItem[] {
  const merged = new Map<string, SessionListItem>();
  for (const item of live) if (inProject(item, projectId)) merged.set(item.session.id, item);
  const liveIds = new Set(live.map((item) => item.session.id));
  for (const item of read) if (!merged.has(item.session.id) && !liveIds.has(item.session.id)) merged.set(item.session.id, item);
  return [...merged.values()];
}
