<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, ref, useTemplateRef, watch } from "vue";
import { ArrowDown, ArrowUpRight, Bot, Bug, CornerDownRight, Puzzle, RotateCw, TerminalSquare, TriangleAlert, Workflow } from "lucide-vue-next";
import { useMachineTarget } from "@/lib/machine-target";
import { MCP_VIEWS_PREFERENCE_KEY, withoutMcpViews } from "@/lib/mcp-views";
import { usePreferencesStore } from "@/stores/preferences";
import { useRouter } from "@tanstack/vue-router";
import type { PeerSender } from "@/lib/session-messages";
import MessageBubble from "@/components/session/MessageBubble.vue";
import ReasoningBlock from "@/components/session/ReasoningBlock.vue";
import ShellCommandBlock from "@/components/session/ShellCommandBlock.vue";
import { mergeReadRuns } from "@/lib/merge-reads";
import TurnFoldRow from "@/components/session/TurnFoldRow.vue";
import { foldTurns, turnIdsOf, withFileStats } from "@/lib/turn-fold";
import ConversationFindBar from "@/components/session/ConversationFindBar.vue";
import { useConversationFind } from "@/composables/use-conversation-find";
import { COMPOSER_SELECTOR, type FindUnit } from "@/lib/conversation-find";
import { useFileStats, useTurnStats } from "@/composables/use-file-stats";
import CompactionDivider from "@/components/session/CompactionDivider.vue";
import { sessionRetry } from "@/lib/session-row-status";
import { turnStartedAt as startOfTurn } from "@/lib/running-work";
import { harnessCapabilities } from "@/composables/use-composer-actions";
import { useHarnesses } from "@/composables/use-harnesses";
import { workingOn } from "@/lib/working-on";
import WorkingIndicator from "@/components/session/WorkingIndicator.vue";
import ModDraftCards from "@/components/mods/review/ModDraftCards.vue";
import PagePickCard from "@/components/session/PagePickCard.vue";
import PermissionCard from "@/components/session/PermissionCard.vue";
import { openExportMarkdown } from "@/composables/use-export-markdown";
import { useSessionPermissions } from "@/composables/use-session-permissions";
import { useSessionStream } from "@/composables/use-session-stream";
import { useModels } from "@/composables/use-models";
import { useActivityMessages } from "@/composables/use-activity-messages";
import { useIncrementalMount } from "@/composables/use-incremental-mount";
import { useStreamScroll } from "@/composables/use-stream-scroll";
import { hasRenderableAssistantContent, messageBody } from "@/lib/activity-messages";
import { isStreamWorking } from "@/lib/domain-event-reducer";
import { useSidebarMobile } from "@/composables/use-sidebar-mobile";
import { clearSentPrompts, reconcileSentPrompts, useSendPrompt, useSentPrompts } from "@/composables/use-send-prompt";
import type { ToolCardItem } from "@/components/session/activity-stream-tool-card";
import { sessionCommands } from "@/lib/session-commands";
import { parseVisualPayload, type VisualPayload } from "@/lib/visual-payload";
import { diagLog } from "@/lib/message-diagnostics";
import { useSessionsStore } from "@/stores/sessions";
import { useMachinesStore } from "@/stores/machines";
import { dispatchSessionUpsert } from "@/lib/session-sync";
import { hasRenderedView, useCanvasesStore } from "@/stores/canvases";
import { useFileLinksStore } from "@/stores/file-links";
import { useGoToFileStore } from "@/stores/go-to-file";
import { focusServerCanvas } from "@/composables/use-server-canvases";
import { useAgentBrowser } from "@/composables/use-agent-browser";
import { useProblemReportStore } from "@/stores/problem-report";
import { messagesAfter } from "@/lib/side-conversation";
import { splitTurnErrorMessage } from "@/lib/turn-error";
import { limitTitle } from "@/lib/turn-retry";
import { scheduledRetryOf } from "@/composables/use-session-retry";
import { linkifyText } from "@/lib/linkify-text";
import TurnFailureRetry from "@/components/session/TurnFailureRetry.vue";
import SessionInterruptedCard from "@/components/session/SessionInterruptedCard.vue";
import ImproveSkillDialog from "@/components/skills/ImproveSkillDialog.vue";
import { improveTurn, type ImproveTurn } from "@/lib/skill-versions";
import { useBuiltInSkillsStore } from "@/stores/built-in-skills";
import { Spinner } from "@/components/ui/spinner";

const props = defineProps<{
  sessionId: string;
  /**
   * For a side conversation (`/btw`): the newest message it copied from its session. Only what came after it shows,
   * and older history isn't offered.
   */
  after?: string | null;
}>();

const machine = useMachineTarget();
const machines = useMachinesStore();
/** The session's machine's name while it isn't answering: the turn it was running can't be known to run on. */
const quietMachine = computed(() => (machines.isAnswering(machine.key)
  ? null
  : machine.connection?.name ?? machines.entries.find((entry) => entry.key === machine.key)?.name ?? "Its machine"));

const emit = defineEmits<{
  /** Whether a turn is running, and the newest reply's text: a side conversation's tab shows both while it's folded. */
  progress: [progress: { working: boolean; latestAnswer: string | null; latestAnswerId: string | null }];
}>();

const router = useRouter();
const sessionsStore = useSessionsStore();
const problemReport = useProblemReportStore();
const canvasesStore = useCanvasesStore();
const goToFile = useGoToFileStore();
const fileLinks = useFileLinksStore();
/** Fleet's built-in skills: a row that loaded one offers Improve. Loaded once, the first time a session shows. */
const builtInSkills = useBuiltInSkillsStore();
builtInSkills.ensureLoaded();
const { showRightPanel } = useSidebarMobile();

const selectedSession = computed(() => {
  return sessionsStore.sessionById(props.sessionId);
});

const stream = useSessionStream(computed(() => props.sessionId));
// The agent's browser steps, listed under the calls that took them.
useAgentBrowser(() => props.sessionId);
// What the agent asks to do that the session's permission level doesn't allow; each waits under the conversation.
const { asks: permissionAsks, answer: answerPermission } = useSessionPermissions(() => props.sessionId);
const { delegations, sessionStatus, isLoadingOlder, loadOlderFailed, isPartial, loadOlder } = stream;
const sessionMessages = computed(() => messagesAfter(stream.messages.value, props.after));
/** A side conversation's older messages are its session's, which it doesn't show. */
const hasMore = computed(() => stream.hasMore.value && sessionMessages.value.length === stream.messages.value.length);
// Names for the model ids the messages carry; the catalog belongs to the session on screen.
const { models } = useModels(() => props.sessionId);
const { sentPrompts } = useSentPrompts(props.sessionId);
const { canSend, retryPrompt } = useSendPrompt(props.sessionId);
// When a model provider's limit stopped the turn, Fleet tries again by itself (TurnFailureRetry says when); its own
// Try now stands in for Retry meanwhile.
const isRetryWaiting = computed(() => scheduledRetryOf(props.sessionId) !== null);

/** The prompt a failed turn was answering, which Retry sends again. */
const lastUserPrompt = computed<string | undefined>(() => {
  const lastUser = [...sessionMessages.value].reverse().find((message) => message.role === "user");
  const body = lastUser ? messageBody(lastUser).trim() : "";
  return body.length > 0 ? body : undefined;
});

// Opens Report a problem about this session, starting the description with what the card says.
function reportTurnFailure(turnError: { name?: string | null; message: string }): void {
  const summary = splitTurnErrorMessage(turnError.message).summary;
  void problemReport.show({
    from: "failure",
    sessionId: props.sessionId,
    description: `This turn stopped early: ${summary}\n\n`,
  });
}

function handleRetryTurn(): void {
  const prompt = lastUserPrompt.value;
  if (prompt) {
    retryPrompt(prompt);
  }
}
const streamRef = ref<HTMLElement | null>(null);
// Track the count of assistant messages with renderable content so we only
// clear optimistic prompts when a NEW assistant response appears — not when
// old assistant messages already exist from previous turns.
let lastRenderableAssistantCount = 0;

watch(
  sessionMessages,
  (nextMessages) => {
    if (selectedSession.value) {
      dispatchSessionUpsert({ ...selectedSession.value });
    }

    reconcileSentPrompts(props.sessionId, nextMessages);

    const renderableAssistantCount = nextMessages.filter(
      (message) => hasRenderableAssistantContent(message),
    ).length;

    if (sentPrompts.value.length === 0) {
      // Keep the baseline count updated even when there are no prompts,
      // so that when the user sends a new prompt we don't falsely detect
      // old assistant messages as "new".
      lastRenderableAssistantCount = renderableAssistantCount;
      return;
    }

    if (renderableAssistantCount > lastRenderableAssistantCount) {
      lastRenderableAssistantCount = renderableAssistantCount;

      // Only clear optimistic prompts if every delivered user message already
      // has its text content.  When messages arrive via SSE the envelope
      // (`message.updated`) can land before the parts (`message.part.updated`),
      // so a delivered user message may temporarily have empty parts.  Clearing
      // the optimistic prompt at that point leaves a blank bubble until the
      // part arrives.  `reconcileSentPrompts` (called above) already guards
      // against text-less user messages and will clear them on a subsequent
      // watch trigger once the parts arrive.
      const allUserMessagesHaveText = nextMessages
        .filter((m) => m.role === "user")
        .every((m) => m.parts.some((p) => p.type === "text" && p.text.trim().length > 0));

      // Also check that optimistic prompts with images have their file parts
      // delivered.  The image file part arrives via a separate
      // `message.part.updated` SSE event that can lag behind the text part.
      // Clearing the optimistic prompt before the file part arrives causes the
      // image to disappear until a page refresh.
      const allImagesDelivered = sentPrompts.value.every((prompt) => {
        if (prompt.images.length === 0) return true;
        const delivered = nextMessages.find((m) => m.messageId === prompt.id);
        if (!delivered) return true; // not yet delivered at all — text guard handles this
        const deliveredImageCount = delivered.parts.filter(
          (p) => p.type === "file" && p.mime.startsWith("image/"),
        ).length;
        return deliveredImageCount >= prompt.images.length;
      });

      if (allUserMessagesHaveText && allImagesDelivered) {
        diagLog("stream.clearPrompts", `new assistant content detected – all user messages have text and images, clearing optimistic prompts`, {
          sessionId: props.sessionId,
          sentPromptsCount: sentPrompts.value.length,
        });
        clearSentPrompts(props.sessionId);
      } else {
        diagLog("stream.clearPrompts", `new assistant content detected but some user messages lack text or images – deferring to reconciliation`, {
          sessionId: props.sessionId,
          sentPromptsCount: sentPrompts.value.length,
        });
      }
    }
  },
  { immediate: true },
);

const { messages, deliveredMessages } = useActivityMessages({
  sessionId: () => props.sessionId,
  sessionMessages,
  delegations,
  runningWork: stream.runningWork,
  sentPrompts,
  models,
  machine,
});

// Sending a prompt follows the reply from the bottom, wherever the view was left.
watch(() => sentPrompts.value.length, (count, before) => {
  if (count > before) pinToBottom();
});

// The header names the model that answers next. A session that was never given one explicitly has only
// the stream to go on, and the stream is open here — so it puts the last answer's model in the store.
const lastAssistantModelId = computed(() => {
  for (let index = sessionMessages.value.length - 1; index >= 0; index -= 1) {
    const message = sessionMessages.value[index];
    if (message.role === "assistant" && message.modelID) {
      return message.modelID;
    }
  }
  return undefined;
});

watch(
  [() => props.sessionId, lastAssistantModelId],
  ([sessionId, modelId]) => {
    if (modelId) {
      sessionsStore.patchSession(sessionId, { lastAssistantModelId: modelId });
    }
  },
  { immediate: true },
);

// --- Visual canvases ---
interface ConversationVisual {
  toolId: string;
  createdAt?: number;
  payload: VisualPayload;
}

// Every diagram or document the agent renders is listed in the canvas picker.
// One that arrives while this conversation is open also opens as a canvas tab;
// history loaded later (or on first render) never opens tabs on its own.
const mountedAt = Date.now();
const LIVE_TOLERANCE_MS = 5_000;
const autoOpenedToolIds = new Set<string>();

const toolVisuals = new WeakMap<ToolCardItem, VisualPayload | null>();

function toolVisual(tool: ToolCardItem): VisualPayload | null {
  let payload = toolVisuals.get(tool);
  if (payload === undefined) {
    payload = tool.output ? parseVisualPayload(tool.output) : null;
    toolVisuals.set(tool, payload);
  }
  return payload;
}

const conversationVisuals = computed<ConversationVisual[]>((previous) => {
  const next = deliveredMessages.value.flatMap((message) =>
    (message.tools ?? []).flatMap((tool) => {
      const payload = toolVisual(tool);
      return payload ? [{ toolId: tool.id, createdAt: message.createdAt, payload }] : [];
    }),
  );
  // Unchanged unless a visual came or went, so the watcher below runs only then.
  const unchanged = previous
    && previous.length === next.length
    && previous.every((visual, index) => visual.toolId === next[index].toolId && visual.payload === next[index].payload);
  return unchanged ? previous : next;
});

watch(
  conversationVisuals,
  (visuals) => {
    canvasesStore.setKnownVisuals(props.sessionId, visuals.map((visual) => visual.payload));

    for (const visual of visuals) {
      if (autoOpenedToolIds.has(visual.toolId)) continue;
      autoOpenedToolIds.add(visual.toolId);

      const isLive = (visual.createdAt ?? 0) >= mountedAt - LIVE_TOLERANCE_MS;
      if (isLive) {
        canvasesStore.openVisual(props.sessionId, visual.payload);
      }
    }
  },
  { immediate: true },
);

const isStreaming = computed(() => isStreamWorking(sessionStatus.value));
// Paths a message named that weren't files are asked about again when a turn ends: the agent may have made them.
// The turn you watched run stays as you saw it until you send the next prompt; a reload or another session folds it.
const watchedLastTurn = ref(false);
watch(() => props.sessionId, () => { watchedLastTurn.value = false; });
watch(isStreaming, (working) => {
  if (working) watchedLastTurn.value = true;
  if (!working) fileLinks.forgetMissing(props.sessionId);
});

/** The thinking block the model is writing right now: the last part of the newest message, while the turn runs. */
const liveReasoningPartId = computed<string | null>(() => {
  if (!isStreaming.value) return null;
  const last = sessionMessages.value.at(-1);
  if (last?.role !== "assistant") return null;
  const part = last.parts.at(-1);
  return part?.type === "reasoning" ? part.partId : null;
});

const latestAnswerMessage = computed<{ id: string; text: string } | null>(() => {
  for (let index = sessionMessages.value.length - 1; index >= 0; index -= 1) {
    const message = sessionMessages.value[index];
    if (message.role !== "assistant") continue;
    const body = messageBody(message).trim();
    if (body) return { id: message.messageId, text: body };
  }
  return null;
});
const latestAnswer = computed(() => latestAnswerMessage.value?.text ?? null);
const latestAnswerId = computed(() => latestAnswerMessage.value?.id ?? null);

// Once its snapshot has loaded: before that (the stream starts out empty and not loading), no answer isn't news.
let snapshotLoading = false;
watch(
  [isStreaming, latestAnswer, latestAnswerId, () => stream.isLoading.value],
  ([working, answer, answerId, loading]) => {
    if (loading) {
      snapshotLoading = true;
    } else if (snapshotLoading) {
      emit("progress", { working, latestAnswer: answer, latestAnswerId: answerId });
    }
  },
  { immediate: true },
);
// The turn is stopped on a question, a sub-agent's or its own: the header and the session row say so, and so
// does the line that otherwise says Working.
const isWaitingForInput = computed(() =>
  sessionStatus.value === "waiting_input" || selectedSession.value?.activityStatus === "waiting_input");
// The turn's clock starts at your last prompt.
// Waiting out a failed model call, as the activity_status push says, for every harness that reports it.
const sessionRetrying = computed(() => {
  const item = sessionsStore.sessionById(props.sessionId);
  return item?.activityStatus === "retry" ? sessionRetry(item) : null;
});
const turnStartedAt = computed(() => startOfTurn(messages.value));
const { harnesses } = useHarnesses();
const capabilities = computed(() => harnessCapabilities(selectedSession.value?.harnessType, harnesses.value));
const workingOnTool = computed(() => workingOn(sessionMessages.value, capabilities.value.steerDelivery));

// Reads the agent made in separate steps, with nothing between them, are one row.
const mergedMessages = computed(() => mergeReadRuns(messages.value));

// Every finished turn folds into one line (the running one stays open); the turns you opened show their rows again.
const openTurns = ref<ReadonlySet<string>>(new Set());
function toggleTurn(turnId: string): void {
  const next = new Set(openTurns.value);
  if (!next.delete(turnId)) next.add(turnId);
  openTurns.value = next;
}
// A call that wrote a whole file knows only the new contents; the file's real change is the session's diff, the same
// numbers the Changes panel shows.
// Read once a call has written a whole file, and again as each turn ends (the session's changes have moved on).
const hasWholeFileWrite = computed(() => mergedMessages.value.some((message) => message.tools?.some((tool) => tool.diffFromContent)));
const fileStats = useFileStats({
  sessionId: () => props.sessionId,
  wanted: () => hasWholeFileWrite.value && !isStreaming.value,
  refreshOn: () => isStreaming.value,
});
// What each turn changed is kept by the server as the turn ends: read again as turns start and end.
const turnStats = useTurnStats({
  sessionId: () => props.sessionId,
  wanted: () => hasWholeFileWrite.value,
  refreshOn: () => isStreaming.value,
});
// Views from MCP tools are a Labs switch: off, a call's view is as if it weren't there.
const viewPreferences = usePreferencesStore(machine);
const viewsOn = computed(() => viewPreferences.get(MCP_VIEWS_PREFERENCE_KEY, "false") === "true");
const viewedMessages = computed(() => (viewsOn.value ? mergedMessages.value : withoutMcpViews(mergedMessages.value)));
const foldedMessages = computed(() => foldTurns(withFileStats(viewedMessages.value, fileStats.value, selectedSession.value?.workspaceDirectory, turnStats.value), {
  running: isStreaming.value,
  keepLast: watchedLastTurn.value,
  directory: selectedSession.value?.workspaceDirectory,
  open: openTurns.value,
}));

const { mounted: mountedMessages, unmountedOlder, mountAll: mountAllMessages } = useIncrementalMount(
  foldedMessages,
  () => props.sessionId,
);

const {
  showJumpToLatest,
  highlightedMessageId,
  updatePinnedState,
  handleWheel,
  handleKeydown,
  noteUserIntent,
  pinToBottom,
  handleLoadOlder,
  handleJumpToLatest,
  scrollToBottom,
  scrollToTop,
  showMessage,
} = useStreamScroll({
  streamRef,
  sessionId: () => props.sessionId,
  messageCount: () => messages.value.length,
  hasMore: () => hasMore.value,
  isLoadingOlder: () => isLoadingOlder.value,
  loadOlder,
  unmountedOlder: () => unmountedOlder.value,
  mountAll: mountAllMessages,
});

// Find in this conversation (Ctrl/⌘F): searches the messages' data, so folded turns and unloaded rows count too.
const shellRef = useTemplateRef<HTMLElement>("shell");
const findBar = useTemplateRef<InstanceType<typeof ConversationFindBar>>("findBar");
const findUnits = computed<FindUnit[]>(() => {
  const turnIds = turnIdsOf(mergedMessages.value);
  return mergedMessages.value.map((message) => ({
    id: message.id,
    turnId: turnIds.get(message.id) ?? null,
    text: message.body,
    toolText: (message.tools ?? []).flatMap((tool) => (tool.output ? [tool.output] : [])),
  }));
});
const find = useConversationFind({
  units: findUnits,
  hasMore: () => hasMore.value,
  isLoadingOlder: () => isLoadingOlder.value,
  loadOlderFailed: () => loadOlderFailed.value,
  loadOlder,
  root: shellRef,
  // A side conversation (it has `after`) never takes the key from the conversation it sits beside.
  enabled: () => props.after === undefined,
  focusField: () => {
    findBar.value?.field?.focus();
    findBar.value?.field?.select();
  },
  focusComposer: () => document.querySelector<HTMLElement>(COMPOSER_SELECTOR)?.focus(),
  elementOf: (id) => streamRef.value?.querySelector(`[data-message-id="${CSS.escape(id)}"]`) ?? null,
  reveal: (hit) => {
    // A hit in a folded turn opens the turn, and it stays open after the bar closes.
    if (hit.turnId && !openTurns.value.has(hit.turnId)) toggleTurn(hit.turnId);
    showMessage(hit.unitId);
  },
  scrollTo: (range) => {
    const element = range.startContainer.parentElement;
    element?.scrollIntoView({ block: "center", behavior: "instant" });
  },
});

/** An agent message that is only thinking and calls: its rows sit close together, not 20px apart like paragraphs. */
function isRowsOnly(message: { role: string; body: string; images: unknown[]; questionParts?: unknown[]; turnError?: unknown }): boolean {
  return message.role === "assistant" && message.body.trim().length === 0 && message.images.length === 0
    && (message.questionParts?.length ?? 0) === 0 && !message.turnError;
}

/** A session chip in a message of yours: opens the session it names. */
function openReferencedSession(sessionId: string): void {
  void router.navigate({ to: "/sessions/$id", params: { id: sessionId }, search: { instanceId: undefined, parentSessionId: undefined } });
}

/** A file a message names opens in a tab beside the conversation; opened at a line, the editor takes the keyboard there. */
function openReferencedFile(path: string, line: number | undefined, keep: boolean): void {
  if (line) goToFile.focusOnOpen = { sessionId: props.sessionId, path, line };
  // The line is in the source, so Markdown and HTML show their source rather than the rendered page.
  canvasesStore.openFile(props.sessionId, path, { keep, view: line && hasRenderedView(path) ? "edit" : undefined });
  showRightPanel();
}

/**
 * The machine a sender is on, as this page knows it: this session's for a sender on the same machine, its key for one
 * in the machine list, null for one that isn't listed here (the chip then names it but doesn't open it).
 */
function peerMachineKey(peer: PeerSender): string | null {
  return peer.machineId ? machines.keyOfMachine(peer.machineId) : machine.key;
}

function handlePeerLinkClick(event: MouseEvent, peer: PeerSender): void {
  // A modified click opens the sender elsewhere, as a link would.
  if (event.metaKey || event.ctrlKey || event.shiftKey || event.button !== 0) return;
  event.preventDefault();
  const key = peerMachineKey(peer);
  if (key === null) return;
  // Another machine's sender opens as the sidebar opens its sessions: in place.
  if (key !== machines.liveKey) machines.rememberSessions(key, [peer.sessionId]);
  void router.navigate({ to: "/sessions/$id", params: { id: peer.sessionId }, search: { instanceId: undefined, parentSessionId: undefined } });
}

function handleCopySessionIdCommand(): void {
  void navigator.clipboard?.writeText(props.sessionId).catch(() => {});
}

function handleFocusPromptCommand(): void {
  const promptInput = document.querySelector('[data-testid="prompt-input"]');

  if (promptInput instanceof HTMLTextAreaElement || promptInput instanceof HTMLInputElement) {
    promptInput.focus();
  }
}

function handleExportConversationCommand(): void {
  openExportMarkdown(props.sessionId);
}

function handleExportRawMessagesCommand(): void {
  const title = (selectedSession.value?.session.title ?? props.sessionId)
    .replace(/[^a-z0-9-_]+/gi, "-")
    .replace(/^-+|-+$/g, "");
  const payload = {
    sessionId: props.sessionId,
    title: selectedSession.value?.session.title ?? props.sessionId,
    exportedAt: new Date().toISOString(),
    messages: sessionMessages.value,
  };
  const blob = new Blob([JSON.stringify(payload, null, 2)], { type: "application/json" });
  const url = URL.createObjectURL(blob);
  const anchor = document.createElement("a");

  anchor.href = url;
  anchor.download = `${title || props.sessionId}-conversation.json`;
  document.body.append(anchor);
  anchor.click();
  anchor.remove();
  URL.revokeObjectURL(url);
}

function handleShowMessageCommand(detail: { messageId?: string; toolCallId?: string }): void {
  const toolCallId = detail.toolCallId;
  const messageId = (toolCallId
    ? stream.messages.value.find((message) => message.parts.some((part) => part.type === "tool" && part.callId === toolCallId))?.messageId
    : undefined) ?? detail.messageId;

  if (!messageId) {
    return;
  }

  // A message inside a folded turn is only there once the turn is open.
  const turnId = turnIdsOf(mergedMessages.value).get(messageId);
  if (turnId && !openTurns.value.has(turnId)) toggleTurn(turnId);

  void nextTick(() => showMessage(messageId));
}

let stopCommands: (() => void) | undefined;

onMounted(() => {
  // This conversation answers the session commands for its session for as long as it is mounted.
  stopCommands = watch(
    () => props.sessionId,
    (sessionId, _previous, onCleanup) => {
      onCleanup(sessionCommands.contribute(`conversation:${sessionId}`, [{
        sessionId,
        handlers: {
          "scroll-top": scrollToTop,
          "scroll-bottom": scrollToBottom,
          "show-message": handleShowMessageCommand,
          "focus-prompt": handleFocusPromptCommand,
          "copy-session-id": handleCopySessionIdCommand,
          "export-conversation": handleExportConversationCommand,
          "export-raw-messages": handleExportRawMessagesCommand,
        },
      }]));
    },
    { immediate: true },
  );
});

onUnmounted(() => {
  stopCommands?.();
  stopCommands = undefined;
});

function handleExpandVisual(payload: VisualPayload): void {
  canvasesStore.openVisual(props.sessionId, payload);
  showRightPanel();
}

function handleShowCanvas(canvasId: string): void {
  void focusServerCanvas(machine, props.sessionId, canvasId);
  showRightPanel();
}

/** The skill Improve is open for, and the turn it was used in. */
const improving = ref<{ skill: string; turn: ImproveTurn } | null>(null);

/** A stable handler, so bubbles don't re-render for a new function: the row's id finds its message. */
function handleImproveSkill(skill: string, toolId: string): void {
  const message = messages.value.find((candidate) => candidate.tools?.some((tool) => tool.id === toolId));
  improving.value = { skill, turn: message ? improveTurn(messages.value, message.id) : { exchange: "", toolCalls: "" } };
}
</script>

<template>
  <div
    ref="shell"
    class="activity-stream-shell"
  >
    <ConversationFindBar
      v-if="find.isOpen.value"
      ref="findBar"
      v-model:query="find.query.value"
      v-model:scope="find.scope.value"
      :total="find.hits.value.length"
      :current="find.current.value"
      :searching-older="find.searchingOlder.value"
      :older-failed="find.olderFailed.value"
      @retry-older="find.retryOlder"
      @step="find.step"
      @close="find.close"
      @stop-older="find.stopSearchingOlder"
    />
    <section
      ref="streamRef"
      class="activity-stream"
      aria-label="Activity stream"
      data-testid="activity-stream"
      @scroll.passive="updatePinnedState"
      @wheel.passive="handleWheel"
      @touchmove.passive="noteUserIntent"
      @pointerdown.self="noteUserIntent"
      @keydown="handleKeydown"
    >
      <!-- Partial snapshot indicator -->
      <div
        v-if="isPartial"
        class="partial-snapshot-banner"
        role="status"
        aria-live="polite"
      >
        <span class="partial-snapshot-icon">⚠️</span>
        <span>Connection to live session is temporarily unavailable. Showing cached data.</span>
      </div>

      <!-- Load older messages indicator -->
      <div
        v-if="isLoadingOlder"
        class="load-older-indicator"
      >
        <Spinner
          size="sm"
          class="text-accent-text"
        />
        Loading older messages…
      </div>
      <button
        v-else-if="hasMore"
        type="button"
        class="load-older-button"
        @click="handleLoadOlder"
      >
        <template v-if="loadOlderFailed">
          Couldn't load older messages · Try again
        </template>
        <template v-else>
          Load older messages
        </template>
      </button>

      <div
        v-for="message in mountedMessages"
        :key="message.id"
        class="activity-message"
        :data-message-id="message.id"
        :class="[
          `activity-message--${message.role}`,
          `activity-message--${message.clusterPosition}`,
          { 'activity-message--shown': highlightedMessageId === message.id, 'activity-message--rows': isRowsOnly(message) },
        ]"
      >
        <TurnFoldRow
          v-if="message.fold"
          :turn="message.fold"
          :open="openTurns.has(message.fold.id)"
          @toggle="toggleTurn(message.fold.id)"
        />
        <ReasoningBlock
          v-for="reasoning in message.reasoningParts ?? []"
          :key="reasoning.partId"
          :text="reasoning.text"
          :summary="reasoning.summary"
          :created-at="message.createdAt"
          :live="reasoning.partId === liveReasoningPartId"
        />
        <div
          v-if="message.background"
          class="background-note"
          :class="`background-note--${message.background.state}`"
          data-testid="background-note"
        >
          <component
            :is="message.background.kind === 'subagent' ? Bot : TerminalSquare"
            class="background-note__icon"
            aria-hidden="true"
          />
          <span class="background-note__label">{{ message.background.kind === "subagent" ? "Background helper" : "Background command" }}</span>
          <span class="background-note__task">{{ message.background.label }}</span>
          <span class="background-note__state">{{ message.background.state === "cancelled" ? "stopped" : message.background.state }}</span>
        </div>
        <span
          v-if="message.workflowStep"
          class="peer-from"
          data-testid="workflow-step-prompt"
        >
          <Workflow
            class="peer-from__icon"
            aria-hidden="true"
          />
          <span class="peer-from__title">{{ message.workflowStep }}</span>
        </span>
        <span
          v-if="message.mod"
          class="peer-from"
          data-testid="mod-mark"
          :title="message.mod.kind === 'sent' ? (message.mod.name.startsWith('Fleet') ? 'Fleet sent this message, not you.' : 'A mod sent this message, not you.') : 'A mod reworded what you typed before it was sent.'"
        >
          <Puzzle
            class="peer-from__icon"
            aria-hidden="true"
          />
          <span class="peer-from__title">{{ message.mod.kind === "sent" ? "Sent by" : "Rewritten by" }} {{ message.mod.name }}</span>
        </span>
        <span
          v-if="message.steered"
          class="peer-from"
          data-testid="steered-prompt"
          title="You sent this while the agent was working. It read it at its next step, without waiting for the turn to end."
        >
          <CornerDownRight
            class="peer-from__icon"
            aria-hidden="true"
          />
          <span class="peer-from__title">Sent mid-turn</span>
        </span>
        <component
          :is="peerMachineKey(message.peer) === null ? 'span' : 'a'"
          v-if="message.peer"
          class="peer-from"
          :class="{ 'peer-from--failed': message.peerOutcome === 'failed' }"
          :href="peerMachineKey(message.peer) === null ? undefined : `/sessions/${encodeURIComponent(message.peer.sessionId)}`"
          :title="message.peer.machineName ? `A session on ${message.peer.machineName}` : undefined"
          data-testid="peer-from"
          @click="handlePeerLinkClick($event, message.peer)"
        >
          <Bot
            class="peer-from__icon"
            aria-hidden="true"
          />
          <span
            v-if="!message.peerOutcome"
            class="peer-from__label"
          >From</span>
          <span class="peer-from__title">{{ message.peer.title }}</span>
          <span
            v-if="message.peer.machineName"
            class="peer-from__machine"
            data-testid="peer-from-machine"
          >· {{ message.peer.machineName }}</span>
          <span
            v-if="message.peerOutcome"
            class="peer-from__label peer-from__outcome"
          >{{ message.peerOutcome }}</span>
          <ArrowUpRight
            v-if="peerMachineKey(message.peer) !== null"
            class="peer-from__icon"
            aria-hidden="true"
          />
        </component>
        <ShellCommandBlock
          v-if="message.shell"
          :command="message.shell"
        />
        <CompactionDivider
          v-else-if="message.compaction"
          :compaction="message.compaction"
        />
        <MessageBubble
          v-else-if="!message.foldOnly"
          :author="message.author"
          :model-name="message.modelName"
          :role="message.role === 'user' ? 'user' : 'assistant'"
          :created-at="message.createdAt"
          :body="message.body"
          :images="message.images"
          :tools="message.tools"
          :question-parts="message.questionParts"
          :session-id="props.sessionId"
          :show-identity="message.showIdentity"
          :cluster-position="message.clusterPosition"
          :command="message.command"
          :session-references="message.sessionReferences"
          :streaming="isStreaming && message.id === mountedMessages.at(-1)?.id"
          @open-session="openReferencedSession"
          @open-file="openReferencedFile"
          @expand-visual="handleExpandVisual"
          @show-canvas="handleShowCanvas"
          @improve-skill="handleImproveSkill"
        />
        <div
          v-if="message.turnError"
          class="turn-failure"
          :class="{ 'turn-failure--limit': limitTitle(message.turnError.kind) }"
          data-testid="turn-failure"
        >
          <div class="turn-failure__head">
            <TriangleAlert
              class="turn-failure__icon"
              aria-hidden="true"
            />
            <span class="turn-failure__title">{{ limitTitle(message.turnError.kind) ?? "This turn stopped early" }}</span>
          </div>
          <!-- eslint-disable-next-line vue/no-v-html -->
          <p
            class="turn-failure__message"
            v-html="linkifyText(splitTurnErrorMessage(message.turnError.message).summary)"
          />
          <details
            v-if="splitTurnErrorMessage(message.turnError.message).details"
            class="turn-failure__details"
          >
            <summary>Details</summary>
            <pre>{{ splitTurnErrorMessage(message.turnError.message).details }}</pre>
          </details>
          <TurnFailureRetry
            v-if="message.turnError.kind && message.id === messages.at(-1)?.id"
            :session-id="sessionId"
          />
          <div class="turn-failure__foot">
            <!-- OpenCode names errors it can't classify "UnknownError", which tells the reader nothing. -->
            <span class="turn-failure__name">{{ message.turnError.name === "UnknownError" ? "" : message.turnError.name }}</span>
            <span class="turn-failure__actions">
              <button
                class="turn-failure__retry"
                type="button"
                data-testid="turn-failure-report"
                @click="reportTurnFailure(message.turnError)"
              >
                <Bug
                  class="turn-failure__retry-icon"
                  aria-hidden="true"
                />
                Report this
              </button>
              <!-- Only the latest failure: Retry sends the last prompt again, which an earlier failure didn't answer. -->
              <button
                v-if="lastUserPrompt && message.id === messages.at(-1)?.id && !isRetryWaiting"
                class="turn-failure__retry"
                type="button"
                data-testid="turn-failure-retry"
                :disabled="!canSend"
                @click="handleRetryTurn"
              >
                <RotateCw
                  class="turn-failure__retry-icon"
                  aria-hidden="true"
                />
                Try again
              </button>
            </span>
          </div>
        </div>
        <div
          v-if="message.optimisticStatus === 'needs_retry'"
          class="optimistic-retry"
          :class="`optimistic-retry--${message.role}`"
        >
          Not confirmed yet. Retry from the composer if this did not send.
        </div>
      </div>

      <PermissionCard
        v-for="ask in permissionAsks"
        :key="ask.id"
        class="activity-permission"
        :ask="ask"
        :on-answer="(reply, message) => answerPermission(ask, reply, message)"
      />

      <!-- The agent waits for a pick on a page it showed. -->
      <PagePickCard
        v-if="!props.after"
        class="activity-permission"
        :session-id="props.sessionId"
        @open="handleShowCanvas"
      />

      <!-- Drafts the agent wrote here, as its latest output; a side conversation has none of its own. -->
      <ModDraftCards
        v-if="!props.after"
        class="activity-mod-drafts"
        :session-id="props.sessionId"
      />

      <!-- A Fleet restart cut the turn off -->
      <SessionInterruptedCard :session-id="props.sessionId" />

      <!-- Streaming indicator -->
      <div
        v-if="isStreaming"
        class="streaming-indicator"
      >
        <WorkingIndicator
          :since="turnStartedAt"
          :work="workingOnTool"
          :waiting="isWaitingForInput"
          :retry="sessionRetrying"
          :not-answering="quietMachine"
        />
      </div>
    </section>
    <!-- Its own lane above the composer, so no text is ever under it. -->
    <div
      v-if="showJumpToLatest"
      class="jump-to-latest-lane"
    >
      <button
        type="button"
        class="jump-to-latest"
        @click="handleJumpToLatest"
      >
        <ArrowDown
          :size="12"
          aria-hidden="true"
        />
        Jump to latest
      </button>
    </div>

    <ImproveSkillDialog
      v-if="improving"
      :name="improving.skill"
      :session-id="props.sessionId"
      :turn="improving.turn"
      :open="improving !== null"
      @update:open="(value) => { if (!value) improving = null }"
    />
  </div>
</template>

<style scoped>
/* A round brought forward from the Turns canvas is marked just long enough to find it. */
.activity-message--shown {
  border-radius: var(--radius-card);
  outline: 2px solid color-mix(in srgb, var(--accent) 60%, transparent);
  outline-offset: 4px;
  transition: outline-color 400ms ease-out;
}

@media (prefers-reduced-motion: reduce) {
  .activity-message--shown {
    transition: none;
  }
}

.activity-stream-shell {
  position: relative;
  display: flex;
  flex-direction: column;
  flex: 1;
  min-height: 0;
  overflow: hidden;
}

.activity-stream {
  --activity-bubble-width: 100%;
  flex: 1;
  display: flex;
  flex-direction: column;
  min-height: 0;
  overflow-y: auto;
  padding: 24px 32px 12px;
  scrollbar-width: thin;
  scrollbar-color: var(--muted) transparent;
}

.jump-to-latest-lane {
  display: flex;
  flex: none;
  justify-content: center;
  padding: 6px 0 4px;
}

.jump-to-latest {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  padding: 5px 10px;
  border: 1px solid var(--border);
  border-radius: 999px;
  background: var(--card-bg);
  color: var(--muted);
  font-size: 12px;
  line-height: 1;
  cursor: pointer;
  transition: border-color var(--transition), color var(--transition);
}

.jump-to-latest:hover {
  color: var(--text);
  border-color: color-mix(in srgb, var(--accent) 55%, var(--border));
}

.load-older-indicator,
.load-older-button {
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 8px;
  padding: 8px 0;
  color: var(--muted);
  font-size: 13px;
}

.load-older-button {
  border: none;
  background: none;
  cursor: pointer;
  opacity: 0.7;
  transition: opacity var(--transition);
}

.load-older-button:hover {
  opacity: 1;
  color: var(--text);
}

.partial-snapshot-banner {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 12px 16px;
  margin-bottom: 16px;
  background: color-mix(in srgb, var(--idle) 10%, transparent);
  border: 1px solid color-mix(in srgb, var(--idle) 30%, transparent);
  border-radius: var(--radius-card);
  color: var(--idle-text);
  font-size: 13px;
  line-height: 1.4;
}

.partial-snapshot-icon {
  font-size: 1rem;
  flex-shrink: 0;
}

.turn-failure {
  width: var(--activity-bubble-width);
  margin: 4px 0 10px;
  padding: 10px 12px;
  border: 1px solid color-mix(in srgb, var(--error) 35%, var(--border));
  border-radius: var(--radius-card);
  background: color-mix(in srgb, var(--error) 7%, var(--card-bg));
  align-self: flex-start;
}

/* A limit passes by itself: it reads as a wait, not a fault. */
.turn-failure--limit {
  border-color: color-mix(in srgb, var(--status-waiting) 35%, var(--border));
  background: color-mix(in srgb, var(--status-waiting) 6%, var(--card-bg));
}

.turn-failure--limit .turn-failure__icon {
  color: var(--status-waiting);
}

.turn-failure__head {
  display: flex;
  align-items: center;
  gap: 6px;
}

.turn-failure__icon {
  width: 14px;
  height: 14px;
  flex: none;
  color: var(--error);
}

.turn-failure__title {
  color: var(--text);
  font-size: 13px;
  font-weight: 600;
}

.turn-failure__message {
  margin: 6px 0 0;
  color: var(--text);
  font-size: 13px;
  line-height: 1.45;
  overflow-wrap: anywhere;
}

.turn-failure__message :deep(a) {
  color: var(--accent-text);
  text-decoration: underline;
  text-underline-offset: 2px;
}

.turn-failure__details {
  margin-top: 6px;
  color: var(--muted);
  font-size: 12px;
}

.turn-failure__details summary {
  width: fit-content;
  cursor: pointer;
}

.turn-failure__details summary:hover {
  color: var(--text);
}

.turn-failure__details pre {
  max-height: 180px;
  margin: 6px 0 0;
  overflow: auto;
  font-family: var(--font-mono, ui-monospace, monospace);
  font-size: 11px;
  line-height: 1.5;
  white-space: pre-wrap;
  overflow-wrap: anywhere;
}

.turn-failure__foot {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  margin-top: 8px;
}

.turn-failure__actions {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  margin-left: auto;
}

.turn-failure__name {
  color: var(--muted);
  font-size: 11px;
  font-family: var(--font-mono, ui-monospace, monospace);
}

.turn-failure__retry {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  padding: 4px 10px;
  border: 1px solid var(--border);
  border-radius: 999px;
  background: var(--panel-bg);
  color: var(--text);
  font-size: 12px;
  cursor: pointer;
  transition: var(--transition);
}

.turn-failure__retry:hover:not(:disabled) {
  border-color: var(--accent);
  color: var(--accent-text);
}

.turn-failure__retry:disabled {
  opacity: 0.5;
  cursor: not-allowed;
}

.turn-failure__retry-icon {
  width: 12px;
  height: 12px;
}

.optimistic-retry {
  width: var(--activity-bubble-width);
  margin: 4px 0 8px;
  color: var(--idle-text);
  font-size: 12px;
}

.optimistic-retry--user {
  align-self: flex-end;
  text-align: right;
}

.optimistic-retry--assistant {
  align-self: flex-start;
}

/* One centred reading column; space between turns instead of divider lines. */
.activity-message {
  display: flex;
  flex-direction: column;
  width: 100%;
  max-width: 760px;
  gap: 0;
  margin: 0 auto 20px;
  /* A skipped message's content no longer holds it open, so it mustn't shrink: the stream is a flex column and
     would squash every off-screen message to nothing. */
  flex-shrink: 0;
  /* Every message keeps this, hovered or not: a message without `auto` forgets its last height, and one the pointer
     had just left dropped to 320px while off screen. Scroll anchoring then moved the conversation by the difference,
     the pinned view lost the bottom, and wheeling down jumped back. */
  contain-intrinsic-size: auto 320px;
}

/* Off-screen messages skip layout and paint, so resizing and scrolling a long conversation only lays out what
   shows. The containment this brings clips at the message's edge, and the model pill (with its shadow) hangs up
   to 46px below it, so the clip is let out that far. It stays on when hovered: dropping it redraws every glyph in
   the message, and the text visibly jiggles. A hovered message comes forward so its pill lies over the next one. */
.activity-message {
  content-visibility: auto;
  overflow-clip-margin: 48px;
}

.activity-message:hover,
.activity-message:focus-within {
  z-index: 1;
}

/* Without a clip margin (Safari) the pill would be cut off, so there a hovered message goes without containment. */
@supports not (overflow-clip-margin: 1px) {
  .activity-message:hover,
  .activity-message:focus-within {
    content-visibility: visible;
  }
}

.activity-stream--laid-out .activity-message {
  content-visibility: visible;
}

.activity-message--assistant {
  align-items: flex-start;
}

.activity-message--user,
.activity-message--shell {
  align-items: flex-end;
}

/* Rows of one turn are a dense list: only text blocks get paragraph spacing. */
.activity-message--rows {
  margin-bottom: 0;
}

.activity-message--rows :deep(.message) {
  padding: 0;
}

.activity-message--rows + .activity-message:not(.activity-message--rows) {
  margin-top: 10px;
}

.activity-message--first,
.activity-message--middle {
  margin-bottom: 6px;
}

/* An ask, or a draft waiting to be kept, sits under the conversation as wide as a message. */
.activity-permission,
.activity-mod-drafts {
  flex-shrink: 0;
  width: 100%;
  max-width: 760px;
  margin: 0 auto 16px;
  box-sizing: border-box;
}

.streaming-indicator {
  width: 100%;
  max-width: 760px;
  margin: 0 auto 12px;
  padding: 4px 0;
  box-sizing: border-box;
}

.background-note {
  display: flex;
  align-items: center;
  gap: 6px;
  align-self: flex-start;
  max-width: 100%;
  margin-bottom: 4px;
  padding: 2px 8px;
  border: 1px solid var(--border);
  border-radius: var(--radius-btn);
  background: var(--surface-2);
  color: var(--muted);
  font-size: 12px;
}

.background-note__icon {
  width: 13px;
  height: 13px;
  flex-shrink: 0;
}

.background-note__label {
  font-weight: 500;
  color: var(--text);
}

.background-note__task {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  font-family: var(--font-mono-stack);
}

.background-note__state {
  flex-shrink: 0;
  color: var(--complete-text);
}

.background-note--error .background-note__state {
  color: var(--error-text);
}

/* Stopped is something you did, not a failure. */
.background-note--cancelled .background-note__state {
  color: var(--muted);
}

.peer-from {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  max-width: min(100%, 380px);
  margin: 0 0 6px;
  padding: 4px 10px;
  border: 1px solid color-mix(in srgb, var(--border) 90%, transparent);
  border-radius: 999px;
  background: color-mix(in srgb, var(--card-bg, var(--panel-bg)) 96%, var(--accent-dim) 4%);
  color: var(--muted);
  font-size: 0.75rem;
  text-decoration: none;
  transition: border-color var(--transition) ease, background-color var(--transition) ease;
}

a.peer-from:hover {
  border-color: color-mix(in srgb, var(--primary, #6366f1) 24%, var(--border));
  background: color-mix(in srgb, var(--card-bg, var(--panel-bg)) 88%, var(--accent-dim) 12%);
}

.peer-from--failed .peer-from__outcome {
  color: var(--error-text);
}

.peer-from__icon {
  flex-shrink: 0;
  width: 0.85rem;
  height: 0.85rem;
}

.peer-from__title {
  min-width: 0;
  overflow: hidden;
  color: var(--text);
  font-weight: 600;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.peer-from__machine {
  flex-shrink: 0;
  white-space: nowrap;
}
</style>
