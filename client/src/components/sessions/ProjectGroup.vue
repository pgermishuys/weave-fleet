<script setup lang="ts">
import { computed, shallowRef, watch } from "vue";
import { ArrowDown, ArrowUp, ChevronDown, Ellipsis, Folder, MessageCircleQuestion, Pencil, Pin, Plus, Trash2 } from "lucide-vue-next";
import {
  ContextMenu,
  ContextMenuContent,
  ContextMenuItem,
  ContextMenuSeparator,
  ContextMenuShortcut,
  ContextMenuTrigger,
} from "@/components/ui/context-menu";
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from "@/components/ui/dropdown-menu";
import { formatCount } from "@/lib/format";
import StatusGlyph from "./StatusGlyph.vue";
import {
  useDeleteProject,
  useReorderProject,
  useUpdateProject,
  type DeleteProjectMode,
} from "@/composables/use-session-actions";
import type { SessionListItem } from "@/api/client";
import type { NewSessionDraftRow } from "@/stores/workspace-ui";
import ConfirmDeleteProjectDialog from "./ConfirmDeleteProjectDialog.vue";
import DraftSessionRow from "./DraftSessionRow.vue";
import InlineEdit from "./InlineEdit.vue";
import SessionItem from "./SessionItem.vue";
import SubagentSessionRow from "./SubagentSessionRow.vue";
import { Button } from "@/components/ui/button";
import { Spinner } from "@/components/ui/spinner";
import WorkflowRunGroup from "@/components/workflows/WorkflowRunGroup.vue";
import { groupRunSessions } from "@/lib/workflows";
import { useWorkflowsStore } from "@/stores/workflows";
import { heightEnter, heightLeave } from "@/lib/height-transition";
import type { RunningWorkItem } from "@/lib/running-work";
import { layoutLineage, lineageDescendants, lineageKindLabel, movableOutOf, nestLineage, sessionAgentState } from "@/lib/session-lineage";

interface ProjectGroupModel {
  id: string;
  projectId: string | null;
  name: string;
  isUngrouped: boolean;
  canMoveUp: boolean;
  canMoveDown: boolean;
  moveUpTargets: Array<{ projectId: string; position: number }>;
  moveDownTargets: Array<{ projectId: string; position: number }>;
  sessionCount: number;
  sessions: SessionListItem[];
}

interface Props {
  project: ProjectGroupModel;
  expanded: boolean;
  activeSessionId: string | null;
  activeDragSessionId: string | null;
  activeDragProjectId: string | null;
  /** The New Session page's draft, when it will land in this group. */
  draft?: NewSessionDraftRow | null;
  draftActive?: boolean;
  /** Session id → row key, for sessions that took over the draft row. */
  rowKeys?: Readonly<Record<string, string>>;
  /** Session id → how much work its agent has running: the chip on its row. */
  runningCounts?: ReadonlyMap<string, number>;
  /** Session id → its running subagents that have a session of their own, nested under it. */
  runningSubagents?: ReadonlyMap<string, readonly RunningWorkItem[]>;
  /**
   * The Pinned group above the projects: a pin in its header, and dragging a session in pins it where it's dropped
   * (a line shows where). Its sessions come from any project.
   */
  pinned?: boolean;
  /** Whether the session being dragged is pinned: dropping it on its own project unpins it. */
  activeDragPinned?: boolean;
  /**
   * On a machine that isn't live: the machine's name. Its rows, its + and its menu act on that machine (the group asks
   * the machine its parent provides), and its sessions drag within that machine's tree only.
   */
  openOnMachine?: string;
  /** That machine isn't answering (see SessionItem). */
  machineNotAnswering?: boolean;
  /**
   * The session tree (the sidebar's picked project): what's under each loaded session, by id, whether or not its
   * children are loaded yet. A session with children shows its disclosure, and opening one whose children aren't loaded
   * asks for them (`needChildren`).
   */
  treeCounts?: ReadonlyMap<string, { childCount: number; liveCount: number; waitingCount: number }>;
  /** Sessions whose children are being fetched, and those whose children are all here. */
  loadingChildren?: ReadonlySet<string>;
  childrenLoaded?: ReadonlySet<string>;
  /**
   * The sidebar's one list: the heading is a 32px row, its sessions have no indent (their mark sits in the folder's
   * column), and while it's folded the heading says what waits on you or runs inside (`rollup`).
   */
  list?: boolean;
  rollup?: { waiting: number; running: number };
  /** More of the project's sessions to load ("Show older"), and whether they're loading. */
  hasMore?: boolean;
  loadingMore?: boolean;
}

interface Emits {
  toggle: [projectId: string];
  selectSession: [session: SessionListItem];
  newSession: [projectId: string];
  projectChanged: [];
  sessionChanged: [];
  moveSession: [sessionId: string, targetProjectId: string | null];
  /** A fork or a started session dragged out of its parent, onto its project: it stands on its own. */
  moveOutOfParent: [sessionId: string];
  dragSessionStart: [sessionId: string, projectId: string | null];
  dragSessionEnd: [];
  openDraft: [];
  /** A session dropped in the Pinned group: pinned just before `beforeSessionId`, or at the end when that's null. */
  pinSession: [sessionId: string, beforeSessionId: string | null];
  /** A pinned session dropped on its own project: it goes back there. */
  unpinSession: [sessionId: string];
  /** A session opened whose children aren't loaded. */
  needChildren: [sessionId: string];
  loadMore: [];
}

const props = defineProps<Props>();
const emit = defineEmits<Emits>();

const workflows = useWorkflowsStore();

/** Forks and sessions another session started nest under it; running subagents join them from the running work. */
const lineage = computed(() => nestLineage(props.project.sessions));

/** A workflow run's step sessions group under one row; everything else is a row of its own. */
// The workflows store knows the live machine's runs only; another machine's steps group under a plain header.
const entries = computed(() => groupRunSessions(lineage.value.roots, props.openOnMachine ? () => null : workflows.runForSession));

type ChildRow =
  | { kind: "subagent"; key: string; depth: number; work: RunningWorkItem }
  | { kind: "session"; key: string; depth: number; item: SessionListItem; label: string };

/**
 * A session's running subagents, each followed by the subagents it runs itself (Claude Code's nested subagents run in
 * the subagent's own session). They sit one level under the session that runs them, at `depth`.
 */
function subagentRowsOf(sessionId: string, depth: number, seen = new Set<string>([sessionId])): ChildRow[] {
  return (props.runningSubagents?.get(sessionId) ?? []).flatMap((work): ChildRow[] => {
    const child = work.childSessionId;
    const nested = child && !seen.has(child) ? subagentRowsOf(child, depth + 1, seen.add(child)) : [];
    return [{ kind: "subagent", key: `work:${work.id}`, depth, work }, ...nested];
  });
}

/**
 * What shows under a top-level session: everything that came from it, in tree order, each level one indent in. Its
 * running subagents first, then each session it forked or started followed by that one's own subagents and
 * children. The kind label says how each came; the session's own header names its exact parent.
 */
function childRowsOf(session: SessionListItem): ChildRow[] {
  return [
    ...subagentRowsOf(session.session.id, 1),
    ...lineageDescendants(session, lineage.value.childrenOf).flatMap(({ item, kind, depth }): ChildRow[] => [
      { kind: "session", key: rowKey(item), depth, item, label: lineageKindLabel(kind) },
      ...subagentRowsOf(item.session.id, depth + 1),
    ]),
  ];
}

/** Each top-level session's child rows with the lines to draw beside them, by the session's id. */
const familyRows = computed(() => new Map(entries.value.flatMap((entry) => {
  if (entry.kind === "run") return [];
  const rows = childRowsOf(entry.session);
  const lines = layoutLineage(rows.map((row) => row.depth));
  return [[entry.session.session.id, rows.map((row, i) => ({ ...row, line: lines[i]! }))] as const];
})));

/** Where a level's line hangs from the row's left edge, and how far in its row's content starts. */
const lineX = (level: number) => 13 + (level - 1) * 16;
const lineStyle = (level: number) => ({ "--lx": `${lineX(level)}px` });
const rowStyle = (depth: number) => ({ "--lineage-indent": `${lineX(depth) + 12}px` });

/** A folded heading's one slot: what waits on you, else what runs; nothing when neither. */
const summary = computed(() => {
  if (!props.list || props.expanded || !props.rollup) return null;
  const { waiting, running } = props.rollup;
  if (waiting > 0) return { kind: "waiting" as const, count: waiting, label: `${formatCount(waiting)} waiting on you` };
  if (running > 0) return { kind: "running" as const, count: running, label: `${formatCount(running)} running` };
  return null;
});

const treeCountsOf = (session: SessionListItem) => props.treeCounts?.get(session.session.id);

function hasChildren(session: SessionListItem): boolean {
  return childRowsOf(session).length > 0 || (treeCountsOf(session)?.childCount ?? 0) > 0;
}

/** Opened, with children Fleet has that aren't loaded here yet. */
function childrenPending(session: SessionListItem): boolean {
  const counts = treeCountsOf(session);
  if (!counts || counts.childCount === 0) return false;
  const id = session.session.id;
  return props.loadingChildren?.has(id) === true
    || (props.childrenLoaded?.has(id) !== true && lineage.value.childrenOf.get(id) === undefined);
}

/** Children the user opened or closed, by parent id; the rest follow {@link opensByItself}. */
const childrenOverride = shallowRef<Record<string, boolean>>({});

/** A parent shows its children while it or one of them is open, or while one of them works or waits on you. */
function opensByItself(session: SessionListItem): boolean {
  if (session.session.id === props.activeSessionId) return true;
  const counts = treeCountsOf(session);
  if (counts && counts.liveCount + counts.waitingCount > 0) return true;
  return childRowsOf(session).some((row) => row.kind === "subagent"
    || row.item.session.id === props.activeSessionId
    || ["running", "waiting"].includes(sessionAgentState(row.item)));
}

function childrenExpanded(session: SessionListItem): boolean {
  return childrenOverride.value[session.session.id] ?? opensByItself(session);
}

function toggleChildren(session: SessionListItem): void {
  childrenOverride.value = { ...childrenOverride.value, [session.session.id]: !childrenExpanded(session) };
}

// An opened session whose children aren't loaded asks for them, whether the user opened it or it opened by itself.
watch(
  () => entries.value.flatMap((entry) => {
    if (entry.kind === "run" || !childrenExpanded(entry.session)) return [];
    const id = entry.session.session.id;
    const unloaded = (treeCountsOf(entry.session)?.childCount ?? 0) > 0 && props.childrenLoaded?.has(id) !== true;
    return unloaded && props.loadingChildren?.has(id) !== true ? [id] : [];
  }),
  (ids) => {
    for (const id of ids) emit("needChildren", id);
  },
  { immediate: true },
);

watch(() => props.activeDragSessionId, (id) => {
  if (!id) {
    dragEnterCount.value = 0;
    pinDropBefore.value = undefined;
  }
});

const isContextMenuOpen = shallowRef(false);
const isInlineEditing = shallowRef(false);
const isDeleteDialogOpen = shallowRef(false);

const {
  updateProject,
  isUpdating,
} = useUpdateProject();
const {
  reorderProject,
  isReordering,
} = useReorderProject();
const {
  deleteProject,
  isDeleting,
} = useDeleteProject();

const canShowContextMenu = computed(() => !props.project.isUngrouped && props.project.projectId !== null);
const isAnyActionPending = computed(() => isUpdating.value || isReordering.value || isDeleting.value);

// Drag-and-drop drop target state
const dragEnterCount = shallowRef(0);

/** The nested fork or started session being dragged, when it's one of this project's: dropping it here moves it out. */
const draggedOutOfParent = computed(() => {
  const id = props.activeDragSessionId;
  if (!id || props.activeDragProjectId !== props.project.projectId) return null;
  const item = props.project.sessions.find((candidate) => candidate.session.id === id);
  return item && movableOutOf(item) && !lineage.value.roots.includes(item) ? item : null;
});

/** A pinned session dragged onto its own project: dropping it there unpins it. */
const draggedBackHome = computed(() => !props.pinned && Boolean(props.activeDragSessionId) && Boolean(props.activeDragPinned)
  && props.activeDragProjectId === props.project.projectId);

/**
 * Whether the Pinned group takes the dragged session: any session in the list, except one nested under a pinned
 * session (it goes wherever that one goes).
 */
const pinnedAcceptsDrag = computed(() => {
  const id = props.activeDragSessionId;
  if (!props.pinned || !id) return false;
  const member = props.project.sessions.find((item) => item.session.id === id);
  return !member || lineage.value.roots.includes(member);
});

/** Whether the dragged session would land somewhere new: another project's session, or one moving out of its parent. */
const acceptsDrag = computed(() => props.pinned
  ? pinnedAcceptsDrag.value
  : Boolean(props.activeDragSessionId)
    && (props.activeDragProjectId !== props.project.projectId || draggedOutOfParent.value !== null || draggedBackHome.value));

/**
 * In the Pinned group, where the dragged session would go: before this pinned session, or at the end (null). Undefined
 * while there's nowhere new to put it (not over the group, or over the place it already is).
 */
const pinDropBefore = shallowRef<string | null | undefined>(undefined);

function pinDropTarget(event: DragEvent): string | null | undefined {
  const section = event.currentTarget as HTMLElement | null;
  if (!section) return undefined;
  const rows = [...section.querySelectorAll<HTMLElement>(".project-row[data-family]")];
  const before = rows.find((row) => {
    const box = row.getBoundingClientRect();
    return event.clientY < box.top + box.height / 2;
  })?.dataset.family ?? null;
  // Dropping it right where it is changes nothing.
  const dragged = props.activeDragSessionId;
  const ids = rows.map((row) => row.dataset.family);
  const at = dragged ? ids.indexOf(dragged) : -1;
  if (at >= 0 && (before === dragged || before === (ids[at + 1] ?? null))) return undefined;
  return before;
}

/**
 * Whether the drag is over the family the dragged session is already in (its top-level session and everything under
 * it): dropping there does nothing, since that's where it is.
 */
function overOwnFamily(event: DragEvent): boolean {
  const dragged = draggedOutOfParent.value;
  if (!dragged) return false;
  const rootId = (event.target as Element | null)?.closest?.("[data-family]")?.getAttribute("data-family");
  const root = rootId ? props.project.sessions.find((item) => item.session.id === rootId) : null;
  return Boolean(root) && childRowsOf(root!).some((row) => row.kind === "session" && row.item.session.id === dragged.session.id);
}

const isOverOwnFamily = shallowRef(false);
const isDropTarget = computed(() => dragEnterCount.value > 0 && acceptsDrag.value && !isOverOwnFamily.value
  // In the Pinned group a line shows where it goes; the outline is only for an empty or folded group.
  && (!props.pinned || entries.value.length === 0 || !props.expanded));

function handleSessionDragStart(sessionId: string, projectId: string | null): void {
  emit("dragSessionStart", sessionId, projectId);
}

function handleSessionDragEnd(): void {
  emit("dragSessionEnd");
}

function handleDragOver(event: DragEvent): void {
  if (props.pinned) {
    pinDropBefore.value = pinnedAcceptsDrag.value ? pinDropTarget(event) : undefined;
    if (pinDropBefore.value !== undefined) {
      event.preventDefault();
      if (event.dataTransfer) event.dataTransfer.dropEffect = "move";
    }
    return;
  }
  isOverOwnFamily.value = overOwnFamily(event);
  // Must prevent default to allow drop
  if (acceptsDrag.value && !isOverOwnFamily.value) {
    event.preventDefault();
    if (event.dataTransfer) {
      event.dataTransfer.dropEffect = "move";
    }
  }
}

function handleDragEnter(event: DragEvent): void {
  if (props.activeDragSessionId) {
    dragEnterCount.value++;
    isOverOwnFamily.value = overOwnFamily(event);
    // Some drags never send dragover after the last move, so the line follows dragenter too.
    if (props.pinned) pinDropBefore.value = pinnedAcceptsDrag.value ? pinDropTarget(event) : undefined;
  }
}

function handleDragLeave(): void {
  if (props.activeDragSessionId) {
    dragEnterCount.value = Math.max(0, dragEnterCount.value - 1);
    if (dragEnterCount.value === 0) pinDropBefore.value = undefined;
  }
}

function handleDrop(event: DragEvent): void {
  dragEnterCount.value = 0;
  isOverOwnFamily.value = false;
  const pinBefore = props.pinned && pinnedAcceptsDrag.value ? pinDropTarget(event) : undefined;
  pinDropBefore.value = undefined;

  if (!props.activeDragSessionId) {
    return;
  }

  if (props.pinned) {
    event.preventDefault();
    if (pinBefore !== undefined) emit("pinSession", props.activeDragSessionId, pinBefore);
    return;
  }

  if (draggedBackHome.value) {
    event.preventDefault();
    emit("unpinSession", props.activeDragSessionId);
    return;
  }

  // A fork or a started session dropped on its own project, outside its family, moves out of its parent.
  const movingOut = draggedOutOfParent.value;
  if (movingOut) {
    event.preventDefault();
    if (!overOwnFamily(event)) emit("moveOutOfParent", movingOut.session.id);
    return;
  }

  event.preventDefault();

  const sessionId = props.activeDragSessionId;
  const sourceProjectId = props.activeDragProjectId;

  if (!sessionId) {
    return;
  }

  const targetProjectId = props.project.projectId;

  // No-op: same project
  if (sourceProjectId === targetProjectId) {
    return;
  }

  emit("moveSession", sessionId, targetProjectId);

  // Auto-expand the target project if it is currently collapsed
  if (!props.expanded) {
    emit("toggle", props.project.id);
  }
}

/** A session that started from the draft keeps the draft row's key, so it replaces it in place. */
function rowKey(session: SessionListItem): string {
  return props.rowKeys?.[session.session.id] ?? session.session.id;
}

function handleToggle(): void {
  emit("toggle", props.project.id);
}

function handleSessionSelect(session: SessionListItem): void {
  emit("selectSession", session);
}

function handleContextMenuOpenChange(value: boolean): void {
  isContextMenuOpen.value = value;
}

function startRename(): void {
  if (!canShowContextMenu.value || isAnyActionPending.value) {
    return;
  }

  isContextMenuOpen.value = false;
  isInlineEditing.value = true;
}

function cancelRename(): void {
  isInlineEditing.value = false;
}

function handleHeaderKeydown(event: KeyboardEvent): void {
  if (event.key !== "F2") {
    return;
  }

  event.preventDefault();
  startRename();
}

function handleNewSessionRequest(): void {
  if (!props.project.projectId) {
    return;
  }

  isContextMenuOpen.value = false;
  emit("newSession", props.project.projectId);
}

async function handleRename(nextName: string): Promise<void> {
  const trimmedName = nextName.trim();
  isInlineEditing.value = false;

  if (!props.project.projectId || trimmedName.length === 0 || trimmedName === props.project.name) {
    return;
  }

  try {
    await updateProject(props.project.projectId, { name: trimmedName, description: null });
    emit("projectChanged");
  } catch {
    // Errors are handled by the mutation composable state.
  }
}

async function handleMoveUp(): Promise<void> {
  if (!props.project.projectId || props.project.moveUpTargets.length === 0) {
    return;
  }

  isContextMenuOpen.value = false;

  try {
    for (const target of props.project.moveUpTargets) {
      await reorderProject(target.projectId, target.position);
    }

    emit("projectChanged");
  } catch {
    // Errors are handled by the mutation composable state.
  }
}

async function handleMoveDown(): Promise<void> {
  if (!props.project.projectId || props.project.moveDownTargets.length === 0) {
    return;
  }

  isContextMenuOpen.value = false;

  try {
    for (const target of props.project.moveDownTargets) {
      await reorderProject(target.projectId, target.position);
    }

    emit("projectChanged");
  } catch {
    // Errors are handled by the mutation composable state.
  }
}

function openDeleteDialog(): void {
  if (!canShowContextMenu.value) {
    return;
  }

  isContextMenuOpen.value = false;
  isDeleteDialogOpen.value = true;
}

async function handleDelete(mode: DeleteProjectMode): Promise<void> {
  if (!props.project.projectId) {
    return;
  }

  try {
    await deleteProject(props.project.projectId, mode);
    isDeleteDialogOpen.value = false;
    emit("projectChanged");
  } catch {
    // Errors are handled by the mutation composable state.
  }
}
</script>

<template>
  <section
    class="project-group"
    :class="{ 'project-group--pinned': pinned, 'project-group--list': list }"
    :data-project-id="project.projectId"
    @dragover="handleDragOver"
    @dragenter="handleDragEnter"
    @dragleave="handleDragLeave"
    @drop="handleDrop"
  >
    <ContextMenu
      v-if="canShowContextMenu && !isInlineEditing"
      :open="isContextMenuOpen"
      @update:open="handleContextMenuOpenChange"
    >
      <ContextMenuTrigger as-child>
        <div
          class="project-shell"

        >
          <button
            type="button"
            class="project-header"
            :class="{ collapsed: !expanded, 'project-header--drop-target': isDropTarget }"
            :aria-expanded="expanded"
            :aria-dropeffect="isDropTarget ? 'move' : 'none'"
            @click="handleToggle"
            @keydown="handleHeaderKeydown"
          >
            <span
              class="project-lead"
              aria-hidden="true"
            >
              <Pin
                v-if="pinned"
                class="project-lead__icon"
              />
              <Folder
                v-else
                class="project-lead__icon"
              />
              <ChevronDown class="project-chevron" />
            </span>
            <span class="project-copy">
              <span class="project-title">{{ project.name }}</span>
            </span>
            <span
              v-if="summary"
              class="project-summary"
              :class="`project-summary--${summary.kind}`"
              :data-slot="summary.kind"
              data-testid="project-summary"
            >
              <MessageCircleQuestion
                v-if="summary.kind === 'waiting'"
                aria-hidden="true"
              />
              <StatusGlyph
                v-else
                status="active"
                :label="summary.label"
                aria-hidden="true"
              />
              <span aria-hidden="true">{{ formatCount(summary.count) }}</span>
              <span class="sr-only">{{ summary.label }}</span>
            </span>
          </button>

          <button
            v-if="canShowContextMenu"
            type="button"
            class="project-new"
            data-testid="project-new-session"
            :aria-label="`New session in ${project.name}`"
            :title="`New session in ${project.name}`"
            :disabled="isAnyActionPending"
            @click.stop="handleNewSessionRequest"
          >
            <Plus aria-hidden="true" />
          </button>

          <DropdownMenu v-if="list">
            <DropdownMenuTrigger as-child>
              <Button
                variant="toolbar-icon"
                size="toolbar"
                class="project-more"
                :aria-label="`More actions for ${project.name}`"
                title="More"
                data-testid="project-more"
                :disabled="isAnyActionPending"
                @click.stop
              >
                <Ellipsis aria-hidden="true" />
              </Button>
            </DropdownMenuTrigger>
            <DropdownMenuContent
              align="start"
              class="w-48"
            >
              <DropdownMenuItem @select="handleNewSessionRequest">
                <Plus class="size-3.5" />
                New session
              </DropdownMenuItem>
              <DropdownMenuSeparator />
              <DropdownMenuItem @select="startRename">
                <Pencil class="size-3.5" />
                Rename
              </DropdownMenuItem>
              <DropdownMenuItem
                v-if="project.canMoveUp"
                @select="handleMoveUp"
              >
                <ArrowUp class="size-3.5" />
                Move up
              </DropdownMenuItem>
              <DropdownMenuItem
                v-if="project.canMoveDown"
                @select="handleMoveDown"
              >
                <ArrowDown class="size-3.5" />
                Move down
              </DropdownMenuItem>
              <DropdownMenuSeparator />
              <DropdownMenuItem
                variant="destructive"
                @select="openDeleteDialog"
              >
                <Trash2 class="size-3.5" />
                Delete…
              </DropdownMenuItem>
            </DropdownMenuContent>
          </DropdownMenu>
        </div>
      </ContextMenuTrigger>

      <ContextMenuContent class="w-56">
        <ContextMenuItem
          :disabled="isAnyActionPending"
          @select="handleNewSessionRequest"
        >
          <Plus class="size-3.5" />
          New session
        </ContextMenuItem>

        <ContextMenuSeparator />

        <ContextMenuItem
          :disabled="isAnyActionPending"
          @select="startRename"
        >
          <Pencil class="size-3.5" />
          Rename
          <ContextMenuShortcut>F2</ContextMenuShortcut>
        </ContextMenuItem>

        <ContextMenuItem
          v-if="project.canMoveUp"
          :disabled="isAnyActionPending"
          @select="handleMoveUp"
        >
          <ArrowUp class="size-3.5" />
          Move up
        </ContextMenuItem>

        <ContextMenuItem
          v-if="project.canMoveDown"
          :disabled="isAnyActionPending"
          @select="handleMoveDown"
        >
          <ArrowDown class="size-3.5" />
          Move down
        </ContextMenuItem>

        <ContextMenuSeparator />

        <ContextMenuItem
          variant="destructive"
          :disabled="isAnyActionPending"
          @select="openDeleteDialog"
        >
          <Trash2 class="size-3.5" />
          Delete…
        </ContextMenuItem>
      </ContextMenuContent>
    </ContextMenu>

    <div
      v-else
      class="project-shell"
    >
      <button
        v-if="!isInlineEditing"
        type="button"
        class="project-header"
        :class="{ collapsed: !expanded, 'project-header--drop-target': isDropTarget }"
        :aria-expanded="expanded"
        :aria-dropeffect="isDropTarget ? 'move' : 'none'"
        :data-testid="pinned ? 'pinned-header' : undefined"
        @click="handleToggle"
        @keydown="handleHeaderKeydown"
      >
        <span
          class="project-lead"
          aria-hidden="true"
        >
          <Pin
            v-if="pinned"
            class="project-lead__icon"
          />
          <Folder
            v-else
            class="project-lead__icon"
          />
          <ChevronDown class="project-chevron" />
        </span>
        <span class="project-copy">
          <span class="project-title">{{ project.name }}</span>
      </span>
        <span
          v-if="summary"
          class="project-summary"
          :class="`project-summary--${summary.kind}`"
          :data-slot="summary.kind"
          data-testid="project-summary"
        >
          <MessageCircleQuestion
            v-if="summary.kind === 'waiting'"
            aria-hidden="true"
          />
          <StatusGlyph
            v-else
            status="active"
            :label="summary.label"
            aria-hidden="true"
          />
          <span aria-hidden="true">{{ formatCount(summary.count) }}</span>
            <span class="sr-only">{{ summary.label }}</span>
          </span>
      </button>

      <div
        v-else
        class="project-header project-header--editing"
        :class="{ collapsed: !expanded }"
      >
        <span
          class="project-lead"
          aria-hidden="true"
        >
          <Pin
            v-if="pinned"
            class="project-lead__icon"
          />
          <Folder
            v-else
            class="project-lead__icon"
          />
          <ChevronDown class="project-chevron" />
        </span>
        <span class="project-copy">
          <InlineEdit
            :initial-value="project.name"
            :disabled="isUpdating"
            placeholder="Project name"
            @cancel="cancelRename"
            @commit="handleRename"
          />
        </span>

        <span class="project-spacer" />
      </div>
    </div>

    <Transition
      :css="false"
      @enter="heightEnter"
      @leave="heightLeave"
    >
      <TransitionGroup
        v-if="expanded"
        tag="div"
        class="project-content"
        :class="{ 'project-content--drop-end': pinned && pinDropBefore === null && entries.length > 0 }"
        :css="false"
        @enter="heightEnter"
        @leave="heightLeave"
      >
        <div
          v-if="pinned && entries.length === 0"
          key="pinned-empty"
          class="pinned-empty"
          :class="{ 'pinned-empty--over': dragEnterCount > 0 && pinnedAcceptsDrag }"
          data-testid="pinned-empty"
        >
          <Pin aria-hidden="true" />
          Drop here to pin
        </div>
        <div
          v-if="draft"
          :key="draft.key"
          class="project-row"
        >
          <DraftSessionRow
            :draft="draft"
            :active="draftActive ?? false"
            @open="emit('openDraft')"
          />
        </div>
        <!-- SessionItem renders several root nodes (row + dialogs), so each row
             gets a single element wrapper the transition can animate. -->
        <div
          v-for="entry in entries"
          :key="entry.kind === 'run' ? `run:${entry.runId}` : rowKey(entry.session)"
          class="project-row"
          :class="{
            'project-row--drop-before': entry.kind !== 'run' && pinDropBefore === entry.session.session.id,
          }"
          :data-family="entry.kind === 'run' ? undefined : entry.session.session.id"
        >
          <WorkflowRunGroup
            v-if="entry.kind === 'run'"
            :run="entry.run"
            :steps="entry.steps"
            :active-session-id="activeSessionId"
            :open-on-machine="openOnMachine"
            :machine-not-answering="machineNotAnswering"
            @select-session="handleSessionSelect"
            @drag-session-start="handleSessionDragStart"
            @drag-session-end="handleSessionDragEnd"
          />
          <template v-else>
            <SessionItem
              :session="entry.session"
              :active="entry.session.session.id === activeSessionId"
              :running-count="runningCounts?.get(entry.session.session.id)"
              top-level
              :has-children="hasChildren(entry.session)"
              :children-expanded="childrenExpanded(entry.session)"
              :rollup="treeCountsOf(entry.session)"
              :open-on-machine="openOnMachine"
              :machine-not-answering="machineNotAnswering"
              @select="handleSessionSelect"
              @toggle-children="toggleChildren(entry.session)"
              @drag-session-start="handleSessionDragStart"
              @drag-session-end="handleSessionDragEnd"
            />
            <div
              v-if="hasChildren(entry.session) && childrenExpanded(entry.session) && childrenPending(entry.session)"
              class="session-children session-children--loading"
              data-testid="session-children-loading"
            >
              <Spinner
                size="xs"
                label="Loading the sessions started from this one"
              />
            </div>
            <div
              v-else-if="hasChildren(entry.session) && childrenExpanded(entry.session)"
              class="session-children"
              role="group"
              :aria-label="`Started from ${entry.session.session.title || 'this session'}`"
              data-testid="session-children"
            >
              <div
                v-for="child in familyRows.get(entry.session.session.id)"
                :key="child.key"
                class="session-child"
                :style="rowStyle(child.line.depth)"
              >
                <i
                  v-for="level in child.line.through"
                  :key="level"
                  class="lineage-line"
                  :style="lineStyle(level)"
                  aria-hidden="true"
                />
                <i
                  class="lineage-line"
                  :class="{ 'lineage-line--last': child.line.last }"
                  :style="lineStyle(child.line.depth)"
                  aria-hidden="true"
                />
                <i
                  class="lineage-stub"
                  :style="lineStyle(child.line.depth)"
                  aria-hidden="true"
                />
                <SubagentSessionRow
                  v-if="child.kind === 'subagent'"
                  :item="child.work"
                  :active="child.work.childSessionId === activeSessionId"
                />
                <SessionItem
                  v-else
                  :session="child.item"
                  :kind-label="child.label"
                  :active="child.item.session.id === activeSessionId"
                  :running-count="runningCounts?.get(child.item.session.id)"
                  :open-on-machine="openOnMachine"
                  :machine-not-answering="machineNotAnswering"
                  @select="handleSessionSelect"
                  @drag-session-start="handleSessionDragStart"
                  @drag-session-end="handleSessionDragEnd"
                />
              </div>
            </div>
          </template>
        </div>
      </TransitionGroup>
    </Transition>

    <Button
      v-if="expanded && hasMore"
      variant="ghost"
      size="sm"
      class="project-load-more"
      data-testid="project-load-more"
      :disabled="loadingMore"
      @click="emit('loadMore')"
    >
      <Spinner
        v-if="loadingMore"
        size="xs"
      />
      Show older
    </Button>

    <ConfirmDeleteProjectDialog
      v-model:open="isDeleteDialogOpen"
      :project-name="project.name"
      :session-count="project.sessionCount"
      :is-deleting="isDeleting"
      @confirm="handleDelete"
    />
  </section>
</template>

<style scoped>
.project-group + .project-group {
  margin-top: 10px;
}

.project-shell {
  position: relative;
  width: 100%;
}

/* The + sits in a slot the title always reserves (margin on .project-title), so nothing moves when it appears. */
.project-shell > .project-header .project-title {
  margin-right: 28px;
}

.project-new {
  position: absolute;
  top: 2px;
  right: 34px;
  width: 22px;
  height: 22px;
  display: grid;
  place-items: center;
  padding: 0;
  border: 0;
  border-radius: 6px;
  background: transparent;
  color: var(--muted);
  cursor: pointer;
  opacity: 0;
  transition: opacity var(--transition), background var(--transition), color var(--transition);
}

.project-new svg {
  width: 15px;
  height: 15px;
}

.project-shell:hover .project-new,
.project-shell:has(:focus-visible) .project-new {
  opacity: 1;
}

.project-new:hover {
  background: color-mix(in srgb, var(--text) 10%, transparent);
  color: var(--accent-text);
}

.project-new:focus-visible {
  outline: 2px solid var(--accent);
  outline-offset: -1px;
}

/* No hover on touch: always shown, with a 44px hit area around the 22px mark. */
@media (hover: none) {
  .project-new {
    opacity: 1;
    color: color-mix(in srgb, var(--text) 65%, transparent);
  }

  .project-new::after {
    content: "";
    position: absolute;
    inset: -11px;
  }
}

.project-header {
  width: 100%;
  min-height: 26px;
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 0 10px 0 6px;
  cursor: pointer;
  border: 0;
  border-radius: var(--radius-btn);
  background: transparent;
  color: var(--muted);
  text-align: left;
  transition: background var(--transition), color var(--transition);
}

.project-header:hover {
  background: color-mix(in srgb, var(--text) 5%, transparent);
  color: var(--text);
}

.project-header--editing {
  cursor: default;
}

.project-header--editing:hover {
  background: transparent;
}

.project-header--drop-target {
  outline: 2px dashed var(--accent);
  outline-offset: -2px;
  background: rgba(var(--accent-rgb, 139, 92, 246), 0.08);
}

.project-header:focus-visible {
  outline: 2px solid var(--accent);
  outline-offset: -2px;
}

/* A group header leads with a folder (a pin for Pinned); hovering or focusing the header swaps it for the chevron. */
.project-lead {
  position: relative;
  display: grid;
  place-items: center;
  width: 14px;
  height: 14px;
  flex-shrink: 0;
}

.project-lead__icon,
.project-chevron {
  grid-area: 1 / 1;
  width: 14px;
  height: 14px;
  color: var(--muted);
}

.project-chevron {
  opacity: 0;
  transition: transform var(--transition), opacity var(--transition);
}

.project-header.collapsed .project-chevron {
  transform: rotate(-90deg);
}

.project-header:focus-visible .project-lead__icon {
  opacity: 0;
}

.project-header:focus-visible .project-chevron {
  opacity: 1;
}

@media (hover: hover) {
  .project-header:hover .project-lead__icon {
    opacity: 0;
  }

  .project-header:hover .project-chevron {
    opacity: 1;
  }
}

.project-copy {
  flex: 1 1 auto;
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 2px;
}

.project-title {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  font-size: 0.85714rem;
  font-weight: 600;
  line-height: 1.3;
}

.project-spacer {
  flex: 1;
}

/* What a session started, under it: running subagents, forks, sessions its agent started, on a tree with elbow lines.
   The lines are barely there and stay that way. */
.project-row {
  --lineage-line: color-mix(in srgb, var(--muted) 16%, transparent);
}

.session-children {
  display: flex;
  flex-direction: column;
  margin: 0 0 2px;
}

.session-child {
  position: relative;
}

.session-children--loading {
  min-height: 28px;
  padding-left: 29px;
  justify-content: center;
}

/* "Show older": a quiet row, as tall as a session row. */
.project-load-more {
  width: 100%;
  height: 32px;
  justify-content: flex-start;
  margin: 0;
  padding: 0 8px 0 46px;
  --row-radius: calc(var(--radius-btn) - 2px);
  border-radius: var(--row-radius);
  color: var(--muted);
  font-size: 0.92857rem;
  font-weight: 400;
}

.project-load-more:hover {
  color: var(--text);
}

.session-children :deep(.session-item),
.session-children :deep(.subagent-row) {
  min-height: 28px;
  padding-left: var(--lineage-indent);
}

.lineage-line,
.lineage-stub {
  position: absolute;
  left: var(--lx);
  background: var(--lineage-line);
  pointer-events: none;
}

.lineage-line {
  top: 0;
  bottom: 0;
  width: 1px;
}

.lineage-line--last {
  bottom: 50%;
}

.lineage-stub {
  top: 50%;
  width: 9px;
  height: 1px;
}

.project-content {
  padding-top: 2px;
  overflow: hidden;
}

/* Where a session dragged into Pinned will go: a line before a pinned row, or after the last. */
.project-row,
.project-content--drop-end {
  position: relative;
}

.project-row--drop-before::before,
.project-content--drop-end::after {
  content: "";
  position: absolute;
  left: 10px;
  right: 10px;
  height: 2px;
  border-radius: 1px;
  background: var(--accent);
  pointer-events: none;
  z-index: 1;
}

.project-row--drop-before::before {
  top: -1px;
}

.project-content--drop-end::after {
  bottom: 0;
}

.pinned-empty {
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 6px;
  height: 36px;
  margin: 2px 0;
  border: 1.5px dashed color-mix(in srgb, var(--muted) 45%, transparent);
  border-radius: var(--radius-btn);
  color: var(--muted);
  font-size: 0.85714rem;
}

.pinned-empty svg {
  width: 12px;
  height: 12px;
}

.pinned-empty--over {
  border-color: var(--accent);
  color: var(--accent-text);
  background: color-mix(in srgb, var(--accent) 7%, transparent);
}
/* ── The sidebar's one list: a 32px heading per project, and sessions with no indent ─────────────────────────── */
.project-group--list {
  /* The same corner as a session row. */
  --row-radius: calc(var(--radius-btn) - 2px);
}

.project-group--list .project-header {
  min-height: 32px;
  gap: 8px;
  padding: 0 8px;
  border-radius: var(--row-radius);
  color: var(--text);
}

.project-group--list .project-shell > .project-header .project-title {
  margin-right: 0;
  font-size: 0.92857rem;
  font-weight: 400;
}

.project-group--list .project-content {
  padding-top: 0;
}

/* The one slot on a folded heading: what waits on you, else what runs. */
.project-summary {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  flex-shrink: 0;
  font-size: 0.85714rem;
  font-variant-numeric: tabular-nums;
}

.project-summary svg {
  width: 14px;
  height: 14px;
}

.project-summary--waiting {
  color: var(--status-waiting-text);
}

.project-summary--waiting svg {
  color: var(--status-waiting);
}

.project-summary--running {
  color: var(--running-text);
}

/* ⋯ and + sit on the heading's right and take the summary's place while it's hovered or focused. */
.project-group--list .project-new,
.project-more {
  top: 5px;
}

.project-group--list .project-new {
  right: 4px;
}

.project-more {
  position: absolute;
  right: 28px;
  opacity: 0;
  transition: opacity var(--transition), background var(--transition), color var(--transition);
}

.project-more svg {
  width: 16px;
  height: 16px;
}

.project-shell:hover .project-more,
.project-shell:has(:focus-visible) .project-more,
.project-more[data-state="open"] {
  opacity: 1;
}

@media (hover: hover) {
  .project-shell:hover .project-summary,
  .project-shell:has(:focus-visible) .project-summary {
    visibility: hidden;
  }

  /* Sessions have no indent: the status mark takes the folder icon's column and the title starts under the name.
     A parent's caret takes the mark's place while the row is hovered or focused, as the chevron does the folder. */
  .project-group--list :deep(.session-item--top) {
    position: relative;
    padding-left: 7px;
  }

  .project-group--list :deep(.session-item--top .session-caret-slot) {
    display: none;
  }

  .project-group--list :deep(.session-item--top .session-caret) {
    position: absolute;
    left: 8px;
    top: 50%;
    margin: 0;
    transform: translateY(-50%);
  }

  .project-group--list :deep(.session-item--top:hover:has(.session-caret) .session-mark),
  .project-group--list :deep(.session-item--top:focus-visible:has(.session-caret) .session-mark) {
    visibility: hidden;
  }

  .project-group--list :deep(.session-item--top .session-mark) {
    margin-right: -1px;
  }
}

.project-group--list .project-load-more {
  padding-left: 30px;
}
</style>
