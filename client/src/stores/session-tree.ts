import { defineStore } from "pinia";
import { shallowRef } from "vue";
import type { ProjectResponse, SessionListItem, SessionTreeItem, SessionTreePage } from "@/api/client";
import {
  compareActivity,
  compareRoots,
  insertSorted,
  loadedAncestors,
  projectKeyOf,
  rowsUnder,
  SCRATCH_PROJECT_KEY,
  TREE_PAGE_SIZE,
} from "@/lib/session-tree";

/** The most sessions without a project the list counts; there are none at all on a machine set up since projects. */
const UNGROUPED_PROBE_LIMIT = 200;

export interface TreeRoots {
  ids: string[];
  /** The cursor for the next page; null once everything is loaded. */
  nextBefore: string | null;
  loading: boolean;
  loaded: boolean;
  error: string | null;
}

export interface TreeChildren {
  ids: string[];
  /** False while only the working ones came with a page of roots: opening the parent fetches them all. */
  complete: boolean;
  loading: boolean;
  error: string | null;
}

const SELECTED_KEY = "weave:session-tree:project";
const IDS_PER_REQUEST = 50;

function readSelected(): string | null {
  try {
    return globalThis.localStorage?.getItem(SELECTED_KEY) ?? null;
  } catch {
    return null;
  }
}

// Loaded when first asked, once: the sessions store loads this store, and much loads the sessions store.
let apiClient: Promise<typeof import("@/lib/api-client")> | null = null;

async function readJson<T>(path: string): Promise<T> {
  apiClient ??= import("@/lib/api-client");
  const { apiFetch } = await apiClient;
  const response = await apiFetch(path);
  if (!response.ok) throw new Error(`Fleet answered ${response.status}`);
  return (await response.json()) as T;
}

const reasonOf = (error: unknown) => error instanceof Error ? error.message : String(error);

/**
 * The sidebar's sessions on the live machine, a project at a time: the project list with its counts, each picked
 * project's roots a page at a time, and a session's children once it's opened. Rows only ever come from Fleet's tree
 * reads, and live events keep the loaded ones current (`composables/use-session-tree-updates.ts`).
 */
export const useSessionTreeStore = defineStore("session-tree", () => {
  const projects = shallowRef<readonly ProjectResponse[]>([]);
  const projectsLoaded = shallowRef(false);
  const projectsError = shallowRef<string | null>(null);
  /** Sessions from before every session had a project, listed as one more entry ("Ungrouped"); null while none. */
  const ungrouped = shallowRef<ProjectResponse | null>(null);
  const rows = shallowRef<ReadonlyMap<string, SessionTreeItem>>(new Map());
  const roots = shallowRef<ReadonlyMap<string, TreeRoots>>(new Map());
  const children = shallowRef<ReadonlyMap<string, TreeChildren>>(new Map());
  const selectedProject = shallowRef<string | null>(readSelected());

  const rowOf = (id: string) => rows.value.get(id);

  function setRoots(key: string, patch: Partial<TreeRoots>): void {
    const before = roots.value.get(key) ?? { ids: [], nextBefore: null, loading: false, loaded: false, error: null };
    roots.value = new Map(roots.value).set(key, { ...before, ...patch });
  }

  function setChildren(parentId: string, patch: Partial<TreeChildren>): void {
    const before = children.value.get(parentId) ?? { ids: [], complete: false, loading: false, error: null };
    children.value = new Map(children.value).set(parentId, { ...before, ...patch });
  }

  /** Keeps rows Fleet sent, merged over what was loaded (live patches made since stay until Fleet says otherwise). */
  function putRows(items: readonly SessionTreeItem[]): void {
    if (items.length === 0) return;
    const next = new Map(rows.value);
    for (const item of items) next.set(item.session.id, { ...next.get(item.session.id), ...item });
    rows.value = next;
  }

  /** Files rows that came with a page under their parents: the working descendants of the page's roots. */
  function fileDescendants(items: readonly SessionTreeItem[]): void {
    for (const item of items) {
      const parent = item.treeParentId;
      if (!parent) continue;
      const known = children.value.get(parent);
      if (known?.complete) {
        setChildren(parent, { ids: insertSorted(known.ids, item, rowOf, compareActivity) });
      } else {
        setChildren(parent, { ids: insertSorted(known?.ids ?? [], item, rowOf, compareActivity), complete: false });
      }
    }
  }

  function selectProject(key: string | null): void {
    selectedProject.value = key;
    try {
      if (key) globalThis.localStorage?.setItem(SELECTED_KEY, key);
      else globalThis.localStorage?.removeItem(SELECTED_KEY);
    } catch {
      // Private mode: the pick lasts for this page.
    }
  }

  async function loadProjects(): Promise<void> {
    try {
      const firstTime = !projectsLoaded.value;
      projects.value = await readJson<ProjectResponse[]>("/api/projects");
      projectsLoaded.value = true;
      // Fleet files every new session under a project, so sessions without one only ever go: one look is enough.
      if (firstTime) await loadUngrouped();
      projectsError.value = null;
    } catch (error) {
      projectsError.value = reasonOf(error);
    }
  }

  /**
   * Loads a project's roots: the first page, the next one (`more`), or the pages already loaded again (`refresh`, after a
   * reconnect or a change Fleet didn't describe).
   */
  async function loadRoots(key: string, options: { more?: boolean; refresh?: boolean } = {}): Promise<void> {
    const state = roots.value.get(key);
    if (state?.loading) return;
    if (options.more && !state?.nextBefore) return;
    if (!options.more && !options.refresh && state?.loaded) return;
    setRoots(key, { loading: true, error: null });
    const limit = options.refresh ? Math.max(TREE_PAGE_SIZE, state?.ids.length ?? 0) : TREE_PAGE_SIZE;
    const query = new URLSearchParams({ projectId: key, limit: String(limit) });
    if (options.more && state?.nextBefore) query.set("before", state.nextBefore);
    try {
      const page = await readJson<SessionTreePage>(`/api/sessions/tree?${query}`);
      putRows(page.items);
      const pageRoots = page.items.filter((item) => !item.treeParentId).map((item) => item.session.id);
      const ids = options.more ? [...(state?.ids ?? []).filter((id) => !pageRoots.includes(id)), ...pageRoots] : pageRoots;
      setRoots(key, { ids, nextBefore: page.nextBefore, loading: false, loaded: true });
      fileDescendants(page.items);
    } catch (error) {
      setRoots(key, { loading: false, error: reasonOf(error) });
    }
  }

  /** Loads every child of a session, and theirs, so an opened family shows whole, the way the list always has. */
  async function loadChildren(parentId: string): Promise<void> {
    const state = children.value.get(parentId);
    if (state?.loading || state?.complete) return;
    setChildren(parentId, { loading: true, error: null });
    try {
      const page = await readJson<SessionTreePage>(`/api/sessions/tree?parentId=${encodeURIComponent(parentId)}`);
      putRows(page.items);
      const ids = [...page.items].sort(compareActivity).map((item) => item.session.id);
      setChildren(parentId, { ids, complete: true, loading: false });
      await Promise.all(page.items.filter((item) => item.childCount > 0).map((item) => loadChildren(item.session.id)));
    } catch (error) {
      setChildren(parentId, { loading: false, error: reasonOf(error) });
    }
  }

  /** Puts a row in the lists it belongs to, out of any it left (moved to another project or out of its parent). */
  function place(item: SessionTreeItem): void {
    const id = item.session.id;
    const key = projectKeyOf(item);
    for (const [projectKey, state] of roots.value) {
      if (state.ids.includes(id) && (projectKey !== key || item.treeParentId)) {
        setRoots(projectKey, { ids: state.ids.filter((other) => other !== id) });
      }
    }
    for (const [parentId, state] of children.value) {
      if (state.ids.includes(id) && parentId !== item.treeParentId) {
        setChildren(parentId, { ids: state.ids.filter((other) => other !== id) });
      }
    }
    if (item.treeParentId) {
      const state = children.value.get(item.treeParentId);
      if (state) setChildren(item.treeParentId, { ids: insertSorted(state.ids, item, rowOf, compareActivity) });
      return;
    }
    const state = roots.value.get(key);
    if (state?.loaded) setRoots(key, { ids: insertSorted(state.ids, item, rowOf, compareRoots, state.nextBefore === null) });
  }

  /** Fetches rows again by id and files them; ids Fleet no longer lists leave the tree. */
  async function refreshRows(ids: readonly string[]): Promise<void> {
    const unique = [...new Set(ids)];
    for (let i = 0; i < unique.length; i += IDS_PER_REQUEST) {
      const batch = unique.slice(i, i + IDS_PER_REQUEST);
      let page: SessionTreePage;
      try {
        page = await readJson<SessionTreePage>(`/api/sessions/tree?ids=${batch.map(encodeURIComponent).join(",")}`);
      } catch {
        continue;
      }
      putRows(page.items);
      for (const item of page.items) place(item);
      const found = new Set(page.items.map((item) => item.session.id));
      for (const id of batch) if (!found.has(id)) removeRow(id);
    }
  }

  /** A row and the loaded rows above it, fetched again: their counts and activity moved. */
  async function refreshWithAncestors(id: string): Promise<void> {
    await refreshRows([id, ...loadedAncestors(id, rowOf)]);
  }

  function patchRow(id: string, patch: Partial<SessionListItem>): void {
    const row = rows.value.get(id);
    if (!row) return;
    rows.value = new Map(rows.value).set(id, { ...row, ...patch });
  }

  function removeRow(id: string): void {
    if (!rows.value.has(id) && ![...roots.value.values()].some((state) => state.ids.includes(id))) return;
    const next = new Map(rows.value);
    next.delete(id);
    rows.value = next;
    for (const [key, state] of roots.value) {
      if (state.ids.includes(id)) setRoots(key, { ids: state.ids.filter((other) => other !== id) });
    }
    for (const [parentId, state] of children.value) {
      if (state.ids.includes(id)) setChildren(parentId, { ids: state.ids.filter((other) => other !== id) });
    }
    if (children.value.has(id)) {
      const nextChildren = new Map(children.value);
      nextChildren.delete(id);
      children.value = nextChildren;
    }
  }

  /** The rows a project shows: its loaded roots and everything loaded under them. */
  function rowsForProject(key: string): SessionTreeItem[] {
    return rowsUnder(roots.value.get(key)?.ids ?? [], (id) => children.value.get(id)?.ids, rowOf);
  }

  /** Whether any sessions have no project, and how many (up to a page). Fleet's project list has no entry for them. */
  async function loadUngrouped(): Promise<void> {
    try {
      const page = await readJson<SessionTreePage>(
        `/api/sessions/tree?projectId=${SCRATCH_PROJECT_KEY}&limit=${UNGROUPED_PROBE_LIMIT}`);
      const roots = page.items.filter((item) => item.treeParentId === null);
      if (roots.length === 0) {
        ungrouped.value = null;
        return;
      }
      const latest = roots.map((item) => item.treeActivityAt).sort().at(-1) ?? null;
      ungrouped.value = {
        id: SCRATCH_PROJECT_KEY,
        name: "Ungrouped",
        description: null,
        type: "ungrouped",
        position: Number.MAX_SAFE_INTEGER,
        sessionCount: roots.length,
        rootCount: roots.length,
        liveCount: page.items.reduce((sum, item) => sum + (item.activityStatus === "busy" ? 1 : 0), 0),
        waitingCount: page.items.reduce((sum, item) => sum + (item.sessionStatus === "waiting_input" ? 1 : 0), 0),
        lastActivityAt: latest,
        createdAt: latest ?? "",
        updatedAt: latest ?? "",
      };
    } catch {
      // Not worth an error of its own: the projects still list.
    }
  }

  /** After a reconnect: everything on screen again, since events sent meanwhile are gone. */
  async function refreshLoaded(): Promise<void> {
    await loadProjects();
    await loadUngrouped();
    const loadedKeys = [...roots.value].filter(([, state]) => state.loaded).map(([key]) => key);
    await Promise.all(loadedKeys.map((key) => loadRoots(key, { refresh: true })));
    const opened = [...children.value].filter(([, state]) => state.complete).map(([id]) => id);
    for (const id of opened) setChildren(id, { complete: false });
    await Promise.all(opened.map((id) => loadChildren(id)));
  }

  return {
    projects,
    projectsLoaded,
    projectsError,
    ungrouped,
    rows,
    roots,
    children,
    selectedProject,
    selectProject,
    loadProjects,
    loadRoots,
    loadChildren,
    refreshRows,
    refreshWithAncestors,
    refreshLoaded,
    patchRow,
    removeRow,
    place,
    rowsForProject,
    rowOf,
    SCRATCH_PROJECT_KEY,
  };
});
