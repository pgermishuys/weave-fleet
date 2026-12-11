<script setup lang="ts">
import { computed, onMounted, onUnmounted, shallowRef, useTemplateRef, watch } from "vue";
import { useLocation, useRouter } from "@tanstack/vue-router";
import { Archive, ArchiveRestore, ArrowLeft, FolderPlus, Plus, Search, X } from "lucide-vue-next";
import { storeToRefs } from "pinia";
import type { ProjectResponse, SessionListItem } from "@/api/client";
import { useProjects } from "@/composables/use-projects";
import { useSessions } from "@/composables/use-sessions";
import { useRunningWorkAcrossSessions } from "@/composables/use-running-work";
import { runningSubagentsBySession } from "@/lib/session-lineage";
import { useMoveSession } from "@/composables/use-session-actions";
import { useArchiveQueueStore } from "@/stores/archive-queue";
import { useLineageMovesStore } from "@/stores/lineage-moves";
import { useSessionPinsStore } from "@/stores/session-pins";
import { isPinned, splitPinned } from "@/lib/session-pins";
import {
  PINNED_GROUP_ID,
  buildProjectGroups,
  draftGroupIdFor,
  draftGroupKeyFor,
  filterProjectGroups,
  pinnedProjectGroup,
  sessionMatchesQuery,
  type ProjectTreeGroup,
} from "@/lib/session-project-groups";
import { useSessionSelectionStore } from "@/stores/session-selection";
import { useSessionsStore } from "@/stores/sessions";
import { machineGroupKey, projectGroupKey, useSidebarStore } from "@/stores/sidebar";
import { useWorkspaceUiStore } from "@/stores/workspace-ui";
import { useSettingsNav } from "@/composables/use-settings-nav";
import { useMachinesStore, type MachineEntry } from "@/stores/machines";

import SessionListFootChips from "@/components/sessions/SessionListFootChips.vue";
import { Button } from "@/components/ui/button";
import MachineHeader from "./MachineHeader.vue";
import MachineSessionsGroup from "./MachineSessionsGroup.vue";
import NewProjectDialog from "./NewProjectDialog.vue";

import ProjectGroup from "./ProjectGroup.vue";
import ProjectList from "./ProjectList.vue";
import { EmptyState } from "@/components/ui/empty-state";
import { ErrorNote } from "@/components/ui/error-note";
import { useSessionTreeStore } from "@/stores/session-tree";
import { SCRATCH_PROJECT_KEY } from "@/lib/session-tree";
import { useSessionTreeUpdates } from "@/composables/use-session-tree-updates";
import { useSessionSearch } from "@/composables/use-session-search";
import { Spinner } from "@/components/ui/spinner";

interface ActiveSessionDrag {
  sessionId: string;
  projectId: string | null;
}


const sessionsStore = useSessionsStore();
const archiveQueue = useArchiveQueueStore();
const lineageMoves = useLineageMovesStore();
const pins = useSessionPinsStore();
const selection = useSessionSelectionStore();
const sidebarStore = useSidebarStore();
const workspaceUiStore = useWorkspaceUiStore();
const { newSessionDraftRow, newSessionMachine, sessionRowKeys } = storeToRefs(workspaceUiStore);
const router = useRouter();

let releaseSessionList: (() => void) | null = null;
onMounted(() => {
  releaseSessionList = sidebarStore.registerSessionList();
});
onUnmounted(() => {
  releaseSessionList?.();
  clearTimeout(dragUnderwayTimer);
  selection.clear();
  window.removeEventListener("keydown", handleSelectionKeydown);
});

function handleSelectionKeydown(event: KeyboardEvent): void {
  if (event.key === "Escape" && selection.isSelecting) {
    selection.clear();
  }
}

onMounted(() => {
  window.addEventListener("keydown", handleSelectionKeydown);
});
const pathname = useLocation({
  select: (location) => location.pathname,
});

const { moveSession } = useMoveSession();

const { activeSessionId, retentionStatus } = storeToRefs(sessionsStore);
const {
  isLoading: isSessionsLoading,
  error: sessionsError,
  refetch: refetchSessions,
} = useSessions({ retentionStatus });
const {
  projects,
  isLoading: areProjectsLoading,
  error: projectsError,
  refetch: refetchProjects,
} = useProjects();

const sessions = computed(() => {
  return sessionsStore.sessions.filter((session) => {
    if (session.parentSessionId) {
      return false;
    }

    // Waiting on Undo: gone from the list, not yet archived on the server.
    if (archiveQueue.pendingIds.has(session.session.id)) {
      return false;
    }

    if (retentionStatus.value === "all") {
      return true;
    }

    return session.retentionStatus === retentionStatus.value;
  });
});

const isArchivedView = computed(() => retentionStatus.value === "archived");

/** The session being dragged in the list, from where (app state, not the drag's own data). */
const activeSessionDrag = shallowRef<ActiveSessionDrag | null>(null);

/**
 * Whether the drag has got under way, a moment after dragstart. Chrome cancels a drag whose row moves during
 * dragstart, so the empty Pinned group (which pushes the rows down) waits for this.
 */
const isSessionDragUnderway = shallowRef(false);
let dragUnderwayTimer: ReturnType<typeof setTimeout> | undefined;

/** Pinned sessions (and what came from them) sit in the Pinned group above the projects; the rest in their projects. */
const pinnedSplit = computed(() => isArchivedView.value
  ? { pinned: [] as SessionListItem[], rest: sessions.value }
  : splitPinned(sessions.value));

// What every session's agent has running: a chip on its row, and its running subagents nested under it.
const { running: runningWork, groups: runningWorkGroups } = useRunningWorkAcrossSessions();
const runningCounts = computed(() => new Map(runningWorkGroups.value.map((group) => [group.sessionId, group.items.length])));
const runningSubagents = computed(() => runningSubagentsBySession(runningWork.value));

// Other machines: every machine is listed, in a fixed order (home, then the others as they were added), so switching
// machines moves no heading: only the open row changes. The live one is listed in full, the rest as their last polled list.
const machines = useMachinesStore();
const { openAddMachine } = useSettingsNav();
const { entries: machineEntries, hasMachines, others: machineSessions } = storeToRefs(machines);
const showMachines = computed(() => hasMachines.value && !isArchivedView.value);
const liveMachineEntry = computed(() => machineEntries.value.find((entry) => entry.isLive) ?? machineEntries.value[0]);
const listedMachines = computed(() => (showMachines.value ? machineEntries.value : [liveMachineEntry.value]));
// Folding the live machine hides its whole tree; without other machines there's no heading to fold it with.
const liveMachineExpanded = computed(() => !showMachines.value || !sidebarStore.isGroupCollapsed(machineGroupKey(machines.liveKey)));

function handleToggleLiveMachine(): void {
  sidebarStore.toggleGroupCollapsed(machineGroupKey(machines.liveKey));
}

let stopMachinePolling: (() => void) | null = null;
watch(hasMachines, (has) => {
  if (has && !stopMachinePolling) {
    stopMachinePolling = machines.startPolling();
  } else if (!has && stopMachinePolling) {
    stopMachinePolling();
    stopMachinePolling = null;
  }
}, { immediate: true });
onUnmounted(() => stopMachinePolling?.());

watch(
  () => sessionsStore.sessions.map((item) => item.session.id),
  (ids) => machines.rememberLiveSessions(ids),
);

const sessionsList = useTemplateRef<HTMLElement>("sessionsList");

/** Opening another machine's session happens in place, without a reload: its views ask its machine. */
function handleMachineSessionOpen(machine: MachineEntry, session: SessionListItem): void {
  machines.rememberSessions(machine.key, [session.session.id]);
  void router.navigate({
    to: "/sessions/$id",
    params: { id: session.session.id },
    search: { instanceId: session.instanceId || undefined, parentSessionId: undefined },
  });
}

/** Work here on another machine: the same as opening one of its sessions, landing on its first page. */
function handleWorkHere(machine: MachineEntry): void {
  machines.setCurrent(machine.key);
  void router.navigate({ to: "/" });
}

const searchQuery = shallowRef("");

function isProjectExpanded(projectId: string): boolean {
  return !sidebarStore.isGroupCollapsed(projectGroupKey(machines.liveKey, projectId));
}

const isNewProjectDialogOpen = shallowRef(false);
/** The machine the New Project dialog opens on: a heading's New project on …, else (null) the machine you're on. */
const newProjectMachine = shallowRef<string | null>(null);


watch(
  [pathname, sessions],
  ([nextPath, nextSessions]) => {
    if (!nextPath.startsWith("/sessions/")) {
      return;
    }

    const sessionId = decodeURIComponent(nextPath.slice("/sessions/".length));
    const matchingSession = nextSessions.find((session) => session.session.id === sessionId);

    if (matchingSession) {
      activeSessionId.value = matchingSession.session.id;
      sidebarStore.setActiveRail("sessions");
    }
  },
  { immediate: true },
);

/**
 * The session open now (`/sessions/$id`) and the machine it's on, the one AppShell asks for it. Its row is the one
 * marked open, on whichever machine's list it's in.
 */
const openSessionId = computed(() => {
  const path = pathname.value;
  if (!path.startsWith("/sessions/") || path === "/sessions/new") return null;
  return decodeURIComponent(path.slice("/sessions/".length));
});
const openSessionMachineKey = computed(() => (openSessionId.value ? machines.sessionTarget(openSessionId.value).key : null));
/** This machine's open row: none while a session on another machine is open, so only one row is ever marked. */
const liveActiveSessionId = computed(() =>
  openSessionMachineKey.value && openSessionMachineKey.value !== machines.liveKey ? null : activeSessionId.value);

const normalizedQuery = computed(() => searchQuery.value.trim().toLowerCase());
const projectsById = computed(() => {
  return new Map(projects.value.map((project) => [project.id, project]));
});
const isLoading = computed(() => isSessionsLoading.value || areProjectsLoading.value);
const isNewSessionOpen = computed(() => pathname.value === "/sessions/new");

/**
 * The group the draft's session will land in: its project, or Scratch (where the server puts a
 * session without one), keyed the way the grouping below keys it.
 */
const draftMachineKey = computed(() => newSessionMachine.value ?? machines.currentKey);
const draftGroupKey = computed<string | null>(() => {
  const draft = newSessionDraftRow.value;
  // A draft for another machine shows in that machine's group.
  if (!draft || draftMachineKey.value !== machines.liveKey) {
    return null;
  }
  return draftGroupKeyFor(draft.projectId, projects.value);
});
const errorMessage = computed(() => {
  const error = sessionsError.value ?? projectsError.value;
  // Working in another machine that stopped answering: say which, not the browser's "Failed to fetch".
  if (error && hasMachines.value && !machines.live.isHome && !machines.liveReachable) return `Can't reach ${machines.live.name}.`;
  return error;
});
const hasSessions = computed(() => sessions.value.length > 0);

const projectGroups = computed<ProjectTreeGroup[]>(() => buildProjectGroups(pinnedSplit.value.rest, projects.value, draftGroupKey.value));

function matchesQuery(session: SessionListItem): boolean {
  return sessionMatchesQuery(session, normalizedQuery.value, projectsById.value);
}

const filteredPinnedSessions = computed(() => normalizedQuery.value
  ? pinnedSplit.value.pinned.filter(matchesQuery)
  : pinnedSplit.value.pinned);

/** The Pinned group, shaped like a project. It shows while it has sessions, and during a drag so one can be dropped in. */
const pinnedGroup = computed<ProjectTreeGroup>(() => pinnedProjectGroup(filteredPinnedSessions.value));
const showPinnedGroup = computed(() => !isArchivedView.value
  && (filteredPinnedSessions.value.length > 0
    || (activeSessionDrag.value !== null && isSessionDragUnderway.value && !normalizedQuery.value)));

const filteredProjectGroups = computed<ProjectTreeGroup[]>(() => {
  if (!normalizedQuery.value) {
    // Archived sessions are the only reason to show a project there.
    return isArchivedView.value
      ? projectGroups.value.filter((project) => project.sessions.length > 0)
      : projectGroups.value;
  }

  if (!isArchivedView.value && search.results.value) {
    return buildProjectGroups(splitPinned(search.results.value).rest, projects.value, null)
      .filter((project) => project.sessions.length > 0);
  }

  return filterProjectGroups(projectGroups.value, normalizedQuery.value, matchesQuery);
});

// ── The session tree: the live machine's projects on top, the picked one's sessions below ──────────────────────
const tree = useSessionTreeStore();
useSessionTreeUpdates();
onMounted(() => void tree.loadProjects());

/** The tree shows unless the archived view or a search is: those list as they always have. */
const treeMode = computed(() => !isArchivedView.value && !normalizedQuery.value);

/** The projects in the list: Fleet's, with their counts, once read; until then the ones the panel has. */
const treeProjects = computed<readonly ProjectResponse[]>(() => [
  ...[...(tree.projectsLoaded ? tree.projects : projects.value)].sort((a, b) => a.position - b.position),
  ...(tree.ungrouped ? [tree.ungrouped] : []),
]);

/** The picked project: the one picked before while it's there, else the one with the latest activity. */
const pickedKey = computed<string | null>(() => {
  const picked = tree.selectedProject;
  if (picked === PINNED_GROUP_ID && filteredPinnedSessions.value.length > 0) return picked;
  if (picked && treeProjects.value.some((project) => project.id === picked)) return picked;
  const latest = [...treeProjects.value]
    .filter((project) => project.lastActivityAt)
    .sort((a, b) => (a.lastActivityAt! < b.lastActivityAt! ? 1 : -1))[0];
  return latest?.id ?? treeProjects.value[0]?.id ?? null;
});
const pickedIsProject = computed(() => pickedKey.value !== null && pickedKey.value !== PINNED_GROUP_ID);
const pickedProject = computed(() => treeProjects.value.find((project) => project.id === pickedKey.value) ?? null);
const pickedRoots = computed(() => (pickedIsProject.value ? tree.roots.get(pickedKey.value!) : undefined));

watch([treeMode, pickedKey], ([on, key]) => {
  if (on && key && key !== PINNED_GROUP_ID) void tree.loadRoots(key);
}, { immediate: true });

function handlePickProject(key: string): void {
  tree.selectProject(key);
}

/** The picked project's loaded sessions, less pinned ones (they're in Pinned) and ones waiting on Undo. */
const treeRows = computed(() => {
  if (!pickedIsProject.value) return [];
  const rows = tree.rowsForProject(pickedKey.value!)
    .filter((row) => !archiveQueue.pendingIds.has(row.session.id) && row.retentionStatus !== "archived");
  return splitPinned(rows).rest;
});

/** The picked project as a group, with the count of sessions the user started there (not just the loaded ones). */
const pickedGroup = computed<ProjectTreeGroup | null>(() => {
  if (pickedKey.value === PINNED_GROUP_ID) return pinnedGroup.value;
  const project = pickedProject.value;
  if (!project) return null;
  // Sessions without a project make the "ungrouped" group.
  const groupId = project.id === SCRATCH_PROJECT_KEY ? "ungrouped" : project.id;
  const group = buildProjectGroups(treeRows.value, treeProjects.value, draftGroupKey.value)
    .find((candidate) => candidate.id === groupId);
  return group ? { ...group, sessionCount: project.rootCount ?? group.sessionCount } : null;
});

const treeCounts = computed(() => new Map([...tree.rows.values()].map((row) => [
  row.session.id,
  { childCount: row.childCount, liveCount: row.liveCount, waitingCount: row.waitingCount },
])));
const loadingChildren = computed(() => new Set([...tree.children].filter(([, state]) => state.loading).map(([id]) => id)));
const childrenLoaded = computed(() => new Set([...tree.children].filter(([, state]) => state.complete).map(([id]) => id)));

function handleNeedChildren(sessionId: string): void {
  void tree.loadChildren(sessionId);
}

function handleLoadMore(): void {
  if (pickedIsProject.value) void tree.loadRoots(pickedKey.value!, { more: true });
}

function handleRetryRoots(): void {
  if (pickedIsProject.value) void tree.loadRoots(pickedKey.value!, { refresh: true });
}

/** A session dropped on a project in the list moves there; on its own project, a pinned one is unpinned; on Pinned, pinned. */
function handleDropOnProject(key: string): void {
  const sessionId = activeSessionDrag.value?.sessionId;
  if (!sessionId || key === SCRATCH_PROJECT_KEY) return;
  if (key === PINNED_GROUP_ID) {
    handlePinSession(sessionId, null);
    return;
  }
  const session = sessionsStore.sessionById(sessionId);
  if (session && (session.projectId ?? null) === key) {
    if (isPinned(session)) handleUnpinSession(sessionId);
    else activeSessionDrag.value = null;
    return;
  }
  void handleMoveSession(sessionId, key);
}

// The list and the tree share the panel's height: the list keeps what it was given last, the tree the rest.
const TOP_HEIGHT_KEY = "weave:session-tree:top";
const MIN_TOP = 72;
const MIN_TREE = 120;
const topHeight = shallowRef(readTopHeight());

function readTopHeight(): number {
  try {
    const saved = Number(globalThis.localStorage?.getItem(TOP_HEIGHT_KEY));
    return Number.isFinite(saved) && saved >= MIN_TOP ? saved : 180;
  } catch {
    return 180;
  }
}

function setTopHeight(next: number): void {
  const room = sessionsList.value?.clientHeight ?? 0;
  const max = room > 0 ? Math.max(MIN_TOP, room - MIN_TREE) : next;
  topHeight.value = Math.round(Math.min(max, Math.max(MIN_TOP, next)));
  try {
    globalThis.localStorage?.setItem(TOP_HEIGHT_KEY, String(topHeight.value));
  } catch {
    // Private mode: the height lasts for this page.
  }
}

function handleSplitPointerDown(event: PointerEvent): void {
  const handle = event.currentTarget as HTMLElement;
  const startY = event.clientY;
  const start = topHeight.value;
  handle.setPointerCapture(event.pointerId);
  const move = (next: PointerEvent) => setTopHeight(start + next.clientY - startY);
  const up = () => {
    handle.removeEventListener("pointermove", move);
    handle.removeEventListener("pointerup", up);
    handle.removeEventListener("pointercancel", up);
  };
  handle.addEventListener("pointermove", move);
  handle.addEventListener("pointerup", up);
  handle.addEventListener("pointercancel", up);
}

function handleSplitKeydown(event: KeyboardEvent): void {
  if (event.key !== "ArrowUp" && event.key !== "ArrowDown") return;
  event.preventDefault();
  setTopHeight(topHeight.value + (event.key === "ArrowDown" ? 24 : -24));
}

// A search asks Fleet, so it finds sessions in every project, not just the loaded ones.
const search = useSessionSearch(normalizedQuery);

function showArchived(show: boolean): void {
  selection.clear();
  sessionsStore.setRetentionStatus(show ? "archived" : "active");
}

// Shift-click ranges follow the rows as the list shows them.
watch(
  () => treeMode.value
    ? (liveMachineExpanded.value ? (pickedGroup.value?.sessions ?? []).map((session) => session.session.id) : [])
    : [...(showPinnedGroup.value ? [pinnedGroup.value] : []), ...filteredProjectGroups.value]
      .filter((group) => liveMachineExpanded.value && isProjectExpanded(group.id))
      .flatMap((group) => group.sessions.map((session) => session.session.id)),
  (order) => selection.setVisibleOrder(order),
  { immediate: true },
);

/** The machine the picked rows are on (they're all on one): another machine's, or the live one's when left out. */
function selectedMachine() {
  return selection.machineKey === null ? undefined : machines.targetOfKey(selection.machineKey);
}

function archiveSelected(): void {
  archiveQueue.archive([...selection.selectedIds], selectedMachine());
  selection.clear();
}

async function restoreSelected(): Promise<void> {
  const ids = [...selection.selectedIds];
  const machine = selectedMachine();
  selection.clear();
  for (const sessionId of ids) {
    try {
      await archiveQueue.restore(sessionId, machine);
    } catch {
      // The archive queue shows the error; the rest still get restored.
    }
  }
}

/** The id of the group the draft row shows in (groups are keyed by project id, or "ungrouped"). */
const draftGroupId = computed<string | null>(() => draftGroupIdFor(draftGroupKey.value, projects.value));

// A draft shows in its group, so that group opens when a draft lands in it.
watch(draftGroupId, (groupId) => {
  if (groupId && groupId !== "ungrouped") tree.selectProject(groupId);
  if (groupId) {
    sidebarStore.setGroupCollapsed(machineGroupKey(machines.liveKey), false);
    sidebarStore.setGroupCollapsed(projectGroupKey(machines.liveKey, groupId), false);
  }
});

// Likewise the group of the other machine a draft starts on.
watch(draftMachineKey, (machineKey) => {
  if (machineKey && machineKey !== machines.liveKey && newSessionDraftRow.value) {
    sidebarStore.setGroupCollapsed(machineGroupKey(machineKey), false);
  }
});

function handleAddMachine(): void {
  openAddMachine();
  sidebarStore.setActiveRail("settings");
  void router.navigate({ to: "/settings" });
}

function handleOpenDraft(): void {
  sidebarStore.setActiveRail("sessions");
  void router.navigate({
    to: "/sessions/new",
    search: {
      projectId: newSessionDraftRow.value?.projectId ?? undefined,
      source: undefined,
    },
  });
}

function handleToggleProject(projectId: string): void {
  sidebarStore.toggleGroupCollapsed(projectGroupKey(machines.liveKey, projectId));
}

function openNewSessionPage(projectId: string | null): void {
  sidebarStore.setActiveRail("sessions");
  void router.navigate({
    to: "/sessions/new",
    search: {
      projectId: projectId ?? undefined,
      source: undefined,
    },
  });
}

function handleNewSession(): void {
  openNewSessionPage(null);
}

/** A new session on a machine from its heading: the new-session page, with that machine picked. */
function handleNewSessionOn(machineKey: string): void {
  workspaceUiStore.setNewSessionMachine(machineKey);
  openNewSessionPage(null);
}

function handleProjectSessionCreate(projectId: string): void {
  openNewSessionPage(projectId);
}

/** The + on another machine's project: the new-session page on that machine, in that project. */
function handleProjectSessionCreateOn(machineKey: string, projectId: string): void {
  workspaceUiStore.setNewSessionMachine(machineKey);
  openNewSessionPage(projectId);
}

function handleNewProject(): void {
  sidebarStore.setActiveRail("sessions");
  newProjectMachine.value = null;
  isNewProjectDialogOpen.value = true;
}

/** New project on … from a machine's heading: the dialog, with that machine picked. */
function handleNewProjectOn(machineKey: string): void {
  sidebarStore.setActiveRail("sessions");
  newProjectMachine.value = machineKey;
  isNewProjectDialogOpen.value = true;
}

async function handleRetry(): Promise<void> {
  await Promise.all([refetchSessions(), refetchProjects(), tree.refreshLoaded()]);
}

/** The new project shows under its machine at once: that machine's list is read again and its heading unfolds. */
async function handleProjectCreated(_project: ProjectResponse, machineKey: string): Promise<void> {
  sidebarStore.setGroupCollapsed(machineGroupKey(machineKey), false);
  if (machineKey !== machines.liveKey) {
    await machines.refreshMachine(machineKey);
    return;
  }
  await Promise.all([refetchProjects(), tree.loadProjects()]);
  tree.selectProject(_project.id);
  await refetchSessions();
}

async function handleProjectChanged(): Promise<void> {
  await Promise.all([refetchProjects(), tree.loadProjects()]);
  await refetchSessions();
}

function handleSessionSelect(session: SessionListItem): void {
  activeSessionId.value = session.session.id;
  sidebarStore.setActiveRail("sessions");

  void router.navigate({
    to: "/sessions/$id",
    params: { id: session.session.id },
    search: {
      instanceId: session.instanceId,
      parentSessionId: undefined,
    },
  });
}

const dragAnnouncement = shallowRef("");
const isDragMovePending = shallowRef(false);
const isCompleteDropZoneHovered = shallowRef(false);

function handleSessionDragStart(sessionId: string, projectId: string | null): void {
  if (!sessionsStore.sessionById(sessionId)) {
    activeSessionDrag.value = null;
    return;
  }

  activeSessionDrag.value = { sessionId, projectId };
  isSessionDragUnderway.value = false;
  clearTimeout(dragUnderwayTimer);
  dragUnderwayTimer = setTimeout(() => {
    isSessionDragUnderway.value = true;
  });
}

/** A fork or a started session dragged out of its parent: it stands on its own (Undo in the toast). */
function handleMoveOutOfParent(sessionId: string): void {
  activeSessionDrag.value = null;
  if (normalizedQuery.value) return;
  void lineageMoves.moveOut(sessionId);
}

function handleSessionDragEnd(): void {
  activeSessionDrag.value = null;
  isSessionDragUnderway.value = false;
  clearTimeout(dragUnderwayTimer);
}

/** Whether the session being dragged is pinned: dropping it on its own project unpins it. */
const activeDragPinned = computed(() => {
  const id = activeSessionDrag.value?.sessionId;
  const item = id ? sessionsStore.sessionById(id) : null;
  return item ? isPinned(item) : false;
});

/** A session dropped in the Pinned group: pinned where it was dropped. */
function handlePinSession(sessionId: string, beforeSessionId: string | null): void {
  activeSessionDrag.value = null;
  void pins.pin(sessionId, beforeSessionId);
}

/** A pinned session dropped back on its own project. */
function handleUnpinSession(sessionId: string): void {
  activeSessionDrag.value = null;
  void pins.unpin(sessionId);
}

async function handleMoveSession(sessionId: string, targetProjectId: string | null): Promise<void> {
  // Suppress moves while a search filter is active to avoid confusion with filtered views
  if (normalizedQuery.value) {
    return;
  }

  if (activeSessionDrag.value?.sessionId !== sessionId) {
    return;
  }

  const session = sessionsStore.sessionById(sessionId);
  if (!session) {
    activeSessionDrag.value = null;
    return;
  }

  const isKnownTarget = targetProjectId === null || projectsById.value.has(targetProjectId);
  if (!isKnownTarget) {
    activeSessionDrag.value = null;
    return;
  }

  // Prevent concurrent drag moves
  if (isDragMovePending.value) {
    return;
  }

  // Optimistically update the store so the UI moves the session immediately
  const previousProjectId = session.projectId ?? null;
  const previousProjectName = session.projectName ?? null;
  const targetProjectName = targetProjectId === null
    ? null
    : (projectsById.value.get(targetProjectId)?.name ?? previousProjectName);
  sessionsStore.patchSessionProject(sessionId, targetProjectId, targetProjectName);

  isDragMovePending.value = true;

  try {
    await moveSession(sessionId, targetProjectId);
    await Promise.all([refetchSessions(), tree.refreshRows([sessionId]), tree.loadProjects()]);

    // Build announcement text for screen readers
    const targetProject = targetProjectId
      ? (projectsById.value.get(targetProjectId)?.name ?? "a project")
      : "Ungrouped";
    const sessionTitle = sessionsStore.sessionById(sessionId)?.session.title ?? "Session";
    dragAnnouncement.value = `Moved ${sessionTitle} to ${targetProject}`;
  } catch {
    // Rollback optimistic update on failure
    sessionsStore.patchSessionProject(sessionId, previousProjectId, previousProjectName);
    dragAnnouncement.value = "Move failed. Session returned to original project.";
  } finally {
    isDragMovePending.value = false;
    activeSessionDrag.value = null;
  }
}

function handleCompleteDropZoneDragOver(event: DragEvent): void {
  if (!activeSessionDrag.value) {
    return;
  }

  event.preventDefault();
  if (event.dataTransfer) {
    event.dataTransfer.dropEffect = "move";
  }
}

function handleCompleteDropZoneDragEnter(): void {
  if (activeSessionDrag.value) {
    isCompleteDropZoneHovered.value = true;
  }
}

function handleCompleteDropZoneDragLeave(): void {
  if (activeSessionDrag.value) {
    isCompleteDropZoneHovered.value = false;
  }
}

function handleCompleteDropZoneDrop(event: DragEvent): void {
  isCompleteDropZoneHovered.value = false;

  if (!activeSessionDrag.value) {
    return;
  }

  event.preventDefault();

  const sessionId = activeSessionDrag.value.sessionId;
  const session = sessionsStore.sessionById(sessionId);

  if (!session) {
    activeSessionDrag.value = null;
    return;
  }

  archiveQueue.archive([sessionId]);
  dragAnnouncement.value = `Archived ${session.session.title ?? "session"}`;

  // Clear drag state
  activeSessionDrag.value = null;
}

</script>

<template>
  <NewProjectDialog
    v-model:open="isNewProjectDialogOpen"
    :machine-key="newProjectMachine"
    @created="handleProjectCreated"
  />

  <section
    class="sessions-panel"
    aria-label="Sessions context panel"
  >
    <div
      v-if="isArchivedView"
      class="panel-archived-header"
    >
      <button
        type="button"
        class="panel-archived-header__back"
        data-testid="sessions-archived-back"
        @click="showArchived(false)"
      >
        <ArrowLeft aria-hidden="true" />
        <span>Archived sessions</span>
      </button>
    </div>
    <div
      v-else
      class="panel-header-row"
    >
      <div class="panel-actions">
        <Button
          variant="ghost"
          size="sm"
          class="panel-action-button"
          @click="handleNewSession"
        >
          <Plus
            class="panel-action-button__icon"
            aria-hidden="true"
          />
          <span>New session</span>
        </Button>

        <Button
          v-if="!treeMode"
          variant="ghost"
          size="sm"
          class="panel-action-button panel-action-button--icon"
          aria-label="New project"
          title="New project"
          @click="handleNewProject"
        >
          <FolderPlus
            class="panel-action-button__icon"
            aria-hidden="true"
          />
        </Button>
      </div>
    </div>

    <div class="panel-search">
      <Search
        class="panel-search__icon"
        aria-hidden="true"
      />
      <input
        v-model="searchQuery"
        type="search"
        placeholder="Filter sessions"
        aria-label="Filter sessions"
      >
    </div>

    <div
      ref="sessionsList"
      class="sessions-list"
      :class="{ 'sessions-list--split': treeMode && liveMachineExpanded }"
    >
      <div
        class="sessions-top"
        :class="{ 'sessions-top--split': treeMode && liveMachineExpanded }"
        :style="treeMode && liveMachineExpanded ? { height: `${topHeight}px` } : undefined"
      >
      <template
        v-for="machine in listedMachines"
        :key="machine.key"
      >
        <template v-if="machine.key === liveMachineEntry.key">
          <MachineHeader
            v-if="showMachines"
            :name="machine.name"
            live
            :unreachable="!machines.liveReachable"
            :note="machines.liveReachable ? null : 'unreachable'"
            :expanded="liveMachineExpanded"
            menu
            @toggle="handleToggleLiveMachine"
            @new-session="handleNewSessionOn(machine.key)"
            @new-project="handleNewProjectOn(machine.key)"
          />

          <template v-if="liveMachineExpanded">
            <div
              v-if="errorMessage && hasSessions"
              class="sessions-feedback-banner"
              aria-live="polite"
            >
              <p class="sessions-feedback-banner__copy">
                Showing cached sessions. Refresh failed: {{ errorMessage }}
              </p>
              <button
                type="button"
                class="sessions-feedback-banner__button"
                @click="handleRetry"
              >
                Try again
              </button>
            </div>

            <div
              v-if="isLoading && !hasSessions"
              class="sessions-feedback-state"
              aria-live="polite"
            >
              <Spinner class="sessions-feedback-state__icon" />
              <p class="sessions-feedback-state__title">
                Loading sessions
              </p>
              <p class="sessions-feedback-state__copy">
                Fetching the latest sessions and projects.
              </p>
            </div>

            <div
              v-else-if="errorMessage && !hasSessions"
              class="sessions-feedback-state sessions-feedback-state--error"
              aria-live="polite"
            >
              <p class="sessions-feedback-state__title">
                Unable to load sessions
              </p>
              <p class="sessions-feedback-state__copy">
                {{ errorMessage }}
              </p>
              <button
                type="button"
                class="sessions-feedback-state__button"
                @click="handleRetry"
              >
                Try again
              </button>
            </div>

            <template v-else-if="treeMode">
              <ErrorNote
                v-if="tree.projectsError && !tree.projectsLoaded"
                message="Couldn't read the projects"
                :reason="tree.projectsError"
                compact
                @retry="tree.loadProjects()"
              />
              <div class="sessions-label">
                <span class="sessions-label__text">Projects</span>
                <Button
                  variant="toolbar-icon"
                  size="toolbar"
                  class="sessions-label__action"
                  aria-label="New project"
                  title="New project"
                  data-testid="projects-new"
                  @click="handleNewProject"
                >
                  <Plus aria-hidden="true" />
                </Button>
              </div>
              <ProjectList
                :projects="treeProjects"
                :selected="pickedKey"
                :pinned-count="filteredPinnedSessions.length"
                :dragging="activeSessionDrag !== null && isSessionDragUnderway"
                @select="handlePickProject"
                @drop-session="handleDropOnProject"
                @new-session="handleProjectSessionCreate"
                @changed="handleProjectChanged"
              />
            </template>

            <template v-else>
              <ProjectGroup
                v-if="showPinnedGroup"
                key="pinned"
                :project="pinnedGroup"
                pinned
                :expanded="isProjectExpanded(PINNED_GROUP_ID)"
                :active-session-id="liveActiveSessionId"
                :active-drag-session-id="activeSessionDrag?.sessionId ?? null"
                :active-drag-project-id="activeSessionDrag?.projectId ?? null"
                :row-keys="sessionRowKeys"
                :running-counts="runningCounts"
                :running-subagents="runningSubagents"
                data-testid="pinned-group"
                @session-changed="handleRetry"
                @toggle="handleToggleProject"
                @select-session="handleSessionSelect"
                @drag-session-start="handleSessionDragStart"
                @drag-session-end="handleSessionDragEnd"
                @pin-session="handlePinSession"
              />
              <ProjectGroup
                v-for="project in filteredProjectGroups"
                :key="project.id"
                :project="project"
                :expanded="isProjectExpanded(project.id)"
                :active-session-id="liveActiveSessionId"
                :active-drag-session-id="activeSessionDrag?.sessionId ?? null"
                :active-drag-project-id="activeSessionDrag?.projectId ?? null"
                :draft="project.id === draftGroupId ? newSessionDraftRow : null"
                :draft-active="isNewSessionOpen"
                :row-keys="sessionRowKeys"
                :running-counts="runningCounts"
                :running-subagents="runningSubagents"
                :active-drag-pinned="activeDragPinned"
                @new-session="handleProjectSessionCreate"
                @open-draft="handleOpenDraft"
                @project-changed="handleProjectChanged"
                @session-changed="handleRetry"
                @toggle="handleToggleProject"
                @select-session="handleSessionSelect"
                @drag-session-start="handleSessionDragStart"
                @drag-session-end="handleSessionDragEnd"
                @move-session="handleMoveSession"
                @move-out-of-parent="handleMoveOutOfParent"
                @unpin-session="handleUnpinSession"
              />
            </template>

            <EmptyState
              v-if="!treeMode && !isLoading && !errorMessage && filteredProjectGroups.length === 0 && !showPinnedGroup"
              :title="normalizedQuery ? 'No sessions found' : isArchivedView ? 'No archived sessions' : 'No sessions yet'"
              :description="normalizedQuery ? 'Try a different search term or clear the filter.' : isArchivedView ? 'Sessions you archive show up here.' : 'Start one with New session above.'"
              compact
            />
          </template>
        </template>
        <MachineSessionsGroup
          v-else
          :machine="machine"
          :state="machineSessions[machine.key]"
          :query="normalizedQuery"
          :draft="machine.key === draftMachineKey ? newSessionDraftRow : null"
          :draft-active="isNewSessionOpen"
          :active-session-id="openSessionMachineKey === machine.key ? openSessionId : null"
          @open="handleMachineSessionOpen(machine, $event)"
          @open-draft="handleOpenDraft"
          @new-session="handleNewSessionOn(machine.key)"
          @new-project="handleNewProjectOn(machine.key)"
          @new-session-in="handleProjectSessionCreateOn(machine.key, $event)"
          @work-here="handleWorkHere(machine)"
        />
      </template>

      <button
        v-if="showMachines"
        type="button"
        class="sessions-add-machine"
        data-testid="sessions-add-machine"
        @click="handleAddMachine"
      >
        <Plus
          class="sessions-add-machine__icon"
          aria-hidden="true"
        />
        Add a machine
      </button>
      </div>

      <template v-if="treeMode && liveMachineExpanded && pickedGroup">
        <div
          class="sessions-split"
          role="separator"
          tabindex="0"
          aria-orientation="horizontal"
          aria-label="Resize the project list"
          :aria-valuenow="topHeight"
          title="Drag to resize"
          data-testid="sessions-split"
          @pointerdown="handleSplitPointerDown"
          @keydown="handleSplitKeydown"
        />
        <div
          class="sessions-tree"
          data-testid="sessions-tree"
        >
          <ProjectGroup
            :key="pickedGroup.id"
            :project="pickedGroup"
            :pinned="pickedKey === PINNED_GROUP_ID"
            fixed
            expanded
            :active-session-id="liveActiveSessionId"
            :active-drag-session-id="activeSessionDrag?.sessionId ?? null"
            :active-drag-project-id="activeSessionDrag?.projectId ?? null"
            :draft="pickedGroup.id === draftGroupId ? newSessionDraftRow : null"
            :draft-active="isNewSessionOpen"
            :row-keys="sessionRowKeys"
            :running-counts="runningCounts"
            :running-subagents="runningSubagents"
            :active-drag-pinned="activeDragPinned"
            :tree-counts="pickedIsProject ? treeCounts : undefined"
            :loading-children="loadingChildren"
            :children-loaded="childrenLoaded"
            :has-more="pickedIsProject && Boolean(pickedRoots?.nextBefore)"
            :loading-more="pickedRoots?.loading && pickedRoots?.loaded"
            :data-testid="pickedKey === PINNED_GROUP_ID ? 'pinned-group' : 'tree-project'"
            @new-session="handleProjectSessionCreate"
            @open-draft="handleOpenDraft"
            @project-changed="handleProjectChanged"
            @session-changed="handleRetry"
            @select-session="handleSessionSelect"
            @drag-session-start="handleSessionDragStart"
            @drag-session-end="handleSessionDragEnd"
            @move-session="handleMoveSession"
            @move-out-of-parent="handleMoveOutOfParent"
            @pin-session="handlePinSession"
            @unpin-session="handleUnpinSession"
            @need-children="handleNeedChildren"
            @load-more="handleLoadMore"
          />
          <div
            v-if="pickedIsProject && pickedRoots?.loading && !pickedRoots.loaded"
            class="sessions-tree__state"
          >
            <Spinner
              size="sm"
              label="Loading sessions"
            />
          </div>
          <ErrorNote
            v-else-if="pickedIsProject && pickedRoots?.error"
            message="Couldn't load this project's sessions"
            :reason="pickedRoots.error"
            compact
            @retry="handleRetryRoots"
          />
          <EmptyState
            v-else-if="pickedIsProject && pickedRoots?.loaded && pickedGroup.sessions.length === 0 && pickedGroup.id !== draftGroupId"
            title="No sessions yet"
            description="Start one with + above."
            compact
          />
        </div>
      </template>

      <!-- Complete drop zone -->
      <Transition name="complete-drop-zone">
        <div
          v-if="activeSessionDrag"
          class="complete-drop-zone"
          :class="{ 'complete-drop-zone--hovered': isCompleteDropZoneHovered }"
          role="button"
          aria-label="Drop session here to archive it"
          :aria-dropeffect="isCompleteDropZoneHovered ? 'move' : 'none'"
          @dragover="handleCompleteDropZoneDragOver"
          @dragenter="handleCompleteDropZoneDragEnter"
          @dragleave="handleCompleteDropZoneDragLeave"
          @drop="handleCompleteDropZoneDrop"
        >
          <Archive
            class="complete-drop-zone__icon"
            aria-hidden="true"
          />
          <span class="complete-drop-zone__label">Archive</span>
        </div>
      </Transition>
    </div>

    <div
      v-if="selection.isSelecting"
      class="selection-bar"
      role="toolbar"
      aria-label="Selected sessions"
      data-testid="session-selection-bar"
    >
      <span class="selection-bar__count">{{ selection.count }} selected</span>
      <Button
        v-if="isArchivedView"
        size="sm"
        class="selection-bar__action"
        data-testid="session-selection-restore"
        @click="restoreSelected"
      >
        <ArchiveRestore aria-hidden="true" />
        Restore
      </Button>
      <Button
        v-else
        size="sm"
        class="selection-bar__action"
        data-testid="session-selection-archive"
        @click="archiveSelected"
      >
        <Archive aria-hidden="true" />
        Archive
      </Button>
      <button
        type="button"
        class="selection-bar__clear"
        aria-label="Clear selection"
        title="Clear selection (Esc)"
        @click="selection.clear()"
      >
        <X aria-hidden="true" />
      </button>
    </div>

    <div
      v-else
      class="panel-footer"
    >
      <button
        v-if="!isArchivedView"
        type="button"
        class="panel-footer__link"
        data-testid="sessions-show-archived"
        @click="showArchived(true)"
      >
        <Archive aria-hidden="true" />
        Archived
      </button>
      <SessionListFootChips />
    </div>

    <!-- Screen reader live region for drag-and-drop announcements -->
    <div
      aria-live="polite"
      aria-atomic="true"
      class="sessions-sr-only"
    >
      {{ dragAnnouncement }}
    </div>
  </section>
</template>

<style scoped>
.sessions-panel {
  display: flex;
  flex: 1;
  flex-direction: column;
  min-height: 0;
  background: transparent;
}

.panel-header-row {
  padding-top: 8px;
}

.panel-archived-header {
  padding: 8px 8px 4px;
}

.panel-archived-header__back {
  display: inline-flex;
  align-items: center;
  gap: 8px;
  height: 30px;
  padding: 0 8px;
  border: 0;
  border-radius: var(--radius-btn);
  background: transparent;
  color: var(--text);
  font-size: 0.92857rem;
  font-weight: 600;
  cursor: pointer;
  transition: background var(--transition);
}

.panel-archived-header__back:hover {
  background: color-mix(in srgb, var(--text) 5%, transparent);
}

.panel-archived-header__back svg {
  width: 14px;
  height: 14px;
  color: var(--muted);
}

.panel-footer {
  flex-shrink: 0;
  padding: 6px 8px 8px;
  border-top: 1px solid var(--border);
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 4px 8px;
}

.panel-footer__link {
  display: inline-flex;
  align-items: center;
  gap: 7px;
  height: 28px;
  padding: 0 8px;
  border: 0;
  border-radius: var(--radius-btn);
  background: transparent;
  color: var(--muted);
  font-size: 0.85714rem;
  cursor: pointer;
  transition: background var(--transition), color var(--transition);
}

.panel-footer__link:hover {
  background: color-mix(in srgb, var(--text) 5%, transparent);
  color: var(--text);
}

.panel-footer__link svg {
  width: 13px;
  height: 13px;
}

.selection-bar {
  display: flex;
  flex-shrink: 0;
  align-items: center;
  gap: 6px;
  margin: 6px 8px 8px;
  padding: 5px 5px 5px 12px;
  border: 1px solid var(--border);
  border-radius: var(--radius-card);
  background: var(--card-bg);
  box-shadow: 0 12px 32px -12px rgba(0, 0, 0, 0.35);
  font-size: 0.85714rem;
}

.selection-bar__count {
  flex: 1;
  font-weight: 600;
  font-variant-numeric: tabular-nums;
}

.selection-bar__action {
  gap: 6px;
  height: 28px;
  border-radius: 999px;
}

.selection-bar__action svg {
  width: 13px;
  height: 13px;
}

.selection-bar__clear {
  display: grid;
  place-items: center;
  width: 28px;
  height: 28px;
  padding: 0;
  border: 0;
  border-radius: 7px;
  background: transparent;
  color: var(--muted);
  cursor: pointer;
}

.selection-bar__clear:hover {
  background: color-mix(in srgb, var(--text) 6%, transparent);
  color: var(--text);
}

.selection-bar__clear svg {
  width: 14px;
  height: 14px;
}

.panel-header {
  margin: 0;
  padding: 8px 12px 6px;
  font-size: 0.71429rem;
  font-weight: 600;
  text-transform: uppercase;
  letter-spacing: 0.05em;
  color: var(--muted);
}

.panel-actions {
  display: flex;
  gap: 6px;
  padding: 0 8px 8px;
}

.panel-action-button {
  flex: 1 1 auto;
  min-height: 32px;
  padding: 0 12px;
  justify-content: center;
  border: 1px solid var(--border);
  border-radius: var(--radius-btn);
  background: var(--card-bg);
  color: var(--text);
  font-size: 0.92857rem;
  font-weight: 500;
  transition: background var(--transition), border-color var(--transition), color var(--transition);
}

.panel-action-button:hover {
  background: var(--card-bg);
  border-color: color-mix(in srgb, var(--text) 18%, transparent);
  color: var(--text);
}

.panel-action-button--icon {
  flex: 0 0 32px;
  width: 32px;
  padding: 0;
  border-color: transparent;
  background: transparent;
  color: var(--muted);
}

.panel-action-button--icon:hover {
  border-color: transparent;
  background: color-mix(in srgb, var(--text) 5%, transparent);
  color: var(--text);
}

.panel-action-button__icon {
  width: 15px;
  height: 15px;
}

.panel-search {
  margin: 0 8px 10px;
  position: relative;
}

.panel-search__icon {
  position: absolute;
  top: 50%;
  left: 10px;
  width: 13px;
  height: 13px;
  color: var(--muted);
  transform: translateY(-50%);
  pointer-events: none;
}

.panel-search input {
  width: 100%;
  height: 32px;
  background: color-mix(in srgb, var(--text) 5%, transparent);
  border: 1px solid transparent;
  border-radius: var(--radius-btn);
  padding: 0 10px 0 30px;
  font-size: 0.92857rem;
  color: var(--text);
  outline: none;
  transition: background var(--transition), border-color var(--transition);
}

.panel-search input::placeholder {
  color: var(--muted);
}

.panel-search input:focus {
  background: var(--panel-bg);
  border-color: color-mix(in srgb, var(--accent) 55%, transparent);
}

.sessions-add-machine {
  display: flex;
  align-items: center;
  gap: 6px;
  width: 100%;
  padding: 6px 12px;
  border: 0;
  background: none;
  color: color-mix(in srgb, var(--muted) 80%, transparent);
  font: inherit;
  font-size: 0.85714rem;
  text-align: left;
  cursor: pointer;
}

.sessions-add-machine:hover,
.sessions-add-machine:focus-visible {
  color: var(--text);
}

.sessions-add-machine__icon {
  width: 13px;
  height: 13px;
}

.sessions-list {
  flex: 1;
  overflow-y: auto;
  padding: 0 8px 12px;
  gap: 4px;
  scrollbar-width: thin;
  scrollbar-color: var(--muted) transparent;
}

/* The tree: the project list on top at the height it was given, a handle, then the picked project's sessions. */
.sessions-list--split {
  display: flex;
  flex-direction: column;
  overflow: hidden;
  padding-bottom: 0;
}

.sessions-top {
  display: contents;
}

.sessions-top--split {
  display: block;
  flex-shrink: 0;
  overflow-y: auto;
  min-height: 0;
  scrollbar-width: thin;
}

/* The divider is the 1px line; it resizes like the other gutters and shows its grip only on hover or focus. */
.sessions-split {
  position: relative;
  flex-shrink: 0;
  height: 9px;
  margin: 2px -8px 0;
  display: grid;
  place-items: center;
  cursor: row-resize;
  border-top: 1px solid var(--border);
  touch-action: none;
}

.sessions-split::after {
  content: "";
  width: 28px;
  height: 3px;
  border-radius: 50%;
  background: var(--muted);
  opacity: 0;
  transition: opacity var(--transition);
}

.sessions-split:hover::after,
.sessions-split:focus-visible::after {
  opacity: 1;
}

.sessions-split:focus-visible {
  outline: 2px solid var(--focus-ring);
  outline-offset: -2px;
}

/* A quiet section label above the project list, with its + on the right. */
.sessions-label {
  display: flex;
  align-items: center;
  justify-content: space-between;
  height: 28px;
  padding: 0 4px 0 8px;
  color: var(--muted);
  font-size: 0.85714rem;
}

.sessions-tree {
  flex: 1;
  min-height: 0;
  overflow-y: auto;
  padding: 6px 0 12px;
  scrollbar-width: thin;
}

.sessions-tree__state {
  display: flex;
  justify-content: center;
  padding: 16px;
}

.sessions-feedback-state {
  display: flex;
  flex-direction: column;
  align-items: flex-start;
  gap: 8px;
  padding: 16px;
}

.sessions-feedback-banner {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding: 8px 12px;
  margin-bottom: 8px;
  border: 1px solid rgba(239, 68, 68, 0.2);
  background: rgba(239, 68, 68, 0.08);
}

.sessions-feedback-banner__copy {
  margin: 0;
  font-size: 0.78571rem;
  color: var(--text);
}

.sessions-feedback-banner__button {
  min-height: 28px;
  padding: 0 10px;
  border: 1px solid transparent;
  border-radius: 0;
  background: transparent;
  color: var(--muted);
  font-size: 0.78571rem;
  font-weight: 500;
  transition: background var(--transition), color var(--transition), border-color var(--transition);
}

.sessions-feedback-banner__button:hover {
  background: var(--bg);
  border-color: var(--border);
  color: var(--text);
}

.sessions-feedback-banner__button:focus-visible {
  outline: 2px solid var(--accent);
  outline-offset: 2px;
}

.sessions-feedback-state__icon {
  width: 16px;
  height: 16px;
  color: var(--muted);
}

.sessions-feedback-state__title {
  margin: 0;
  font-size: 0.85714rem;
  font-weight: 600;
  color: var(--text);
}

.sessions-feedback-state__copy {
  margin: 0;
  font-size: 0.78571rem;
  color: var(--muted);
}

.sessions-feedback-state__button {
  min-height: 30px;
  padding: 0 10px;
  border: 1px solid transparent;
  border-radius: 0;
  background: transparent;
  color: var(--muted);
  font-size: 0.78571rem;
  font-weight: 500;
  transition: background var(--transition), color var(--transition), border-color var(--transition);
}

.sessions-feedback-state__button:hover {
  background: var(--bg);
  border-color: var(--border);
  color: var(--text);
}

.sessions-feedback-state__button:focus-visible {
  outline: 2px solid var(--accent);
  outline-offset: 2px;
}

.sessions-sr-only {
  position: absolute;
  width: 1px;
  height: 1px;
  padding: 0;
  margin: -1px;
  overflow: hidden;
  clip: rect(0, 0, 0, 0);
  white-space: nowrap;
  border: 0;
}

.complete-drop-zone {
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 8px;
  margin-top: 8px;
  padding: 16px;
  border: 2px dashed var(--muted);
  background: transparent;
  color: var(--muted);
  font-size: 0.85714rem;
  font-weight: 500;
  transition: all 0.2s ease;
  cursor: pointer;
}

.complete-drop-zone__icon {
  width: 16px;
  height: 16px;
  flex-shrink: 0;
}

.complete-drop-zone__label {
  user-select: none;
}

.complete-drop-zone--hovered {
  border-color: var(--accent);
  background: rgba(var(--accent-rgb, 139, 92, 246), 0.08);
  color: var(--accent-text);
}

.complete-drop-zone-enter-active,
.complete-drop-zone-leave-active {
  transition: opacity 0.2s ease, transform 0.2s ease;
}

.complete-drop-zone-enter-from {
  opacity: 0;
  transform: translateY(8px);
}

.complete-drop-zone-leave-to {
  opacity: 0;
  transform: translateY(8px);
}
</style>
