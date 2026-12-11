/**
 * The session tree's pure parts: where a row goes in a loaded list, and which loaded rows a project shows. The store
 * (`stores/session-tree.ts`) holds the state; everything here takes it as arguments, so it's tested on its own.
 *
 * A project lists the sessions the user started (its roots), pinned first, then by latest activity. Under each are the
 * sessions forked from it or started by its agent, loaded when it opens. See `.weave/plans/project-session-tree.md`.
 */
import type { SessionTreeItem } from "@/api/client";

/** The key Fleet uses for sessions without a project (`projectId=__scratch__`). */
export const SCRATCH_PROJECT_KEY = "__scratch__";

/** How many roots a page holds. */
export const TREE_PAGE_SIZE = 30;

export const projectKeyOf = (item: Pick<SessionTreeItem, "projectId">): string => item.projectId ?? SCRATCH_PROJECT_KEY;

/** Pinned first by pin order, then newest activity first, then id, the order Fleet sends a page in. */
export function compareRoots(a: SessionTreeItem, b: SessionTreeItem): number {
  const pa = a.pinOrder ?? null;
  const pb = b.pinOrder ?? null;
  if (pa !== null || pb !== null) {
    if (pa === null) return 1;
    if (pb === null) return -1;
    if (pa !== pb) return pa - pb;
  }
  return compareActivity(a, b);
}

/** Newest activity first; children of a session come in this order. */
export function compareActivity(a: SessionTreeItem, b: SessionTreeItem): number {
  const ta = a.treeActivityAt ?? "";
  const tb = b.treeActivityAt ?? "";
  if (ta !== tb) return ta < tb ? 1 : -1;
  return a.session.id < b.session.id ? -1 : a.session.id > b.session.id ? 1 : 0;
}

/**
 * The ids with `item` put where it belongs. A row already listed stays where it is (the list doesn't reorder under the
 * reader; a refresh does). `isLastPage` says whether everything older is loaded: when it isn't, a row that sorts after
 * the last loaded one stays out, and "Load more" brings it.
 */
export function insertSorted(
  ids: readonly string[],
  item: SessionTreeItem,
  rowOf: (id: string) => SessionTreeItem | undefined,
  compare: (a: SessionTreeItem, b: SessionTreeItem) => number,
  isLastPage = true,
): string[] {
  const id = item.session.id;
  if (ids.includes(id)) return [...ids];
  const at = ids.findIndex((other) => {
    const row = rowOf(other);
    return row !== undefined && compare(item, row) < 0;
  });
  if (at < 0) return isLastPage ? [...ids, id] : [...ids];
  return [...ids.slice(0, at), id, ...ids.slice(at)];
}

/**
 * The rows a project shows, flat: its loaded roots and every loaded row under them, each once. The session list nests
 * them by lineage itself (`nestLineage`), so this only has to hand over the right rows.
 */
export function rowsUnder(
  rootIds: readonly string[],
  childIdsOf: (parentId: string) => readonly string[] | undefined,
  rowOf: (id: string) => SessionTreeItem | undefined,
): SessionTreeItem[] {
  const out: SessionTreeItem[] = [];
  const seen = new Set<string>();
  const visit = (id: string) => {
    if (seen.has(id)) return;
    seen.add(id);
    const row = rowOf(id);
    if (!row) return;
    out.push(row);
    for (const child of childIdsOf(id) ?? []) visit(child);
  };
  for (const id of rootIds) visit(id);
  return out;
}

/** The loaded ancestors of a row, nearest first, stopping at a loop or a parent that isn't loaded. */
export function loadedAncestors(id: string, rowOf: (id: string) => SessionTreeItem | undefined): string[] {
  const out: string[] = [];
  const seen = new Set([id]);
  for (let parent = rowOf(id)?.treeParentId ?? null; parent && !seen.has(parent); parent = rowOf(parent)?.treeParentId ?? null) {
    seen.add(parent);
    if (!rowOf(parent)) break;
    out.push(parent);
  }
  return out;
}
