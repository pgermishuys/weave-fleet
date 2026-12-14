<script setup lang="ts">
import { formatCount } from "@/lib/format";
import { computed, nextTick, shallowRef, useTemplateRef } from "vue";
import StatusGlyph from "./StatusGlyph.vue";
import ProgressRing from "./ProgressRing.vue";
import { Button } from "@/components/ui/button";
import { useRouter } from "@tanstack/vue-router";
import { requestAddTag } from "@/composables/use-tag-request";
import {
  Archive,
  ArchiveRestore,
  ArrowDown,
  ArrowUp,
  Check,
  ChevronRight,
  Copy,
  CornerDownRight,
  CornerLeftUp,
  Ellipsis,
  FolderOpen,
  GitFork,
  GitPullRequest,
  MessageCircleQuestion,
  Paperclip,
  Pencil,
  Pin,
  PinOff,
  Plus,
  Repeat,
  Sparkles,
  Tag,
  Trash2,
} from "lucide-vue-next";
import {
  ContextMenu,
  ContextMenuContent,
  ContextMenuHint,
  ContextMenuItem,
  ContextMenuSeparator,
  ContextMenuShortcut,
  ContextMenuSub,
  ContextMenuSubContent,
  ContextMenuSubTrigger,
  ContextMenuTrigger,
} from "@/components/ui/context-menu";
import {
  useDeleteSession,
  useForkSession,
  useMoveSession,
  useNewSessionInFolder,
  useRenameSession,
} from "@/composables/use-session-actions";
import { useProjects } from "@/composables/use-projects";
import { useAutomationsNav } from "@/composables/use-automations-nav";
import { useEnabledHarnesses } from "@/composables/use-enabled-harnesses";
import { useWorkflowsFeature } from "@/composables/use-workflows-feature";
import { useWorkflowsNav } from "@/composables/use-workflows-nav";
import { DRAFT_COST_NOTE } from "@/lib/workflow-draft";
import type { SessionListItem } from "@/api/client";
import { sessionCache } from "@/lib/session-cache";
import { dispatchSessionRemoved } from "@/lib/session-sync";
import { isSessionLive, sessionRowDim, sessionRowStatus } from "@/lib/session-row-status";
import { useRelativeTime } from "@/composables/use-relative-time";
import { useSessionsStore } from "@/stores/sessions";
import { useArchiveQueueStore } from "@/stores/archive-queue";
import { useLineageMovesStore } from "@/stores/lineage-moves";
import { useSessionPinsStore } from "@/stores/session-pins";
import { isPinned, pinnedNeighbourFor } from "@/lib/session-pins";
import { movableBackUnder, movableOutOf } from "@/lib/session-lineage";
import { useSessionSelectionStore } from "@/stores/session-selection";
import OpenToolContextSubmenu from "@/components/sessions/OpenToolContextSubmenu.vue";
import { blockReasons, prState, prWords } from "@/lib/pr-state";
import { linkNumber, linkPrFacts } from "@/lib/smart-links";
import { useSmartLinksStore } from "@/stores/smart-links";
import { confirmAction } from "@/components/ui/confirm";
import { clearSessionAttachments } from "@/api/session-attachments";
import { useMachineTarget } from "@/lib/machine-target";
import { useMachinesStore } from "@/stores/machines";
import { useSessionListOn } from "@/stores/session-list-on";
import { useSessionUnreadStore } from "@/stores/session-unread";
import { plainTerminalText } from "@/lib/tool-output";

interface Props {
  session: SessionListItem;
  active: boolean;
  /** Shown instead of the title: a workflow step's name under its run. */
  label?: string;
  /** Shown instead of the row's status: "With you" on a workflow step the user finishes, while it's open. */
  stepNote?: string;
  /** Under its parent: how it came from it ("fork", "started"), shown instead of the row's status. */
  kindLabel?: string;
  /** How much work its agent has running: the green chip. */
  runningCount?: number;
  /** A row at the top of its project, not nested under another: it keeps the caret's place even with nothing under it. */
  topLevel?: boolean;
  /** Whether it has children nested under it, and whether they show. */
  hasChildren?: boolean;
  childrenExpanded?: boolean;
  /** What's under it, from the session tree: while it's folded, the slot says what waits on you or runs below. */
  rollup?: { childCount: number; liveCount: number; waitingCount: number };
  /**
   * On a machine that isn't live: the machine's name. The row opens the session there in place, and renaming, pinning,
   * archiving, moving, dragging and picking it act on that machine (the one its group provides). "Open in" isn't
   * offered: its folder is on that machine, not here.
   */
  openOnMachine?: string;
  /** That machine isn't answering: a working row says so instead of working on for good, and offers no actions. */
  machineNotAnswering?: boolean;
}

interface Emits {
  select: [session: SessionListItem];
  toggleChildren: [];
  dragSessionStart: [sessionId: string, projectId: string | null];
  dragSessionEnd: [];
}

const props = defineProps<Props>();
const emit = defineEmits<Emits>();
const sessionsStore = useSessionsStore();
const archiveQueue = useArchiveQueueStore();
const lineageMoves = useLineageMovesStore();
const pins = useSessionPinsStore();
const selection = useSessionSelectionStore();
const router = useRouter();
const { startCreateFromSession } = useAutomationsNav();
const { isWorkflowsEnabled } = useWorkflowsFeature();
const { harnesses } = useEnabledHarnesses();
const workflowsNav = useWorkflowsNav();

const isInlineEditing = shallowRef(false);
const isContextMenuOpen = shallowRef(false);
const machine = useMachineTarget();
const machines = useMachinesStore();
const isRestoring = shallowRef(false);
const renameDraft = shallowRef("");
const initialRenameTitle = shallowRef("");
const hasHandledInlineRename = shallowRef(false);
const inlineTitleRef = useTemplateRef<HTMLInputElement>("inlineTitle");

const {
  renameSession,
  isLoading: isRenaming,
} = useRenameSession();
const {
  forkSession,
  isForking,
  forkingSessionId,
} = useForkSession();
const {
  startSessionInFolderOf,
  startingFromSessionId,
} = useNewSessionInFolder();
const {
  moveSession,
  isMoving,
} = useMoveSession();
const {
  deleteSession,
  isDeleting,
} = useDeleteSession();
const {
  projects,
  isLoading: isProjectsLoading,
} = useProjects({
  enabled: computed(() => isContextMenuOpen.value),
});

const sessionId = computed(() => props.session.session.id);
const instanceId = computed(() => props.session.instanceId);
const rawTitle = computed(() => props.session.session.title ?? "");
/** Started in a terminal (and no terminal has it open now: the chip says so then). */
const fromTerminal = computed(() => props.session.spawnKind === "terminal");

const displayTitle = computed(() => props.label || plainTerminalText(props.session.session.title ?? "").trim() || "Untitled session");
const now = useRelativeTime();
const rowStatus = computed(() => sessionRowStatus(props.session, now.value, !props.machineNotAnswering));
// A working row whose machine went quiet has no working glyph: it can't be known to work.
const isLive = computed(() => isSessionLive(props.session) && !(props.machineNotAnswering && props.session.sessionStatus === "active"));
// The open session never dims.
const rowDim = computed(() => (props.active ? 0 : sessionRowDim(props.session, now.value, props.runningCount ?? 0)));
const progress = computed(() => {
  const summary = props.session.progress;
  if (!summary || summary.total <= 0) return null;
  // Progress shows in the row's one slot only while the session works; a quiet session's is in its tooltip.
  return rowStatus.value.tone === "working" ? summary : null;
});
const progressDescription = computed(() => {
  const summary = props.session.progress;
  if (!summary) return "";
  const counts = `${summary.done} of ${summary.total} done`;
  return summary.current ? `${counts}. Now: ${summary.current}` : counts;
});
// The pull request the session opened (or started from), once GitHub has answered for it.
const smartLinks = useSmartLinksStore();
const prBadge = computed(() => {
  const link = smartLinks.sessionPullRequest(sessionId.value);
  const number = link ? linkNumber(link) : null;
  if (!link || number === null || link.enrichmentStatus !== "resolved") return null;
  const facts = linkPrFacts(link);
  const reasons = blockReasons(facts);
  return {
    number,
    state: prState(facts),
    // Only failing checks or a conflict ask for the user's attention on the row; the rest is in the tooltip.
    attention: reasons.includes("checks") || reasons.includes("conflict"),
    description: `Pull request #${number} · ${prWords(facts)}`,
  };
});
const unread = useSessionUnreadStore();
/** Finished while it wasn't the open session: the blue dot, until it's opened. */
const isUnread = computed(() => !props.active && unread.isUnread(sessionId.value));
/** What the 16px slot on the left holds: working, waiting, failed, an interrupted turn, or finished and unread. Idle is empty. */
const mark = computed<"live" | "waiting" | "failed" | "cut" | "unread" | null>(() => {
  if (isLive.value) return props.session.sessionStatus === "waiting_input" ? "waiting" : "live";
  if (rowStatus.value.tone === "error") return "failed";
  if (props.session.interrupted || rowStatus.value.tone === "retry") return "cut";
  return isUnread.value ? "unread" : null;
});
/**
 * The one slot on the right, only when something needs saying: a pull request that needs attention, else progress
 * while it works, else the work its agent has running in the background, else an open pull request as a quiet number, else the way a nested session came from its parent.
 */
const slot = computed<"rollup-waiting" | "pr-attention" | "progress" | "running" | "rollup-running" | "pr" | "rollup-count" | "kind" | null>(() => {
  const pr = prBadge.value;
  const below = folded.value ? props.rollup : undefined;
  if (below && below.waitingCount > 0) return "rollup-waiting";
  if (pr?.attention) return "pr-attention";
  if (progress.value) return "progress";
  if (props.runningCount) return "running";
  if (below && below.liveCount > 0) return "rollup-running";
  if (pr && (pr.state === "open" || pr.state === "draft" || pr.state === "blocked")) return "pr";
  if (below && below.childCount > 0) return "rollup-count";
  if (props.kindLabel) return "kind";
  return null;
});
/** A parent with its children folded away. */
const folded = computed(() => Boolean(props.hasChildren) && !props.childrenExpanded);
const rollupLabel = computed(() => {
  const r = props.rollup;
  if (!r) return "";
  if (slot.value === "rollup-waiting") return `${formatCount(r.waitingCount)} waiting on you`;
  if (slot.value === "rollup-running") return `${formatCount(r.liveCount)} running`;
  return `${formatCount(r.childCount)} started from it`;
});
/** What the row left out, with the full title: its tooltip (ages in the user's own format). */
const rowTooltip = computed(() => {
  if (readOnly.value) {
    const why = props.machineNotAnswering && props.session.sessionStatus === "active" ? `\n${rowStatus.value.description}` : "";
    return `${displayTitle.value}\nOpen on ${props.openOnMachine}${why}`;
  }
  const status = rowStatus.value;
  const lines = [displayTitle.value];
  if (props.stepNote) lines.push(props.stepNote);
  if (status.tone === "quiet" && status.title) lines.push(`Last active ${status.title}`);
  else if (status.description) lines.push(status.description);
  if (props.kindLabel) lines.push(props.kindLabel);
  if (props.session.inTerminal) lines.push("A terminal has this session open");
  else if (fromTerminal.value) lines.push("Started in a terminal");
  if (props.runningCount) lines.push(runningChipLabel.value);
  if (props.session.progress && props.session.progress.total > 0) lines.push(progressDescription.value);
  if (prBadge.value) lines.push(prBadge.value.description);
  return lines.join("\n");
});

/** ⋯ opens the row's context menu, the same items, under the button. */
function openMenuFromButton(event: MouseEvent): void {
  const target = event.currentTarget as HTMLElement | null;
  const shell = target?.closest<HTMLElement>(".session-item-shell");
  if (!target || !shell) return;
  const box = target.getBoundingClientRect();
  shell.dispatchEvent(new MouseEvent("contextmenu", {
    bubbles: true,
    cancelable: true,
    clientX: box.left,
    clientY: box.bottom + 2,
  }));
}

const isArchivedSession = computed(() => props.session.retentionStatus === "archived");
/** On another machine: its row acts there, and the list it's in is that machine's. */
const onOtherMachine = computed(() => Boolean(props.openOnMachine));
const list = useSessionListOn()(machine);
/** The tree the row is picked in: null for the live machine's, else its machine's key. */
const selectionMachine = computed(() => (onOtherMachine.value ? machine.key : null));
// A machine that isn't answering can't be asked: its rows only open, with a menu of what doesn't need it.
const readOnly = computed(() => onOtherMachine.value && Boolean(props.machineNotAnswering));
const fallbackCanArchive = computed(() => !isArchivedSession.value);
// The retention state wins over capabilities, which only refresh with the list.
const canArchive = computed(() => !readOnly.value
  && !isArchivedSession.value && (props.session.capabilities?.canArchive ?? fallbackCanArchive.value));
const canRestore = computed(() => !readOnly.value && isArchivedSession.value);
const isSelected = computed(() => selection.isSelected(sessionId.value));
/** Whether the row can be picked: not while its machine isn't answering. */
const canSelect = computed(() => !readOnly.value);
/** Whether rows are being picked in the row's own machine's tree: a pick never spans machines. */
const isSelecting = computed(() => canSelect.value && selection.isSelectingOn(selectionMachine.value));
const canFork = computed(() => props.session.capabilities?.canFork ?? true);
/** Fork shows on every session that isn't archived; on a harness that can't copy a conversation it's off, with why. */
const showFork = computed(() => !isArchivedSession.value);
const forkDisabledReason = computed(() => canFork.value
  ? null
  : props.session.capabilities?.forkDisabledReason ?? "This session can't be forked.");
const canDelete = computed(() => props.session.capabilities?.canDelete ?? true);
/**
 * A fork or a session another session started can be moved out of the session it came from (and back, once out). A
 * subagent's session can't: it belongs to its parent's turn. The menu names the parent it really came from, which may not
 * be the row it sits under (the list shows everything one indent under the top-level session).
 */
function parentTitle(parentId: string): string | null {
  return list.find(parentId)?.session.title?.trim() || null;
}
const moveOutLabel = computed(() => {
  const link = isArchivedSession.value ? null : movableOutOf(props.session);
  if (!link) return null;
  const title = parentTitle(link.parentId);
  return title ? `Move out of "${title}"` : "Move out of its parent";
});
const moveBackLabel = computed(() => {
  const link = isArchivedSession.value ? null : movableBackUnder(props.session);
  if (!link) return null;
  const title = parentTitle(link.parentId);
  return title ? `Move back under "${title}"` : "Move back under its parent";
});
const isForkingCurrentSession = computed(() => isForking.value && forkingSessionId.value === sessionId.value);
const isStartingInFolder = computed(() => startingFromSessionId.value === sessionId.value);
/**
 * Save as workflow… asks the session's harness off the record, as the recap does, so only a harness that can shows
 * it. Decided by the capability, not the harness's name.
 */
const canSaveAsWorkflow = computed(() => isWorkflowsEnabled.value
  && !onOtherMachine.value
  && !isArchivedSession.value
  && harnesses.value.find((harness) => harness.type === props.session.harnessType)?.capabilities.supportsOffTheRecordPrompt === true);
const isAnyActionPending = computed(() =>
  isRestoring.value
  || isDeleting.value
  || isForkingCurrentSession.value
  || isStartingInFolder.value
  || isMoving.value
  || isRenaming.value
);

const isDraggable = computed(() => !readOnly.value && !isInlineEditing.value && !isAnyActionPending.value);
const isDragging = shallowRef(false);

function handleDragStart(event: DragEvent): void {
  if (!isDraggable.value || !event.dataTransfer) {
    event.preventDefault();
    return;
  }

  event.dataTransfer.effectAllowed = "move";
  // Safari requires at least one setData call or the drag is cancelled
  event.dataTransfer.setData("text/plain", sessionId.value);
  event.dataTransfer.setData("application/weave-session-id", sessionId.value);
  event.dataTransfer.setData("application/weave-source-project-id", props.session.projectId ?? "");
  isDragging.value = true;
  emit("dragSessionStart", sessionId.value, props.session.projectId ?? null);
}

function handleDragEnd(): void {
  isDragging.value = false;
  emit("dragSessionEnd");
}

const projectTargets = computed(() => {
  const targets = projects.value.map((project) => ({
    id: project.type === "scratch" ? null : project.id,
    label: project.type === "scratch" ? "Ungrouped" : project.name,
  }));

  if (!targets.some((target) => target.id === null)) {
    targets.unshift({
      id: null,
      label: "Ungrouped",
    });
  }

  return targets;
});

const currentProjectId = computed(() => props.session.projectId ?? null);
const currentProjectLabel = computed(() =>
  projectTargets.value.find((target) => target.id === currentProjectId.value)?.label ?? props.session.projectName ?? null);

const FORK_HINT = "A new session with a copy of this conversation.";

/** The menu's footer while no row is highlighted: where the session lives and what runs it. */
const menuFooter = computed(() => {
  const harness = harnesses.value.find((item) => item.type === props.session.harnessType)?.displayName;
  return [props.session.projectName ?? props.session.workspaceDisplayName, props.session.branch, harness]
    .filter(Boolean)
    .join(" · ");
});


function handleSelect(event: MouseEvent): void {
  if (isInlineEditing.value) {
    return;
  }

  if (!canSelect.value) {
    emit("select", props.session);
    return;
  }

  // ⌘/Ctrl-click and Shift-click pick rows; while any are picked, a plain click adds or removes one.
  if (event.shiftKey) {
    selection.extendTo(sessionId.value, onOtherMachine.value ? null : sessionsStore.activeSessionId, selectionMachine.value);
    return;
  }

  if (event.metaKey || event.ctrlKey || isSelecting.value) {
    selection.toggle(sessionId.value, selectionMachine.value);
    return;
  }

  emit("select", props.session);
}

function handleRowKeydown(event: KeyboardEvent): void {
  if (event.key === "F2" && !readOnly.value) {
    event.preventDefault();
    startRename();
    return;
  }
  // Alt+↑/↓ moves a pinned session up or down in the Pinned group.
  if (event.altKey && pinned.value && !readOnly.value && (event.key === "ArrowUp" || event.key === "ArrowDown")) {
    event.preventDefault();
    void handleMovePin(event.key === "ArrowUp" ? -1 : 1);
    return;
  }
  // A row with children opens and closes like a tree item.
  if (props.hasChildren && (event.key === "ArrowRight" || event.key === "ArrowLeft")) {
    const open = event.key === "ArrowRight";
    if (open === Boolean(props.childrenExpanded)) return;
    event.preventDefault();
    emit("toggleChildren");
  }
}

const runningChipLabel = computed(() => {
  const count = props.runningCount ?? 0;
  return count === 1 ? "1 thing running in the background" : `${count} things running in the background`;
});

function handleArchive(): void {
  isContextMenuOpen.value = false;
  archiveQueue.archive([sessionId.value], machine);
}

const pinned = computed(() => isPinned(props.session));
/** Any session in the list can be pinned, except an archived one. */
const canPin = computed(() => !readOnly.value && !isArchivedSession.value);
const canMovePinUp = computed(() => pinned.value && pinnedNeighbourFor(list.sessions, sessionId.value, -1) !== undefined);
const canMovePinDown = computed(() => pinned.value && pinnedNeighbourFor(list.sessions, sessionId.value, 1) !== undefined);

function handleTogglePin(): void {
  isContextMenuOpen.value = false;
  void (pinned.value ? pins.unpin(sessionId.value, machine) : pins.pin(sessionId.value, null, machine));
}

async function handleMovePin(delta: -1 | 1): Promise<void> {
  isContextMenuOpen.value = false;
  await pins.move(sessionId.value, delta, machine);
  // The row moved in the list: keep the keyboard on it.
  await nextTick();
  [...document.querySelectorAll<HTMLElement>(".session-item-shell[data-session-id]")]
    .find((shell) => shell.dataset.sessionId === sessionId.value)
    ?.querySelector<HTMLElement>(".session-item")
    ?.focus();
}

function handleMoveOut(): void {
  isContextMenuOpen.value = false;
  void lineageMoves.moveOut(sessionId.value, machine);
}

function handleMoveBack(): void {
  isContextMenuOpen.value = false;
  void lineageMoves.moveBack(sessionId.value, machine);
}

async function handleRestore(): Promise<void> {
  isContextMenuOpen.value = false;
  isRestoring.value = true;
  try {
    await archiveQueue.restore(sessionId.value, machine);
  } catch {
    // The archive queue shows the error.
  } finally {
    isRestoring.value = false;
  }
}

function handleContextMenuOpenChange(value: boolean): void {
  isContextMenuOpen.value = value;
}

function startRename(): void {
  if (readOnly.value) return;
  isContextMenuOpen.value = false;
  renameDraft.value = rawTitle.value;
  initialRenameTitle.value = rawTitle.value;
  hasHandledInlineRename.value = false;
  isInlineEditing.value = true;

  void focusInlineTitle();
}

async function focusInlineTitle(): Promise<void> {
  await nextTick();

  const focusAndSelect = (): boolean => {
    const inlineTitle = inlineTitleRef.value;
    if (!inlineTitle) {
      return false;
    }

    inlineTitle.focus({ preventScroll: true });
    inlineTitle.setSelectionRange(0, inlineTitle.value.length);
    return document.activeElement === inlineTitle;
  };

  if (focusAndSelect()) {
    return;
  }

  await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
  if (focusAndSelect()) {
    return;
  }

  window.setTimeout(() => {
    focusAndSelect();
  }, 0);
}

function cancelRename(): void {
  if (hasHandledInlineRename.value) {
    return;
  }

  hasHandledInlineRename.value = true;
  isInlineEditing.value = false;
}

function handleInlineRenameKeydown(event: KeyboardEvent): void {
  if (event.key === "Enter") {
    event.preventDefault();
    void handleRename(renameDraft.value);
    return;
  }

  if (event.key === "Escape") {
    event.preventDefault();
    cancelRename();
  }
}

async function handleRename(nextTitle: string): Promise<void> {
  if (hasHandledInlineRename.value) {
    return;
  }

  hasHandledInlineRename.value = true;
  const trimmedTitle = nextTitle.trim();
  isInlineEditing.value = false;

  if (trimmedTitle.length === 0 || trimmedTitle === rawTitle.value.trim()) {
    return;
  }

  try {
    await renameSession(sessionId.value, trimmedTitle);
    // The sessions store holds the live machine's list; another machine's row is in its own.
    if (onOtherMachine.value) {
      list.patch(sessionId.value, { session: { ...props.session.session, title: trimmedTitle } });
      list.settled();
    }
  } catch {
    // Errors are handled by the mutation composable state.
  }
}

async function handleFork(): Promise<void> {
  if (!canFork.value) {
    return;
  }

  try {
    const response = await forkSession(sessionId.value);
    opensOnRowMachine(response.session.id);
    await router.navigate({
      to: "/sessions/$id",
      params: { id: response.session.id },
      search: {
        instanceId: response.instanceId,
        parentSessionId: undefined,
      },
    });
  } catch {
    // Errors are handled by the mutation composable state.
  }
}

/**
 * A session the row's machine just started (a fork, a new one in its folder) opens there in place, and shows in its
 * list at once.
 */
function opensOnRowMachine(newSessionId: string): void {
  if (!onOtherMachine.value) return;
  machines.rememberSessions(machine.key, [newSessionId]);
  list.settled();
}

/** A new, empty session in this session's folder, on its harness and profile: what Fork did before it copied. */
async function handleNewSessionInFolder(): Promise<void> {
  try {
    const response = await startSessionInFolderOf(sessionId.value);
    opensOnRowMachine(response.session.id);
    await router.navigate({
      to: "/sessions/$id",
      params: { id: response.session.id },
      search: {
        instanceId: response.instanceId,
        parentSessionId: undefined,
      },
    });
  } catch {
    // Errors are handled by the mutation composable state.
  }
}

/** A new automation with this session's first message and folder; the person adds when it runs. */
function handleRepeatOnSchedule(): void {
  startCreateFromSession(sessionId.value);
  void router.navigate({ to: "/automations" });
}

function handleSaveAsWorkflow(): void {
  void router.navigate({ to: "/workflows" });
  void workflowsNav.draftFromSession(sessionId.value, displayTitle.value);
}

async function handleMove(projectId: string | null): Promise<void> {
  if (projectId === currentProjectId.value) {
    return;
  }

  try {
    await moveSession(sessionId.value, projectId);
    const projectName = projectId === null ? null : (projects.value.find((project) => project.id === projectId)?.name ?? null);
    list.patchProject(sessionId.value, projectId, projectName);
    list.settled();
  } catch {
    // Errors are handled by the mutation composable state.
  }
}

async function handleCopyPath(): Promise<void> {
  try {
    await navigator.clipboard.writeText(props.session.workspaceDirectory);
  } catch {
    // Clipboard failures are non-fatal.
  }
}

async function handleCopySessionId(): Promise<void> {
  try {
    await navigator.clipboard.writeText(sessionId.value);
  } catch {
    // Clipboard failures are non-fatal.
  }
}

/** Opens the session if it isn't open, where its header takes the tag input. */
function handleAddTag(): void {
  requestAddTag(sessionId.value);
  if (!props.active) emit("select", props.session);
}

async function handleClearAttachments(): Promise<void> {
  isContextMenuOpen.value = false;
  await confirmAction({
    title: "Clear attachments?",
    subject: displayTitle.value,
    body: "This deletes the files attached to this session. The agent can't read them again. The conversation stays.",
    confirmLabel: "Clear attachments",
    busyLabel: "Clearing…",
    errorMessage: "Couldn't clear the attachments.",
    destructive: true,
    run: () => clearSessionAttachments(machine, sessionId.value),
  });
}

async function handleDelete(): Promise<void> {
  if (!canDelete.value) {
    return;
  }

  isContextMenuOpen.value = false;
  const deleted = await confirmAction({
    title: "Delete this session?",
    subject: displayTitle.value,
    body: "It and its session data are deleted for good.",
    confirmLabel: "Delete session",
    busyLabel: "Deleting…",
    errorMessage: "Couldn't delete the session.",
    destructive: true,
    run: () => deleteSession(sessionId.value, instanceId.value),
  });
  if (deleted) removeSessionFromStore();
}

function removeSessionFromStore(): void {
  sessionCache.delete(sessionId.value, instanceId.value);
  dispatchSessionRemoved(sessionId.value);
  sessionsStore.removeSession(sessionId.value);
  list.settled();
}
</script>

<template>
  <ContextMenu
    :open="isContextMenuOpen"
    @update:open="handleContextMenuOpenChange"
  >
    <ContextMenuTrigger as-child>
      <div
        class="session-item-shell"
        :class="{ 'session-item-shell--dragging': isDragging, 'session-item-shell--archivable': canArchive && !isSelecting }"
        data-tree-leaf
        :data-session-id="session.session.id"
        :draggable="isDraggable"
        aria-roledescription="draggable session"
        @dragstart="handleDragStart"
        @dragend="handleDragEnd"
      >
        <template v-if="!isInlineEditing">
          <button
            type="button"
            class="session-item"
            :class="{
              active,
              'session-item--top': topLevel,
              'session-item--selected': isSelected,
              'session-item--unread': mark === 'unread',
              [`session-item--dim-${rowDim}`]: rowDim > 0,
            }"
            :aria-current="active ? 'true' : undefined"
            :aria-pressed="isSelecting ? isSelected : undefined"
            :aria-expanded="hasChildren ? Boolean(childrenExpanded) : undefined"
            :title="rowTooltip"
            :data-testid="openOnMachine ? 'machine-session-row' : 'session-row'"
            @click="handleSelect"
            @dblclick="startRename"
            @keydown="handleRowKeydown"
          >
            <span
              v-if="hasChildren"
              class="session-caret"
              :class="{ 'session-caret--open': childrenExpanded }"
              :title="childrenExpanded ? 'Hide what it started' : 'Show what it started'"
              aria-hidden="true"
              data-testid="session-children-toggle"
              @click.stop="emit('toggleChildren')"
            >
              <ChevronRight />
            </span>
            <span
              v-else-if="topLevel"
              class="session-caret-slot"
              aria-hidden="true"
            />

            <span
              v-if="isSelecting"
              class="session-check"
              :class="{ 'session-check--on': isSelected }"
              aria-hidden="true"
            >
              <Check v-if="isSelected" />
            </span>
            <span
              v-else
              class="session-mark"
              :class="{ 'session-mark--cut': mark === 'cut' }"
              :data-mark="mark ?? undefined"
            >
              <StatusGlyph
                v-if="mark === 'live' || mark === 'failed'"
                :status="mark === 'failed' ? 'error' : session.sessionStatus"
                :activity="session.activityStatus"
                :label="rowStatus.description"
              />
              <MessageCircleQuestion
                v-else-if="mark === 'waiting'"
                class="session-mark__ask"
                role="img"
                :aria-label="rowStatus.description"
              />
              <span
                v-else-if="mark === 'cut'"
                class="session-mark__dot session-mark__dot--cut"
                role="img"
                :aria-label="rowStatus.description"
              />
              <span
                v-else-if="mark === 'unread'"
                class="session-mark__dot session-mark__dot--unread"
                role="img"
                aria-label="Finished while you were away"
                data-testid="session-unread-dot"
              />
            </span>

            <span class="session-copy">
              <span
                class="session-title"
                dir="auto"
              >{{ displayTitle }}</span>
            </span>

            <span
              class="session-slot"
              :data-slot="slot ?? undefined"
            >
              <span
                v-if="rollup && (slot === 'rollup-waiting' || slot === 'rollup-running' || slot === 'rollup-count')"
                class="session-rollup"
                :class="`session-rollup--${slot.slice(7)}`"
                data-testid="session-rollup"
              >
                <MessageCircleQuestion
                  v-if="slot === 'rollup-waiting'"
                  aria-hidden="true"
                />
                <StatusGlyph
                  v-else-if="slot === 'rollup-running'"
                  status="active"
                  :label="rollupLabel"
                  aria-hidden="true"
                />
                <span aria-hidden="true">{{ formatCount(slot === 'rollup-waiting' ? rollup.waitingCount : slot === 'rollup-running' ? rollup.liveCount : rollup.childCount) }}</span>
                <span class="sr-only">{{ rollupLabel }}</span>
              </span>
              <span
                v-else-if="slot === 'pr-attention' || slot === 'pr'"
                class="session-slot__pr"
                :class="{ 'session-slot__pr--attention': slot === 'pr-attention' }"
                :data-pr-state="prBadge?.state"
                data-testid="session-pr"
              >
                <GitPullRequest aria-hidden="true" />
                #{{ prBadge?.number }}
                <span class="sr-only">{{ prBadge?.description }}</span>
              </span>
              <span
                v-else-if="slot === 'progress' && progress"
                class="session-progress"
                :title="progressDescription"
                data-testid="session-progress"
              >
                <ProgressRing
                  :done="progress.done"
                  :total="progress.total"
                  :size="12"
                />
                <span
                  class="session-progress__count"
                  aria-hidden="true"
                >{{ progress.done }}/{{ progress.total }}</span>
                <span class="sr-only">{{ progressDescription }}</span>
              </span>
              <span
                v-else-if="slot === 'running'"
                class="session-rollup session-rollup--running"
                data-testid="session-running"
              >
                <StatusGlyph
                  status="active"
                  aria-hidden="true"
                />
                <span aria-hidden="true">{{ formatCount(runningCount ?? 0) }}</span>
                <span class="sr-only">{{ runningChipLabel }}</span>
              </span>
              <span
                v-else-if="slot === 'kind'"
                class="session-kind"
                data-testid="session-kind"
              >{{ kindLabel }}</span>
            </span>
          </button>
          <Button
            v-if="!isSelecting"
            variant="toolbar-icon"
            size="toolbar"
            class="session-more"
            :aria-label="`More actions for ${displayTitle}`"
            title="More"
            data-testid="session-row-more"
            @click.stop="openMenuFromButton"
          >
            <Ellipsis aria-hidden="true" />
          </Button>
          <Button
            v-if="canArchive && !isSelecting"
            variant="toolbar-icon"
            size="toolbar"
            class="session-archive"
            :aria-label="`Archive ${displayTitle}`"
            title="Archive"
            data-testid="session-row-archive"
            @click.stop="handleArchive"
          >
            <Archive aria-hidden="true" />
          </Button>
        </template>

        <div
          v-else
          class="session-item session-item--editing"
          :class="{ active, 'session-item--top': topLevel }"
        >
          <span
            v-if="topLevel"
            class="session-caret-slot"
            aria-hidden="true"
          />
          <span class="session-mark" />

          <span class="session-copy">
            <input
              ref="inlineTitle"
              v-model="renameDraft"
              type="text"
              spellcheck="false"
              aria-label="Session name"
              class="session-title session-title--editing"
              placeholder="Session name"
              @blur="handleRename(renameDraft)"
              @keydown="handleInlineRenameKeydown"
            >
          </span>
        </div>
      </div>
    </ContextMenuTrigger>

    <ContextMenuContent class="w-66">
      <template v-if="readOnly">
        <ContextMenuItem
          :hint="`Copies ${session.workspaceDirectory}. It's a folder on ${openOnMachine}, so it doesn't open here.`"
          data-testid="session-context-copy-path"
          @select="handleCopyPath"
        >
          <Copy class="size-3.5" />
          Copy path
        </ContextMenuItem>
        <ContextMenuItem
          :hint="`Copies ${sessionId}.`"
          @select="handleCopySessionId"
        >
          <Copy class="size-3.5" />
          Copy session ID
        </ContextMenuItem>
      </template>
      <template v-else>
        <!-- Change this session -->
        <ContextMenuItem
          :disabled="isAnyActionPending"
          @select="startRename"
        >
          <Pencil class="size-3.5" />
          Rename
          <ContextMenuShortcut>F2</ContextMenuShortcut>
        </ContextMenuItem>

        <ContextMenuItem
          :disabled="isAnyActionPending"
          data-testid="session-context-add-tag"
          @select="handleAddTag"
        >
          <Tag class="size-3.5" />
          Add tag…
        </ContextMenuItem>

        <ContextMenuItem
          v-if="canPin"
          :hint="pinned
            ? 'Puts it back in its project, newest first.'
            : 'Keeps it in Pinned, above your projects. Drag pinned sessions to put them in order.'"
          data-testid="session-context-pin"
          @select="handleTogglePin"
        >
          <PinOff
            v-if="pinned"
            class="size-3.5"
          />
          <Pin
            v-else
            class="size-3.5"
          />
          {{ pinned ? "Unpin" : "Pin to top" }}
        </ContextMenuItem>
        <template v-if="pinned">
          <ContextMenuItem
            :disabled="!canMovePinUp"
            hint="Or press Alt+↑ on the row."
            data-testid="session-context-pin-up"
            @select="handleMovePin(-1)"
          >
            <ArrowUp class="size-3.5" />
            Move up
            <ContextMenuShortcut>Alt+↑</ContextMenuShortcut>
          </ContextMenuItem>
          <ContextMenuItem
            :disabled="!canMovePinDown"
            hint="Or press Alt+↓ on the row."
            data-testid="session-context-pin-down"
            @select="handleMovePin(1)"
          >
            <ArrowDown class="size-3.5" />
            Move down
            <ContextMenuShortcut>Alt+↓</ContextMenuShortcut>
          </ContextMenuItem>
        </template>

        <ContextMenuItem
          v-if="canArchive"
          :disabled="isAnyActionPending"
          hint="Hides it from the list. You can undo it for a few seconds, then find it under Archived."
          data-testid="session-context-archive"
          @select="handleArchive"
        >
          <Archive class="size-3.5" />
          Archive
        </ContextMenuItem>

        <ContextMenuItem
          v-if="canRestore"
          :disabled="isAnyActionPending"
          hint="Puts it back in the list."
          data-testid="session-context-restore"
          @select="handleRestore"
        >
          <ArchiveRestore class="size-3.5" />
          Restore
        </ContextMenuItem>

        <!-- Start from it -->
        <template v-if="!isArchivedSession">
          <ContextMenuSeparator />

          <ContextMenuItem
            v-if="showFork"
            :disabled="isAnyActionPending || !canFork"
            :hint="FORK_HINT"
            data-testid="session-context-fork"
            @select="handleFork"
          >
            <GitFork class="size-3.5" />
            <!-- A row that's off can't be highlighted, so it says why on the row instead of in the footer. -->
            <span
              v-if="forkDisabledReason"
              class="flex min-w-0 flex-col"
            >
              <span>Fork</span>
              <span
                class="text-[0.82143rem] text-muted"
                data-testid="session-context-fork-note"
              >{{ forkDisabledReason }}</span>
            </span>
            <template v-else>
              Fork
            </template>
          </ContextMenuItem>

          <ContextMenuItem
            :disabled="isAnyActionPending"
            hint="Same folder and harness, an empty conversation."
            data-testid="session-context-new-in-folder"
            @select="handleNewSessionInFolder"
          >
            <Plus class="size-3.5" />
            New session in this folder
          </ContextMenuItem>
        </template>

        <!-- Reuse it: Automations and Workflows are the live machine's pages, so another machine's row leaves them out. -->
        <ContextMenuSeparator v-if="!onOtherMachine" />

        <ContextMenuItem
          v-if="!onOtherMachine"
          :disabled="isAnyActionPending"
          hint="Opens Automations with this session's first message and folder filled in."
          data-testid="session-repeat-on-schedule"
          @select="handleRepeatOnSchedule"
        >
          <Repeat class="size-3.5" />
          Repeat on a schedule…
        </ContextMenuItem>

        <ContextMenuItem
          v-if="canSaveAsWorkflow"
          :disabled="isAnyActionPending"
          :hint="DRAFT_COST_NOTE"
          data-testid="session-save-as-workflow"
          @select="handleSaveAsWorkflow"
        >
          <Sparkles class="size-3.5" />
          Save as workflow…
        </ContextMenuItem>

        <!-- Take it elsewhere -->
        <ContextMenuSeparator />

        <ContextMenuItem
          v-if="onOtherMachine"
          :hint="`Copies ${session.workspaceDirectory}. It's a folder on ${openOnMachine}, so it doesn't open here.`"
          data-testid="session-context-copy-path"
          @select="handleCopyPath"
        >
          <Copy class="size-3.5" />
          Copy path
        </ContextMenuItem>
        <OpenToolContextSubmenu
          v-else
          :directory="session.workspaceDirectory"
        />

        <ContextMenuSub>
          <ContextMenuSubTrigger
            :disabled="isAnyActionPending"
            :hint="currentProjectLabel ? `Now in ${currentProjectLabel}.` : undefined"
          >
            <FolderOpen class="size-3.5" />
            Move to project
          </ContextMenuSubTrigger>
          <ContextMenuSubContent class="w-52">
            <ContextMenuItem
              v-if="isProjectsLoading"
              disabled
            >
              Loading projects…
            </ContextMenuItem>
            <template v-else>
              <ContextMenuItem
                v-for="project in projectTargets"
                :key="project.id ?? 'ungrouped'"
                @select="handleMove(project.id)"
              >
                <span class="min-w-0 flex-1 truncate">{{ project.label }}</span>
                <Check
                  v-if="project.id === currentProjectId"
                  class="size-3.5 text-accent-text"
                  aria-label="Current project"
                />
              </ContextMenuItem>
            </template>
          </ContextMenuSubContent>
        </ContextMenuSub>

        <ContextMenuItem
          v-if="moveOutLabel"
          :disabled="isAnyActionPending"
          hint="Lists it on its own instead of under the session it came from."
          data-testid="session-context-move-out"
          @select="handleMoveOut"
        >
          <CornerLeftUp class="size-3.5" />
          <span class="truncate">{{ moveOutLabel }}</span>
        </ContextMenuItem>

        <ContextMenuItem
          v-if="moveBackLabel"
          :disabled="isAnyActionPending"
          hint="Lists it under the session it came from again."
          data-testid="session-context-move-back"
          @select="handleMoveBack"
        >
          <CornerDownRight class="size-3.5" />
          <span class="truncate">{{ moveBackLabel }}</span>
        </ContextMenuItem>

        <ContextMenuItem
          :disabled="isAnyActionPending"
          :hint="`Copies ${sessionId}.`"
          @select="handleCopySessionId"
        >
          <Copy class="size-3.5" />
          Copy session ID
        </ContextMenuItem>

        <ContextMenuItem
          :disabled="isAnyActionPending"
          hint="Deletes the files you attached to this session's prompts. Fleet asks first."
          data-testid="session-context-clear-attachments"
          @select="void handleClearAttachments()"
        >
          <Paperclip class="size-3.5" />
          Clear attachments…
        </ContextMenuItem>

        <template v-if="canDelete">
          <ContextMenuSeparator />

          <ContextMenuItem
            variant="destructive"
            :disabled="isAnyActionPending"
            hint="Deletes the session and its history. Fleet asks first; it can't be undone."
            @select="void handleDelete()"
          >
            <Trash2 class="size-3.5" />
            Delete permanently…
          </ContextMenuItem>
        </template>
      </template>

      <ContextMenuHint v-if="!readOnly">
        {{ menuFooter }}
      </ContextMenuHint>
    </ContextMenuContent>
  </ContextMenu>
</template>

<style scoped>
.session-item-shell {
  position: relative;
  width: 100%;
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 1px 0;
}

.session-item-shell--dragging {
  opacity: 0.4;
  pointer-events: none;
}

/* A row is 32px and says one thing: a mark, the title, and one slot only when something needs you. */
.session-item {
  width: 100%;
  min-width: 0;
  min-height: 32px;
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 0 8px 0 10px;
  cursor: pointer;
  border: 0;
  border-radius: calc(var(--radius-btn) - 2px);
  background: transparent;
  color: var(--text);
  text-align: left;
  transition: background var(--transition), color var(--transition);
}

.session-item--editing {
  cursor: default;
}

.session-item--selected,
.session-item--selected:hover {
  background: var(--accent-dim);
  color: var(--text);
}

.session-item--selected.active {
  background: var(--accent-dim);
  color: var(--text);
}

/* Picking rows swaps the status mark for a checkbox in the same slot. */
.session-check {
  display: grid;
  place-items: center;
  width: 14px;
  height: 14px;
  margin-inline: 1px;
  flex-shrink: 0;
  border: 1.5px solid color-mix(in srgb, var(--muted) 70%, transparent);
  border-radius: 4px;
}

.session-check--on {
  border-color: var(--accent);
  background: var(--accent);
  color: var(--primary-foreground);
}

.session-check svg {
  width: 10px;
  height: 10px;
  stroke-width: 3;
}

/* ⋯ takes the right-hand slot's place while the row is hovered or focused: the slot's width never changes.
   A row that can be archived also gets Archive, its quick action, on the right with ⋯ beside it, as a project
   heading has + with ⋯ beside it. */
.session-more,
.session-archive {
  position: absolute;
  top: 50%;
  right: 4px;
  /* Faded out, not removed from the layout, so the keyboard can Tab to it; hover and focus show it. */
  opacity: 0;
  pointer-events: none;
  transform: translateY(-50%);
}

.session-item-shell--archivable .session-more {
  right: 32px;
}

.session-more svg {
  width: 16px;
  height: 16px;
}

.session-archive svg {
  width: 15px;
  height: 15px;
}

.session-more:focus-visible,
.session-archive:focus-visible {
  opacity: 1;
  pointer-events: auto;
}

/* Tabbing to one of the two shows both, so the pair reads the same as on hover. */
.session-item-shell--archivable:has(.session-more:focus-visible) .session-archive,
.session-item-shell--archivable:has(.session-archive:focus-visible) .session-more {
  opacity: 1;
  pointer-events: auto;
}

@media (hover: hover) {
  .session-item-shell:hover .session-more,
  .session-item-shell:hover .session-archive {
    opacity: 1;
    pointer-events: auto;
  }

  .session-item-shell:hover .session-slot,
  .session-item-shell:has(.session-more:focus-visible) .session-slot,
  .session-item-shell:has(.session-archive:focus-visible) .session-slot {
    visibility: hidden;
  }
}

/* The two buttons reach past the slot, so the title fades out under ⋯ rather than running into it. Its length never
   changes, so nothing re-truncates on hover. */
.session-item-shell--archivable:hover .session-copy,
.session-item-shell--archivable:has(.session-more:focus-visible) .session-copy,
.session-item-shell--archivable:has(.session-archive:focus-visible) .session-copy {
  mask-image: linear-gradient(to right, #000 calc(100% - 32px), transparent calc(100% - 20px));
}

.session-item:hover {
  background: color-mix(in srgb, var(--text) 5%, transparent);
  color: var(--text);
}

/* A row at the top of its project leads with the fold caret, under the project's chevron, then its status mark. */
.session-item--top {
  padding-left: 6px;
}

.session-item--editing:hover {
  background: transparent;
}

.session-item.active {
  background: color-mix(in srgb, var(--text) 9%, transparent);
  font-weight: 500;
}

.session-item:focus-visible {
  outline: 2px solid var(--accent);
  outline-offset: -2px;
}

/* Quiet sessions fade back, gently: after a day without activity, and further after three. Hover, the open session
   and a picked row restore full contrast. Each theme sets how far (--row-dim-1/2 in main.css), so a title never
   drops below 4.5:1. */
.session-item--dim-1:where(:not(.session-item--selected)) {
  color: color-mix(in srgb, var(--text) var(--row-dim-1), transparent);
}

.session-item--dim-2:where(:not(.session-item--selected)) {
  color: color-mix(in srgb, var(--text) var(--row-dim-2), transparent);
}

/* The status mark: a fixed 16px slot on the left. Idle rows leave it empty so titles share one left edge. */
.session-mark {
  display: grid;
  place-items: center;
  width: 16px;
  height: 16px;
  flex-shrink: 0;
}

.session-mark__ask {
  width: 14px;
  height: 14px;
  color: var(--status-waiting);
}

.session-mark__dot {
  width: 7px;
  height: 7px;
  border-radius: 50%;
}

/* Finished while it wasn't the open session. */
.session-mark__dot--unread {
  background: var(--complete);
}

/* A Fleet restart or a limit stopped the turn, and nobody has carried on yet. */
.session-mark__dot--cut {
  background: var(--status-waiting);
}

.session-copy {
  flex: 1 1 auto;
  min-width: 0;
  display: flex;
  flex-direction: column;
}

.session-title {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  font-size: 0.92857rem;
  line-height: 1.43;
}

/* The one right-hand slot. It keeps room for ⋯ so a title never changes length on hover. */
.session-slot {
  flex-shrink: 0;
  min-width: 24px;
  display: inline-flex;
  align-items: center;
  justify-content: flex-end;
  gap: 4px;
  font-size: 0.85714rem;
  line-height: 1.3;
  font-variant-numeric: tabular-nums;
  white-space: nowrap;
}

.session-slot__pr {
  display: inline-flex;
  align-items: center;
  gap: 3px;
  color: color-mix(in srgb, var(--text) var(--row-meta), transparent);
}

/* A folded parent: what waits on you below it first, else what runs, else how many it started. */
.session-rollup {
  display: inline-flex;
  align-items: center;
  gap: 4px;
}

.session-rollup svg {
  width: 14px;
  height: 14px;
}

/* Same recipe as the rest of a row's text, so it keeps 4.5:1 in every theme (theme-contrast.test.ts). */
.session-rollup--waiting {
  color: color-mix(in srgb, var(--status-waiting) var(--row-waiting), var(--text));
}

.session-rollup--running {
  color: color-mix(in srgb, var(--running) var(--row-running), var(--text));
}

.session-rollup--count {
  color: color-mix(in srgb, var(--text) var(--row-meta), transparent);
}

.session-slot__pr svg {
  width: 12px;
  height: 12px;
}

/* A pull request that needs attention (failing checks, a conflict) speaks in the waiting colour. */
.session-slot__pr--attention {
  color: color-mix(in srgb, var(--status-waiting) var(--row-waiting), var(--text));
}

/* Under its parent: how the session came from it. */
.session-kind {
  /* Lineage stays quiet in every state (#573): the row's meta colour, which reads at 4.5:1 on all of them. */
  color: color-mix(in srgb, var(--text) var(--row-meta), transparent);
  font-size: 0.75rem;
  font-weight: 600;
  letter-spacing: 0.04em;
  text-transform: uppercase;
}

.session-caret {
  display: inline-grid;
  flex-shrink: 0;
  place-items: center;
  width: 14px;
  height: 14px;
  margin-right: -4px;
  border-radius: 4px;
  /* Lineage (lines, kind labels, this caret) is always muted, on hover too (decided 17 October 2026, #573). */
  color: var(--muted);
  /* It shows on hover or focus; a touch screen has no hover, so it stays. */
  opacity: 0;
  transition: opacity var(--transition);
}

.session-item:focus-visible .session-caret {
  opacity: 1;
}

@media (hover: hover) {
  .session-item:hover .session-caret {
    opacity: 1;
  }
}

@media (hover: none) {
  .session-caret {
    opacity: 1;
  }
}

/* A top-level row with nothing under it keeps the caret's place, so every title in a project lines up. */
.session-caret-slot {
  width: 14px;
  height: 14px;
  margin-right: -4px;
  flex-shrink: 0;
}

.session-caret svg {
  width: 14px;
  height: 14px;
  transition: transform var(--transition);
}

.session-caret--open svg {
  transform: rotate(90deg);
}

.session-progress {
  flex-shrink: 0;
  display: inline-flex;
  align-items: center;
  gap: 4px;
}

.session-progress__count {
  color: color-mix(in srgb, var(--text) var(--row-meta), transparent);
  font-variant-numeric: tabular-nums;
}

.session-title--editing {
  display: block;
  width: 100%;
  min-width: 0;
  padding: 0;
  border: 0;
  background: transparent;
  color: var(--text);
  font: inherit;
  line-height: 1.2;
  cursor: text;
  caret-color: var(--text);
  outline: none;
  appearance: none;
  box-shadow: none;
}

.session-title--editing::placeholder {
  color: color-mix(in srgb, var(--text) var(--row-meta), transparent);
}

.session-title--editing:focus {
  outline: none;
}
</style>
