<script setup lang="ts">
import { draftAfterRefusal } from "@/lib/refused-draft";
import { computed, nextTick, onMounted, onUnmounted, shallowRef, ref, useTemplateRef, watch } from "vue";
import { useElementSize } from "@vueuse/core";
import { storeToRefs } from "pinia";
import { ArrowUp, CornerDownRight, ListEnd, Plus, Square, SquareTerminal, X, MessageCircleQuestionMark } from "lucide-vue-next";
import AutocompletePopup from "@/components/session/AutocompletePopup.vue";
import ReferenceMirror from "@/components/session/ReferenceMirror.vue";
import ContextRing from "@/components/session/ContextRing.vue";
import ModStatusChip from "@/components/mods/ModStatusChip.vue";
import { useIsMobileNav } from "@/composables/use-media-query";
import ImageAttachmentChips from "@/components/session/ImageAttachmentChips.vue";
import AgentSelector from "@/components/session/AgentSelector.vue";
import ModelSelector from "@/components/session/ModelSelector.vue";
import EffortToggle from "@/components/session/EffortToggle.vue";
import { useEffortMemory } from "@/composables/use-effort-memory";
import { effortToSend } from "@/lib/effort-memory";
import AllowedChip from "@/components/session/AllowedChip.vue";
import QueuedMessages from "@/components/session/QueuedMessages.vue";
import BackgroundStrip from "@/components/session/BackgroundStrip.vue";
import ModComposerBand from "@/components/mods/ModComposerBand.vue";
import { Button } from "@/components/ui/button";
import { ErrorNote } from "@/components/ui/error-note";
import { useAgents } from "@/composables/use-agents";
import { useAbortSession } from "@/composables/use-session-actions";
import { canInterruptSession, composerStatus, harnessCapabilities } from "@/composables/use-composer-actions";
import { AUTOCOMPLETE_LISTBOX_ID, useAutocomplete } from "@/composables/use-autocomplete";
import { useDraftReferences } from "@/composables/use-draft-references";
import { useReferableSessions } from "@/composables/use-referable-sessions";
import { useDraftState } from "@/composables/use-draft-state";
import { useInputHistory } from "@/composables/use-input-history";
import { useSessionQueue, type QueuedMessage, type QueueOptions } from "@/composables/use-session-queue";
import { useIsMobile } from "@/composables/use-media-query";
import { useSendCommand } from "@/composables/use-send-command";
import { useRunShellCommand } from "@/composables/use-run-shell-command";
import { useSideConversation, type SideQuestionChoice } from "@/composables/use-side-conversation";
import { useHarnesses } from "@/composables/use-harnesses";
import { useMachinesStore } from "@/stores/machines";
import { useModels } from "@/composables/use-models";
import { type PendingAttachment } from "@/composables/use-draft-attachments";
import { useImageAttachments } from "@/composables/use-image-attachments";
import { useDraftFiles } from "@/composables/use-draft-files";
import { uploadSessionAttachment } from "@/api/session-attachments";
import {
  INLINE_MAX_BYTES,
  LARGE_PASTES_PREFERENCE_KEY,
  describeDraftFile,
  describePaste,
  fileExtensionLabel,
  inlineFileBlock,
  isBigPaste,
  isTextFile,
  pastedFileName,
  withAttachedNote,
  type AttachedFile,
  type LargePastes,
} from "@/lib/attached-files";
import { useMachineTarget } from "@/lib/machine-target";
import { usePreferencesStore } from "@/stores/preferences";
import { addDraftTerminalContext, useDraftTerminalContext } from "@/composables/use-draft-terminal-context";
import { describeSessionDefaults, modelFromKey, sessionDefaultModelKey } from "@/lib/agent-model-choice";
import { formatTerminalContext, terminalLineRange, type TerminalContextDraft } from "@/lib/format-terminal-context";
import { sessionReferencesIn } from "@/lib/session-references";
import { sessionSkillNames, skillDeliveries, skillListHint, skillNamesIn } from "@/lib/skill-mentions";
import { useSendPrompt } from "@/composables/use-send-prompt";
import { parseSlashCommand } from "@/lib/slash-command-utils";
import { isShellDraft, shellDraftCommand } from "@/lib/shell-commands";
import { parseSideQuestion, SIDE_QUESTION_COMMAND } from "@/lib/side-conversation";
import { trackAction } from "@/lib/track-action";
import { useSessionsStore } from "@/stores/sessions";
import { useCanvasesStore } from "@/stores/canvases";
import { useSidebarMobile } from "@/composables/use-sidebar-mobile";
import { useSessionDiffsContext } from "@/composables/use-session-diffs-context";
import type { ImageAttachment } from "@/lib/client-types";
import { ALLOWED_IMAGE_MIMES, MAX_ATTACHMENTS_PER_PROMPT } from "@/lib/image-validation";
import { Spinner } from "@/components/ui/spinner";
import { tidyPrompt } from "@/lib/prompt-text";
import RepeatPromptHint from "@/components/session/RepeatPromptHint.vue";
import { useRepeatPrompt } from "@/composables/use-repeat-prompt";

defineOptions({
  name: "SessionComposer",
});

const props = defineProps<{
  sessionId: string;
  instanceId?: string;
  /** The profile the session started with, shown in the under-row beside the harness. */
  harnessProfileName?: string | null;
  disabled?: boolean;
}>();

const emit = defineEmits<{
  promptSent: [];
}>();

const { agents, defaultAgentId } = useAgents(props.sessionId);
const { abortSession, isAborting } = useAbortSession();
const { models, defaultModelKey, modelsByKey } = useModels(props.sessionId);
const { draft, setText, setAgentId, setModelId, setEffort } = useDraftState(props.sessionId, {
  agentId: "",
  modelId: "",
});
const { canSend, error: sendPromptError, sendPrompt } = useSendPrompt(props.sessionId);
const { error: sendCommandError, sendCommand } = useSendCommand(props.sessionId);
const { error: shellCommandError, runShellCommand } = useRunShellCommand(props.sessionId);
const { harnesses, isLoading: harnessesLoading } = useHarnesses();
const sideConversation = useSideConversation(() => props.sessionId);
/** A `/btw` refused before it reached the server (nothing after it). */
const sideDraftError = shallowRef<string | undefined>(undefined);
const inputHistory = useInputHistory(props.sessionId);
const historyEl = ref<HTMLElement | null>(null);

const sessionsStore = useSessionsStore();
const canvasesStore = useCanvasesStore();
const { showRightPanel } = useSidebarMobile();
const sessionDiffs = useSessionDiffsContext();
const isMobile = useIsMobile();
const { sessionStateOverrides } = storeToRefs(sessionsStore);
const optimisticBusy = shallowRef(false);
const localDisabledOverride = shallowRef<boolean | null>(null);
const statusIndicatorVisible = shallowRef(false);
const statusIndicatorPhase = shallowRef<"thinking" | "responding">("thinking");
const statusIndicatorDotCount = shallowRef(1);
const sendError = computed(() => sideDraftError.value
  ?? sideConversation.error.value
  ?? queueError.value
  ?? shellCommandError.value
  ?? sendCommandError.value
  ?? sendPromptError.value);
let disabledStateObserver: MutationObserver | null = null;
let statusIndicatorTimer: ReturnType<typeof setTimeout> | null = null;
let statusIndicatorDotsTimer: ReturnType<typeof setInterval> | null = null;

const {
  contexts: terminalContexts,
  removeContext: removeTerminalContext,
  clearContexts: clearTerminalContexts,
} = useDraftTerminalContext(props.sessionId);
const { files: draftFiles, addFile, removeFile, clearFiles } = useDraftFiles(props.sessionId);
const machine = useMachineTarget();
const machines = useMachinesStore();
const phone = useIsMobileNav();
/** The machine the session runs on: the live one, or another opened in place. */
const runsOn = computed(() => machines.entries.find((entry) => entry.key === machine.key) ?? machines.live);
const machineAnswering = computed(() => machines.isAnswering(machine.key));
// After a send like ones sent before, a quiet line offers to keep it as a starter.
const repeat = useRepeatPrompt(props.sessionId, machine);
const preferencesStore = usePreferencesStore();
preferencesStore.ensureLoaded();
const isUploading = shallowRef(false);
const largePastes = computed(() => preferencesStore.get(LARGE_PASTES_PREFERENCE_KEY, "ask") as LargePastes);
/** A big paste waiting for a choice: the text and where the caret was, so Paste as text goes back there. */
const pasteOffer = shallowRef<{ text: string; start: number; end: number; choice: "attach" | "text" } | null>(null);
const isDragging = shallowRef(false);
const fileInputRef = useTemplateRef<HTMLInputElement>("fileInput");

const MAX_FILE_BYTES = 25 * 1024 * 1024;

/** A picked, dropped or pasted file: an image goes the native way where the harness takes images, anything else is held for upload. */
function addFiles(files: File[], pasted = false): void {
  for (const file of files) {
    const isImage = ALLOWED_IMAGE_MIMES.has(file.type);
    if (isImage && !supportsImages.value) {
      setPasteError("This session's harness can't take images.");
      continue;
    }
    if (!isImage && file.size > MAX_FILE_BYTES) {
      setPasteError(`${file.name} is ${Math.round(file.size / 1024 / 1024)} MB. The limit is 25 MB.`);
      continue;
    }
    if (pendingAttachments.value.length + draftFiles.value.length >= MAX_ATTACHMENTS_PER_PROMPT) {
      setPasteError(`${MAX_ATTACHMENTS_PER_PROMPT} files at most per prompt.`);
      continue;
    }
    if (isImage) addImage(file);
    else addFile(file, pasted);
  }
}

function attachPastedText(text: string): void {
  const name = pastedFileName(draftFiles.value.map((f) => f.name));
  addFiles([new File([text], name, { type: "text/plain" })], true);
}

/** Puts the offered text in the draft at the caret it was pasted at. `sync` also sets the text area now, so a key that goes on to type lands after it. */
function pasteOfferedText(sync: boolean): void {
  const offer = pasteOffer.value;
  pasteOffer.value = null;
  if (!offer) return;
  const value = draft.text.slice(0, offer.start) + offer.text + draft.text.slice(offer.end);
  const caret = offer.start + offer.text.length;
  const textarea = textareaRef.value;
  if (sync && textarea) {
    textarea.value = value;
    textarea.setSelectionRange(caret, caret);
  }
  setText(value);
  void nextTick(() => {
    textarea?.setSelectionRange(caret, caret);
    resizeTextarea();
  });
}

function attachOffer(): void {
  const offer = pasteOffer.value;
  pasteOffer.value = null;
  if (offer) attachPastedText(offer.text);
  textareaRef.value?.focus();
}

function chooseOffer(choice: "attach" | "text"): void {
  if (choice === "attach") attachOffer();
  else {
    pasteOfferedText(false);
    textareaRef.value?.focus();
  }
}

/** The bar's keys, ahead of the text area's own. Returns true when the key is used up. */
function handleOfferKey(event: KeyboardEvent): boolean {
  const offer = pasteOffer.value;
  if (!offer) return false;
  if (event.key === "Enter") {
    event.preventDefault();
    chooseOffer(offer.choice);
  } else if (event.key === "Tab") {
    event.preventDefault();
    pasteOffer.value = { ...offer, choice: offer.choice === "attach" ? "text" : "attach" };
  } else if (event.key === "Escape") {
    event.preventDefault();
    pasteOfferedText(false);
  } else if (event.key.length === 1 && !event.ctrlKey && !event.metaKey && !event.altKey) {
    pasteOfferedText(true);
    return false;
  } else {
    return false;
  }
  return true;
}

/** A text paste of 2,000 characters or 25 lines: attached or pasted as the Large pastes setting says, or offered. */
function handleTextPaste(event: ClipboardEvent): void {
  const text = event.clipboardData?.getData("text/plain") ?? "";
  if (largePastes.value === "text" || !isBigPaste(text) || isShellMode.value || isSideMode.value) return;
  event.preventDefault();
  if (largePastes.value === "attach") {
    attachPastedText(text);
    return;
  }
  const textarea = event.target as HTMLTextAreaElement;
  pasteOffer.value = { text, start: textarea.selectionStart, end: textarea.selectionEnd, choice: "attach" };
}

/** Uploads the draft's files in order and adds a note naming them to the text. Nothing changes if one fails. */
async function attachDraftFiles(): Promise<boolean> {
  isUploading.value = true;
  const uploaded: AttachedFile[] = [];
  const inlined: string[] = [];
  try {
    for (const { file, pasted } of draftFiles.value) {
      // A small text file goes into the prompt; a paste the user chose to attach always uploads.
      if (!pasted && isTextFile(file) && file.size < INLINE_MAX_BYTES) inlined.push(inlineFileBlock(file.name, await file.text()));
      else uploaded.push(await uploadSessionAttachment(machine, props.sessionId, file));
    }
  } catch (error) {
    setPasteError(error instanceof Error ? error.message : "Couldn't upload the files.");
    return false;
  } finally {
    isUploading.value = false;
  }
  clearFiles();
  const typed = [draft.text.trimEnd(), ...inlined].filter(Boolean).join("\n\n");
  setText(withAttachedNote(inlined.length > 0 ? typed : draft.text, uploaded));
  return true;
}


function handlePaste(event: ClipboardEvent): void {
  // Text pastes as text unless it's big; a paste that carries files is taken. Spreadsheets and word processors put a
  // picture of what was copied beside its text: where the harness can't take images, the text is what's meant.
  const files = Array.from(event.clipboardData?.files ?? []);
  const onlyUnusableImages = !supportsImages.value && files.every((file) => ALLOWED_IMAGE_MIMES.has(file.type));
  if (files.length === 0 || (onlyUnusableImages && event.clipboardData?.getData("text/plain"))) {
    handleTextPaste(event);
    return;
  }
  event.preventDefault();
  addFiles(files);
}

function handleDragOver(event: DragEvent): void {
  event.preventDefault();
  isDragging.value = true;
}

function handleDragLeave(): void {
  isDragging.value = false;
}

function handleDrop(event: DragEvent): void {
  event.preventDefault();
  isDragging.value = false;
  addFiles(Array.from(event.dataTransfer?.files ?? []));
}

function handleFileInput(event: Event): void {
  const input = event.target as HTMLInputElement;
  addFiles(Array.from(input.files ?? []));
  input.value = "";
}

const hasContent = computed(() => isShellMode.value
  ? shellDraftCommand(draft.text).length > 0
  : !shellSupportPending.value && (draft.text.trim().length > 0 || pendingAttachments.value.length > 0 || draftFiles.value.length > 0 || terminalContexts.value.length > 0));

const STATUS_INDICATOR_LINGER_MS = 1600;
const STATUS_INDICATOR_DOTS_INTERVAL_MS = 400;

const selectedSession = computed(() => {
  return sessionsStore.sessionById(props.sessionId);
});

/** The session's harness can run a shell command from the composer; elsewhere `!` is just text. */
const harnessLabel = computed(() => {
  const type = selectedSession.value?.harnessType;
  return type ? harnesses.value.find((h) => h.type === type)?.displayName ?? type : null;
});
const capabilities = computed(() => harnessCapabilities(selectedSession.value?.harnessType, harnesses.value));
const supportsShellCommands = computed(() => capabilities.value.supportsShell);
/** The session's harness passes images on to the model; elsewhere Attach image isn't offered. */
const supportsImages = computed(() => capabilities.value.supportsImages);
const {
  attachments: pendingAttachments,
  addAttachment,
  removeAttachment,
  clearAttachments,
  pasteError,
  setPasteError,
  clearPasteError,
  addImage,
} = useImageAttachments(props.sessionId, supportsImages);

/** The session's harness can fork it for a side conversation (`/btw`); the `/` popup offers it only then. */
/** The agent reads an @-referenced session with fleet_session_read; without Fleet's tools it gets a recap instead. */
const supportsFleetTools = computed(() => {
  const harnessType = selectedSession.value?.harnessType;
  return harnesses.value.find((harness) => harness.type === harnessType)?.capabilities.supportsFleetTools === true;
});

const supportsSideConversations = computed(() => capabilities.value.supportsSide);

/**
 * The side conversation (`/btw`) is open above the composer: what's typed goes to it, not to the session, which carries
 * on undisturbed. Minimizing or closing it returns the composer to the session.
 */
const isSideMode = computed(() => sideConversation.isOpen.value);

// Each side keeps its own draft: minimizing puts away what was typed for the side conversation and brings back what
// was typed for the session, and opening it does the reverse. Only when one side conversation changes mode (minimize,
// open, discard, Undo), not when one first loads. The put-away draft survives a reload, as the composer's does.
watch(
  () => [sideConversation.side.value?.sessionId ?? sideConversation.discarded.value?.sessionId ?? null, isSideMode.value] as const,
  ([sideId, sideMode], [previousSideId, previousSideMode]) => {
    if (!sideId || sideId !== previousSideId || sideMode === previousSideMode) return;
    if (sideMode) {
      sideConversation.putAwayDraft("main", draft.text);
      setText(sideConversation.takeOutDraft("side"));
    } else {
      sideConversation.putAwayDraft("side", draft.text);
      setText(sideConversation.takeOutDraft("main"));
    }
  },
);

/** A draft that starts with `!` is a shell command to run in the session's folder, not a prompt. */
const isShellMode = computed(() => supportsShellCommands.value && !isSideMode.value && isShellDraft(draft.text));

/**
 * A `!` draft while the harness list is still loading: it may be a command, so it isn't sent as a prompt until the
 * list says whether the harness runs them.
 */
const shellSupportPending = computed(() =>
  isShellDraft(draft.text) && !supportsShellCommands.value && harnessesLoading.value);

const sessionStateOverride = computed(() => {
  return sessionStateOverrides.value[props.sessionId] ?? null;
});

const effectiveActivityStatus = computed(() => {
  return sessionStateOverride.value?.activityStatus ?? selectedSession.value?.activityStatus;
});

const isDisabled = computed(() => {
  const retentionStatus = sessionStateOverride.value?.retentionStatus ?? selectedSession.value?.retentionStatus;

  return props.disabled
    || localDisabledOverride.value === true
    || retentionStatus === "archived"
    || !canSend.value;
});

const sessionStatus = computed(() => composerStatus(effectiveActivityStatus.value, optimisticBusy.value));

const canInterrupt = computed(() => canInterruptSession(sessionStatus.value, isAborting.value));

/**
 * The session's harness can take a message into a running turn (steer), which the agent reads at its next step. Without
 * it, a message sent while the agent works only waits in the queue, and nothing offers to send it now.
 */
const canSteer = computed(() => capabilities.value.canSteer);

/** While a turn runs: Send now (Ctrl+Enter) steers the draft in; Send (Enter) queues it for when the turn ends. */
const showSendNow = computed(() => canSteer.value && sessionStatus.value === "busy");

/**
 * OpenCode 2 steers by default: Enter sends into the running turn and Ctrl+Enter (or Queue) waits for it to end. Other
 * harnesses that can steer keep Enter for the queue.
 */
const steersByDefault = computed(() => capabilities.value.steersByDefault);

/** The Send now button: only for a message to the session's agent, not a shell command or a side question (/btw). */
const offerSendNowButton = computed(() =>
  showSendNow.value && !isShellMode.value && !isSideMode.value && parseSideQuestion(draft.text.trim()) === null);

/** What the session changed, for the "Changes +38 −2" chip above the box; nothing when it hasn't changed anything. */
const changeCounts = computed(() => {
  const diffs = sessionDiffs.value?.diffState.diffs.value ?? [];
  if (diffs.length === 0) return null;
  return {
    additions: diffs.reduce((sum, item) => sum + item.additions, 0),
    deletions: diffs.reduce((sum, item) => sum + item.deletions, 0),
  };
});

/** The chip picks Changes and shows the right panel, which may be closed (a column) or a sheet not yet open. */
function openChanges(): void {
  canvasesStore.openChanges(props.sessionId);
  showRightPanel();
}

/** While a turn runs and nothing is typed, the send button is Stop. */
const showStop = computed(() => canInterrupt.value && !hasContent.value && !isShellMode.value && !isSideMode.value);

/** The session's own process is gone (stopped, finished or cut off): the next message starts it again. */
const sessionNotRunning = computed(() => ["stopped", "completed", "disconnected"].includes(selectedSession.value?.lifecycleStatus ?? ""));

const placeholder = computed(() => {
  if (isSideMode.value) return "Ask a follow-up in the side conversation…";
  if (sessionNotRunning.value) return "Send a message to pick this session up again…";
  if (sessionStatus.value === "busy") return canSteer.value ? "Steer this session…" : "Queue a message for when this finishes…";
  return "Type a message…";
});

async function handleInterrupt(): Promise<void> {
  if (!canInterrupt.value || !props.instanceId) return;
  try {
    await abortSession(props.sessionId);
    sessionsStore.patchSession(props.sessionId, { activityStatus: "idle", sessionStatus: "idle" });
  } catch {
    // Errors are handled by the mutation composable state.
  }
}

watch(
  effectiveActivityStatus,
  (activityStatus) => {
    if (activityStatus === "busy" || activityStatus === "delegating" || activityStatus === "retry") {
      optimisticBusy.value = false;
    }
  },
);

watch(
  () => [selectedSession.value?.retentionStatus, props.disabled, canSend.value] as const,
  ([retentionStatus, disabled, nextCanSend]) => {
    if (disabled || retentionStatus === "archived" || !nextCanSend) {
      localDisabledOverride.value = true;
      return;
    }

    localDisabledOverride.value = null;
  },
  { immediate: true },
);

function syncDisabledStateFromPage(): void {
  if (typeof document === "undefined") {
    return;
  }

  const hasArchivedBanner = document.querySelector('[data-testid="session-archived-banner"]') !== null;
  if (hasArchivedBanner) {
    localDisabledOverride.value = true;
    return;
  }

  if (!props.disabled && canSend.value) {
    localDisabledOverride.value = null;
  }
}

onMounted(() => {
  syncDisabledStateFromPage();

  if (typeof document === "undefined") {
    return;
  }

  disabledStateObserver = new MutationObserver(() => {
    syncDisabledStateFromPage();
  });

  disabledStateObserver.observe(document.body, {
    childList: true,
    subtree: true,
    attributes: true,
  });
});

onUnmounted(() => {
  disabledStateObserver?.disconnect();
  disabledStateObserver = null;
  clearStatusIndicatorTimer();
  stopStatusIndicatorDots();
  clearPasteError();
  pasteOffer.value = null;
});

// The queue is Fleet's: it keeps what's queued and sends the next one when a turn ends, so leaving the session or
// closing the tab loses nothing.
const { queue, error: queueError, enqueue, remove: removeQueued, sendNow: sendQueuedItemNow } = useSessionQueue(props.sessionId);

/** What the composer has picked, kept with a queued message so it goes out as it would have now. */
function queueChoices(): Pick<QueueOptions, "agent" | "model" | "effort"> {
  return {
    agent: draft.agentId || undefined,
    model: modelFromKey(draft.modelId) ?? undefined,
    effort: effortToSend(draft.effort, selectedModelVariants.value),
  };
}

/** Queues what was typed. The draft clears at once and comes back if Fleet refuses it, unless something new was typed. */
function queueDraft(typed: string, text: string, options: QueueOptions): void {
  if (options.kind === "prompt") {
    const references = sessionReferencesIn(props.sessionId, text);
    if (references.length > 0) options = { ...options, sessionReferences: references };
    const skills = skillNamesIn(text, sessionSkillNames(props.sessionId));
    if (skills.length > 0) options = { ...options, skills };
  }
  setText("");
  void enqueue(text, options).then((queued) => {
    if (!queued) setText(draftAfterRefusal(typed, draft.text));
  });
}

/**
 * A queued item Send now can go out: while a turn runs, only a message, and only where the harness can take one mid-
 * turn (a command waits for the turn to end); when the session is idle, anything left over (say, after a restart).
 */
function canSendQueuedNow(item: QueuedMessage): boolean {
  if (sessionStatus.value === "idle") return true;
  return showSendNow.value && item.kind === "prompt";
}

/** Sends a queued item now, leaving the draft alone: into the running turn, or as usual when the session is idle. */
function sendQueuedNow(index: number): void {
  const item = queue.value[index];
  if (!item || isDisabled.value || !canSendQueuedNow(item)) {
    return;
  }

  const steering = sessionStatus.value !== "idle";
  void sendQueuedItemNow(item.id).then((sent) => {
    if (!sent) return;
    emit("promptSent");
    trackAction(steering ? "session.prompt.steer" : "session.prompt", props.sessionId);
  });
}

function removeQueuedAt(index: number): void {
  const item = queue.value[index];
  if (item) void removeQueued(item.id);
}

const textareaRef = useTemplateRef<HTMLTextAreaElement>("textarea");
// Tints the draft's `@` references behind the text area (see ReferenceMirror).
const mirrorRef = useTemplateRef<InstanceType<typeof ReferenceMirror>>("mirror");

function syncMirror(): void {
  mirrorRef.value?.sync();
}

function focusPrompt(): void {
  textareaRef.value?.focus();
}

defineExpose({
  focusPrompt,
});

const cursorPosition = shallowRef(0);
const hasValidSessionId = computed(() => Boolean(props.sessionId?.trim()));
// The @ list's sessions: archived ones are fetched the first time it opens. They're the session's own machine's,
// since that's the machine that looks a picked one up when the prompt is sent.
const mentionOpen = shallowRef(false);
const referableSessions = useReferableSessions(mentionOpen, machine);
const autocomplete = useAutocomplete({
  // A shell command is sent as typed: no @ references or / commands in it.
  value: computed(() => isShellMode.value ? "" : draft.text),
  setValue: setText,
  sessionId: computed(() => props.sessionId),
  inputRef: textareaRef,
  cursorPosition,
  fleetCommands: computed(() => supportsSideConversations.value ? [SIDE_QUESTION_COMMAND] : []),
  sessions: referableSessions,
  harnessName: (type) => harnesses.value.find((harness) => harness.type === type)?.displayName,
  harnessType: () => selectedSession.value?.harnessType,
});
// The skills the draft names, each tinted by how it reaches the agent: with the message, or as a note.
const draftSkills = computed(() => new Map(skillDeliveries(
  selectedSession.value?.harnessType,
  skillNamesIn(draft.text, sessionSkillNames(props.sessionId)),
).map(({ name, delivery }) => [name, delivery])));
const skillHint = computed(() => {
  const type = selectedSession.value?.harnessType;
  return skillListHint(type, harnesses.value.find((harness) => harness.type === type)?.displayName ?? "The agent");
});
watch(() => autocomplete.isMentionOpen.value, (open) => {
  mentionOpen.value = open;
});
// References picked from the @ list are edited as one piece (see handleReferenceKey).
const { segments: draftSegments, handleReferenceKey, keepCaretOutside } = useDraftReferences({
  text: () => draft.text,
  caret: cursorPosition,
  draftKey: () => props.sessionId,
  skills: draftSkills,
  plain: isShellMode,
});

const selectedAgentId = computed({
  get: () => draft.agentId,
  set: (value: string) => {
    setAgentId(value);
  },
});

const selectedModelId = computed({
  get: () => draft.modelId,
  set: (value: string) => {
    setModelId(value);
  },
});

const composerRef = useTemplateRef<HTMLElement>("composer");
const { width: composerWidth } = useElementSize(composerRef);
/** Under this the chips don't fit whole ("Default (DeepSeek V4.1 …"): they say the plain name, as the phone's do. */
const NARROW_COMPOSER_PX = 640;
const narrow = computed(() => composerWidth.value > 0 && composerWidth.value < NARROW_COMPOSER_PX);

/** "Default" is the session's own agent and model, which prompts that name none get; the chips say which. */
const defaultLabels = computed(() => {
  const session = sessionsStore.sessionById(props.sessionId);
  return describeSessionDefaults({
    sessionAgent: session?.selectedAgent,
    sessionModel: session?.selectedModel,
    draftAgent: draft.agentId,
    defaultAgent: defaultAgentId.value,
    agents: agents.value,
    models: models.value,
    lastModelId: session?.lastAssistantModelId,
  });
});

// The model the next prompt runs on: the picked one, else what "Default (…)" resolves to for this session.
const effortModelKey = computed(() => {
  if (selectedModelId.value) return selectedModelId.value;
  const session = sessionsStore.sessionById(props.sessionId);
  return sessionDefaultModelKey({
    sessionModel: session?.selectedModel,
    agentModel: agents.value.find((candidate) => candidate.id === (draft.agentId || defaultAgentId.value))?.model,
    lastModelId: session?.lastAssistantModelId,
    models: models.value,
  }) || defaultModelKey.value || "";
});

const selectedModelVariants = computed(() => modelsByKey.value[effortModelKey.value]?.variants ?? []);

// The level remembered for this model on this machine: the draft takes it when the model is picked or the draft opens.
const effortMemory = useEffortMemory({
  draft,
  setEffort,
  harnessType: () => selectedSession.value?.harnessType,
  picked: () => selectedModelId.value,
  modelKey: () => effortModelKey.value,
  modelName: () => modelsByKey.value[effortModelKey.value]?.name ?? "This model",
  variants: () => selectedModelVariants.value,
});
const selectedEffort = computed({
  get: () => draft.effort,
  set: (value) => {
    effortMemory.pick(value);
  },
});

const supportsReasoning = computed(() => {
  return selectedModelVariants.value.length > 0;
});

function clearStatusIndicatorTimer(): void {
  if (statusIndicatorTimer === null) {
    return;
  }

  clearTimeout(statusIndicatorTimer);
  statusIndicatorTimer = null;
}

function stopStatusIndicatorDots(): void {
  if (statusIndicatorDotsTimer !== null) {
    clearInterval(statusIndicatorDotsTimer);
    statusIndicatorDotsTimer = null;
  }

  statusIndicatorDotCount.value = 1;
}

function startStatusIndicatorDots(): void {
  stopStatusIndicatorDots();
  statusIndicatorDotsTimer = setInterval(() => {
    statusIndicatorDotCount.value = statusIndicatorDotCount.value === 3 ? 1 : statusIndicatorDotCount.value + 1;
  }, STATUS_INDICATOR_DOTS_INTERVAL_MS);
}

watch(statusIndicatorVisible, (visible) => {
  if (visible) {
    startStatusIndicatorDots();
    return;
  }

  stopStatusIndicatorDots();
});

watch(
  sessionStatus,
  (nextStatus) => {
    clearStatusIndicatorTimer();

    if (nextStatus === "busy" || nextStatus === "waiting_input") {
      statusIndicatorVisible.value = true;
      statusIndicatorPhase.value = "thinking";
      return;
    }

    if (!statusIndicatorVisible.value) {
      return;
    }

    statusIndicatorPhase.value = "responding";
    statusIndicatorTimer = setTimeout(() => {
      statusIndicatorVisible.value = false;
      statusIndicatorPhase.value = "thinking";
      statusIndicatorTimer = null;
    }, STATUS_INDICATOR_LINGER_MS);
  },
  { immediate: true },
);

function resizeTextarea(): void {
  const textarea = textareaRef.value;
  if (!textarea) {
    return;
  }

  textarea.style.height = "0px";
  textarea.style.height = `${Math.min(textarea.scrollHeight, 140)}px`;
  syncMirror();
}

watch(
  () => draft.text,
  async () => {
    await nextTick();
    resizeTextarea();
  },
  { immediate: true },
);

// A model picked in an earlier visit that the session no longer offers goes back to "Default" when the list first
// loads. Once it's up, a list the harness changed doesn't change the pick: the chip names the model it had.
let draftModelChecked = false;
watch(
  [models, defaultModelKey],
  ([nextModels, nextDefaultModelKey]) => {
    if (!nextDefaultModelKey || draftModelChecked) {
      return;
    }

    draftModelChecked = true;
    if (draft.modelId && !nextModels.some((model) => model.selectionKey === draft.modelId)) {
      setModelId("");
    }
  },
  { immediate: true },
);

function handleInput(event: Event): void {
  if (isDisabled.value) {
    return;
  }

  const target = event.target as HTMLTextAreaElement;
  cursorPosition.value = target.selectionStart ?? target.value.length;
  setText(target.value);
  if (repeat.hint.value) repeat.dismiss();
  resizeTextarea();
}

function handleCursorPositionChange(event: Event): void {
  const target = event.target as HTMLTextAreaElement;
  keepCaretOutside(target);
  cursorPosition.value = target.selectionStart ?? target.value.length;
}

/**
 * Runs the shell-mode draft's command. The draft clears at once; a command the server refuses comes back, unless
 * something new has been typed since.
 */
async function runShellDraft(): Promise<boolean> {
  const typed = draft.text;
  const command = shellDraftCommand(typed);
  if (!command) {
    return false;
  }

  setText("");
  const ran = await runShellCommand(command);
  if (!ran && draft.text.length === 0) {
    setText(typed);
  }
  return ran;
}

/** The agent, model and effort picked in the composer, for a side question; none picked means the session's own. */
function sideQuestionChoice(): SideQuestionChoice {
  const model = modelFromKey(draft.modelId);
  return {
    agent: draft.agentId || undefined,
    model: model ?? undefined,
    effort: draft.effort || undefined,
  };
}

/**
 * Sends a side question: `/btw <question>`, or anything typed while the side conversation is open. It never waits for
 * the session's turn, which it doesn't touch. The draft clears at once and comes back if the server refuses it.
 */
function handleSideSend(question: string): void {
  if (!question) {
    sideDraftError.value = "Type a question after /btw.";
    return;
  }

  trackAction("session.side_question", props.sessionId);
  const typed = draft.text;
  const text = terminalContexts.value.length > 0 ? formatTerminalContext(terminalContexts.value, question) : question;
  clearTerminalContexts();
  setText("");
  void sideConversation.ask(text, sideQuestionChoice()).then((asked) => {
    if (!asked) setText(draftAfterRefusal(typed, draft.text));
  });

  void nextTick(() => {
    resizeTextarea();
    textareaRef.value?.focus();
  });
}

function sendCurrentDraft(steer = false): boolean {
  const parsedCommand = parseSlashCommand(draft.text);
  if (parsedCommand) {
    return sendCommand(parsedCommand.command, parsedCommand.args);
  }

  // Terminal lines go in front of what was typed, as fenced blocks. If the send is refused, the draft is put back.
  const typed = draft.text;
  const contexts = [...terminalContexts.value];
  const withTerminalLines = contexts.length > 0;
  const sentText = withTerminalLines ? formatTerminalContext(contexts, typed) : typed;
  if (withTerminalLines) setText(sentText);

  const images = [...pendingAttachments.value];
  const attachments: ImageAttachment[] = images.map(({ mime, filename, data }) => ({ mime, filename, data }));
  const onRefused = () => putBackRefused(typed, sentText, images, contexts);
  const sent = sendPrompt(attachments.length > 0 ? attachments : undefined, undefined, { steer, onRefused });
  if (sent) {
    clearAttachments();
    clearTerminalContexts();
    void repeat.checkSent(typed);
  } else if (withTerminalLines) {
    setText(typed);
  }
  return sent;
}

/**
 * The server refused a message, after the composer cleared: its images and terminal lines come back beside anything
 * added since. The text is back already, with the terminal lines in front, unless something new was typed.
 */
function putBackRefused(typed: string, sentText: string, images: PendingAttachment[], contexts: TerminalContextDraft[]): void {
  if (sentText !== typed && draft.text.startsWith(sentText)) setText(typed + draft.text.slice(sentText.length));
  for (const image of images) {
    // Sending let go of the preview's blob URL.
    if (!pendingAttachments.value.some((a) => a.id === image.id)) addAttachment({ ...image, previewUrl: `data:${image.mime};base64,${image.data}` });
  }
  // The same lines of the same terminal are only added once.
  for (const context of contexts) addDraftTerminalContext(props.sessionId, context);
}

/**
 * Sends the draft. While a turn runs it waits in the queue, unless `steer` asks for it to go into the turn now and the
 * harness can take it there. A slash command always waits: it runs as a command, not inside the turn.
 */
function handleSend(steer = false): void {
  if (isDisabled.value || isUploading.value) {
    return;
  }

  const text = draft.text.trim();
  if (!text && pendingAttachments.value.length === 0 && draftFiles.value.length === 0 && terminalContexts.value.length === 0) {
    return;
  }

  if (shellSupportPending.value) {
    return;
  }

  pasteOffer.value = null;

  // Files go up first; the send carries on with the note in the text. A command, shell command or side question has no use for them.
  if (draftFiles.value.length > 0 && !isShellMode.value && !isSideMode.value && parseSideQuestion(text) === null && !parseSlashCommand(draft.text)) {
    void attachDraftFiles().then((uploaded) => {
      if (uploaded) handleSend(steer);
    });
    return;
  }

  inputHistory.push(text);
  sideDraftError.value = undefined;
  sideConversation.clearError();

  const sideQuestion = parseSideQuestion(text);
  if (sideQuestion !== null || isSideMode.value) {
    handleSideSend(sideQuestion ?? text);
    return;
  }

  if (isShellMode.value) {
    handleShellSend(text);
    return;
  }

  const slashCommand = parseSlashCommand(draft.text);
  const steering = steer && showSendNow.value && !slashCommand;
  if (sessionStatus.value === "busy" && !steering) {
    // Fleet's queue holds text only. Queueing would leave the image here to ride on the next message, so keep both.
    if (pendingAttachments.value.length > 0 && !slashCommand) {
      sideDraftError.value = "Images can't wait in the queue yet. Send now with Ctrl+Enter, or send once the turn ends.";
      return;
    }
    queueDraft(
      draft.text,
      slashCommand ? text : formatTerminalContext(terminalContexts.value, tidyPrompt(draft.text)),
      slashCommand
        ? { kind: "command", command: slashCommand.command, arguments: slashCommand.args || undefined, ...queueChoices() }
        : { kind: "prompt", ...queueChoices() },
    );
    clearTerminalContexts();
    void nextTick(() => {
      resizeTextarea();
      textareaRef.value?.focus();
    });
    return;
  }

  if (!sendCurrentDraft(steering)) {
    return;
  }

  optimisticBusy.value = true;
  emit("promptSent");
  trackAction(steering ? "session.prompt.steer" : "session.prompt", props.sessionId);

  void nextTick(() => {
    resizeTextarea();
    textareaRef.value?.focus();
  });
}

/**
 * Shell mode's Enter. A command runs between turns: one typed while the agent works waits in the queue with the
 * prompts, since OpenCode won't run one during a turn and OpenCode 2 would steer its output into the turn.
 */
function handleShellSend(text: string): void {
  if (!shellDraftCommand(text)) {
    return;
  }

  trackAction("session.shell", props.sessionId);
  if (sessionStatus.value === "busy") {
    queueDraft(draft.text, text, { kind: "shell" });
  } else {
    void runShellDraft();
  }

  void nextTick(() => {
    resizeTextarea();
    textareaRef.value?.focus();
  });
}

function handleKeydown(event: KeyboardEvent): void {
  if (isDisabled.value) {
    return;
  }

  if (handleOfferKey(event)) return;

  // --- Input history popup handling ---
  if (inputHistory.isOpen.value) {
    if (event.key === "ArrowUp") {
      event.preventDefault();
      inputHistory.moveDown();
      void nextTick(() => { historyEl.value?.querySelector('.input-history__item--selected')?.scrollIntoView({ block: 'nearest' }); });
      return;
    }
    if (event.key === "ArrowDown") {
      event.preventDefault();
      inputHistory.moveUp();
      void nextTick(() => { historyEl.value?.querySelector('.input-history__item--selected')?.scrollIntoView({ block: 'nearest' }); });
      return;
    }
    if (event.key === "Enter") {
      event.preventDefault();
      const selected = inputHistory.confirm();
      if (selected !== undefined) {
        setText(selected);
        void nextTick(() => resizeTextarea());
      }
      return;
    }
    if (event.key === "Escape") {
      event.preventDefault();
      inputHistory.close();
      return;
    }
    // Any other key closes history and falls through
    inputHistory.close();
  }

  // Open history when pressing ArrowUp in an empty textarea
  if (event.key === "ArrowUp" && !draft.text.trim()) {
    event.preventDefault();
    inputHistory.open();
    void nextTick(() => { if (historyEl.value) historyEl.value.scrollTop = historyEl.value.scrollHeight; });
    return;
  }

  // Escape leaves shell mode: the `!` goes, and what was typed stays as a prompt.
  if (event.key === "Escape" && isShellMode.value) {
    event.preventDefault();
    setText(draft.text.slice(1));
    return;
  }

  if (handleReferenceKey(event)) {
    return;
  }

  // A `$` that names no skill ("costs $5") is text: the list only says so, and Enter still sends.
  const autocompleteWasOpen = hasValidSessionId.value && autocomplete.isOpen.value
    && !(autocomplete.isSkillOpen.value && autocomplete.items.value.length === 0 && !autocomplete.isLoading.value);

  if (hasValidSessionId.value) {
    autocomplete.onKeyDown(event);

    if (autocompleteWasOpen && ["Enter", "Tab", "Escape"].includes(event.key)) {
      return;
    }
  }

  if (event.key !== "Enter") {
    return;
  }

  if (event.shiftKey) {
    return; // Shift+Enter inserts a newline
  }

  // On mobile, Enter inserts a newline; user taps the Send button to submit
  if (isMobile.value) {
    return;
  }

  event.preventDefault();
  // Ctrl+Enter (Cmd+Enter) is the other choice to Enter: it queues where Enter steers (OpenCode 2), and steers
  // where Enter queues.
  const modifier = event.ctrlKey || event.metaKey;
  handleSend(steersByDefault.value ? !modifier : modifier);
}
</script>

<template>
  <section
    ref="composer"
    class="composer"
    aria-label="Message composer"
  >
    <ErrorNote
      v-if="sendError || pasteError"
      data-testid="send-prompt-error"
      class="composer-error"
      :message="sendError || pasteError"
    />

    <RepeatPromptHint :repeat="repeat" />

    <BackgroundStrip :session-id="sessionId" />

    <ModComposerBand
      :session-id="sessionId"
      surface="desktop"
    />

    <QueuedMessages
      v-if="queue.length > 0"
      :items="queue"
      :can-send-now="canSendQueuedNow"
      @send-now="sendQueuedNow"
      @remove="removeQueuedAt"
    />

    <div
      v-if="pasteOffer"
      class="paste-offer"
      role="group"
      aria-label="Large paste"
      data-testid="paste-offer"
    >
      <span class="paste-offer__what">{{ describePaste(pasteOffer.text) }}</span>
      <button
        type="button"
        class="paste-offer__choice"
        :class="{ 'paste-offer__choice--active': pasteOffer.choice === 'attach' }"
        data-testid="paste-offer-attach"
        @mousedown.prevent
        @click="chooseOffer('attach')"
      >
        Attach as file <kbd>Enter</kbd>
      </button>
      <button
        type="button"
        class="paste-offer__choice"
        :class="{ 'paste-offer__choice--active': pasteOffer.choice === 'text' }"
        data-testid="paste-offer-text"
        @mousedown.prevent
        @click="chooseOffer('text')"
      >
        Paste as text <kbd>Esc</kbd>
      </button>
    </div>

    <div class="composer-slim">
      <div
        v-if="changeCounts"
        class="composer-above"
      >
        <Button
          variant="outline"
          size="sm"
          class="composer-changes rounded-full"
          data-testid="composer-changes-chip"
          :aria-label="`Changes: ${changeCounts.additions} lines added, ${changeCounts.deletions} removed. Open Changes`"
          @click="openChanges"
        >
          <span>Changes</span>
          <span class="composer-changes__add">+{{ changeCounts.additions }}</span>
          <span class="composer-changes__del">−{{ changeCounts.deletions }}</span>
        </Button>
      </div>

      <div
        class="composer-pill"
        :class="{ 'composer-pill--shell': isShellMode, 'composer-pill--side': isSideMode, 'composer-pill--dragging': isDragging }"
        data-notice-avoid
        @dragover="handleDragOver"
        @dragleave="handleDragLeave"
        @drop="handleDrop"
      >
      <AutocompletePopup
        :open="hasValidSessionId && autocomplete.isOpen.value"
        :items="hasValidSessionId ? autocomplete.items.value : []"
        :is-loading="hasValidSessionId ? autocomplete.isLoading.value : false"
        :selected-value="hasValidSessionId ? autocomplete.selectedValue.value : null"
        :error="hasValidSessionId ? autocomplete.error.value : undefined"
        :on-select="autocomplete.onSelect"
        :on-open-folder="autocomplete.onOpenFolder"
        :query="autocomplete.query.value"
        :skill-hint="skillHint"
        :empty-text="autocomplete.isSkillOpen.value ? `No skill named “${autocomplete.query.value}”. It stays as text.` : undefined"
        :session-note="supportsFleetTools
          ? 'The agent gets a link to the session, not a copy, and reads what it needs.'
          : 'The agent gets the session\'s title and a recap of where it stands, not a copy.'"
      />

      <div
        v-if="inputHistory.isOpen.value"
        ref="historyEl"
        class="input-history"
        role="listbox"
        aria-label="Message history"
      >
        <button
          v-for="(entry, revIdx) in [...inputHistory.entries.value].reverse()"
          :key="revIdx"
          type="button"
          role="option"
          class="input-history__item"
          :class="{ 'input-history__item--selected': (inputHistory.entries.value.length - 1 - revIdx) === inputHistory.selectedIndex.value }"
          :aria-selected="(inputHistory.entries.value.length - 1 - revIdx) === inputHistory.selectedIndex.value"
          @mousedown.prevent="() => { setText(entry); inputHistory.close(); void nextTick(() => resizeTextarea()); }"
          @mouseenter="inputHistory.selectedIndex.value = inputHistory.entries.value.length - 1 - revIdx"
        >
          {{ entry }}
        </button>
      </div>
      <div
        v-if="pendingAttachments.length > 0 || draftFiles.length > 0"
        class="attachment-strip"
      >
        <ImageAttachmentChips
          :attachments="pendingAttachments"
          @remove="removeAttachment"
        />
        <div
          v-for="file in draftFiles"
          :key="file.id"
          class="attachment-chip attachment-chip--file"
          data-testid="draft-file-chip"
        >
          <span class="attachment-chip__ext">{{ fileExtensionLabel(file.name) }}</span>
          <span class="attachment-chip__file-name">{{ file.name }}</span>
          <span class="attachment-chip__size">{{ describeDraftFile(file.size, file.lines) }}</span>
          <button
            type="button"
            class="attachment-chip__remove"
            :title="`Remove ${file.name}`"
            :disabled="isUploading"
            @click="removeFile(file.id)"
          >
            <X class="attachment-chip__remove-icon" />
          </button>
        </div>
      </div>
      <div
        v-if="terminalContexts.length > 0"
        class="terminal-context-strip"
        aria-label="Terminal lines in this message"
      >
        <span
          v-for="context in terminalContexts"
          :key="context.id"
          class="terminal-context-chip"
          :title="context.text"
        >
          <SquareTerminal
            class="terminal-context-chip__icon"
            aria-hidden="true"
          />
          <span>{{ context.label }}</span>
          <span class="terminal-context-chip__range">{{ terminalLineRange(context.from, context.to) }}</span>
          <button
            type="button"
            class="terminal-context-chip__remove"
            :aria-label="`Remove ${context.label} ${terminalLineRange(context.from, context.to)}`"
            @click="removeTerminalContext(context.id)"
          >
            <X
              class="terminal-context-chip__remove-icon"
              aria-hidden="true"
            />
          </button>
        </span>
      </div>
      <input
        ref="fileInput"
        type="file"
        multiple
        class="sr-only"
        aria-label="Attach files"
        tabindex="-1"
        @change="handleFileInput"
      >

        <div class="composer-pill__row">
          <span
            v-if="isSideMode"
            class="composer-side-mode"
            data-testid="composer-side-mode"
            title="Goes to the side conversation above, not the session. Close it to talk to the session again."
          >
            <MessageCircleQuestionMark
              class="composer-side-mode__icon"
              aria-hidden="true"
            />
            <span>btw</span>
          </span>
          <Button
            v-else
            variant="toolbar-icon"
            size="toolbar"
            class="composer-attach"
            title="Attach files"
            aria-label="Attach files"
            :disabled="isDisabled"
            @click="fileInputRef?.click()"
          >
            <Plus class="size-4" />
          </Button>

      <div
        class="composer-input"
        :class="{ 'composer-input--shell': isShellMode }"
      >
        <ReferenceMirror
          ref="mirror"
          test-id="prompt-references"
          :segments="draftSegments"
          :textarea="textareaRef"
        />
        <textarea
          ref="textarea"
          class="composer-frame__textarea"
          dir="auto"
          data-testid="prompt-input"
          :data-escape-interrupts="hasValidSessionId ? '' : undefined"
          aria-label="Message"
          :aria-controls="hasValidSessionId && autocomplete.activeOptionId.value ? AUTOCOMPLETE_LISTBOX_ID : undefined"
          :aria-activedescendant="hasValidSessionId ? autocomplete.activeOptionId.value : undefined"
          :value="draft.text"
          :disabled="isDisabled"
          rows="1"
          :placeholder="placeholder"
          @input="handleInput"
          @keydown="handleKeydown"
          @keyup="handleCursorPositionChange"
          @click="handleCursorPositionChange"
          @scroll="syncMirror"
          @paste="handlePaste"
        />
      </div>

          <Button
            v-if="offerSendNowButton"
            variant="outline"
            size="sm"
            class="composer-send-now"
            :data-testid="steersByDefault ? 'prompt-queue-button' : 'prompt-send-now-button'"
            :title="steersByDefault
              ? 'Queue (Ctrl+Enter): sent when the agent finishes'
              : 'Send now (Ctrl+Enter): the agent reads it at its next step, without waiting for the turn to end'"
            :disabled="isDisabled || !hasContent"
            @click="handleSend(!steersByDefault)"
          >
            <ListEnd
              v-if="steersByDefault"
              class="size-3.5"
              aria-hidden="true"
            />
            <CornerDownRight
              v-else
              class="size-3.5"
              aria-hidden="true"
            />
            {{ steersByDefault ? "Queue" : "Send now" }}
          </Button>
          <Button
            v-if="showStop"
            variant="default"
            size="toolbar-lg"
            class="composer-frame__send composer-interrupt rounded-full"
            data-testid="prompt-stop-button"
            title="Stop (Esc): interrupt the agent"
            aria-label="Stop"
            @click="handleInterrupt"
          >
            <Square class="size-3 fill-current" />
          </Button>
          <Button
            v-else
            variant="default"
            size="toolbar-lg"
            class="composer-frame__send rounded-full"
            data-testid="prompt-send-button"
            :aria-label="isShellMode ? 'Run command' : isSideMode ? 'Ask in the side conversation' : sessionStatus === 'busy' ? (steersByDefault ? 'Send now' : 'Queue') : 'Send'"
            :title="isShellMode ? 'Run command' : isSideMode ? 'Ask in the side conversation' : sessionStatus === 'busy'
              ? (steersByDefault ? 'Send now (Enter): the agent reads it at its next step' : 'Queue (Enter): sent when the agent finishes')
              : 'Send'"
            :disabled="isDisabled || !hasContent || isUploading"
            :aria-busy="isUploading || undefined"
            @click="handleSend(steersByDefault)"
          >
            <Spinner v-if="isUploading" />
            <ArrowUp
              v-else
              class="size-3.5"
            />
          </Button>
        </div>
      </div>

      <div class="composer-under">
        <!-- A mod's status chip: at the left of this row, on the desktop (a phone has no status chips). -->
        <ModStatusChip
          v-if="!phone"
          class="composer-mod-chip"
          :session-id="sessionId"
        />
        <span
          v-if="isShellMode"
          class="composer-shell-mode"
          data-testid="composer-shell-mode"
        >
          <SquareTerminal
            class="composer-shell-mode__icon"
            aria-hidden="true"
          />
          <span class="composer-shell-mode__label">Shell command</span>
          <span class="composer-shell-mode__hint">Runs in the session's folder, no model turn · Esc for a prompt</span>
        </span>
        <template v-else-if="!isSideMode">
          <!-- Where the session runs: quiet text, not buttons. The machine only when there is more than one. -->
          <span
            v-if="machines.hasMachines"
            class="composer-where"
            :class="{ 'composer-where--quiet': !machineAnswering }"
            :title="machineAnswering ? `Runs on ${runsOn.name}` : `${runsOn.name} isn't answering`"
            data-testid="session-machine"
          >on {{ runsOn.name }}<template v-if="!machineAnswering"> · not answering</template></span>
          <span
            v-if="harnessLabel"
            class="composer-where"
            :title="props.harnessProfileName ? `Started with the ${props.harnessProfileName} profile, which it keeps` : undefined"
          ><span data-testid="session-harness-label">{{ harnessLabel }}</span><template v-if="props.harnessProfileName"> · <span data-testid="session-profile-label">{{ props.harnessProfileName }}</span></template></span>
          <AgentSelector
            v-model="selectedAgentId"
            class="composer-chip composer-chip--agent"
            :agents="agents"
            :default-label="defaultLabels.agentLabel"
            :plain-default="narrow"
            :default-description="defaultLabels.agentDescription"
          />
          <ModelSelector
            v-model="selectedModelId"
            class="composer-chip composer-chip--model"
            :models="models"
            :harness-type="selectedSession?.harnessType"
            :default-label="defaultLabels.modelLabel"
            :plain-default="narrow"
            :default-description="defaultLabels.modelDescription"
          />
          <EffortToggle
            v-if="supportsReasoning"
            v-model="selectedEffort"
            :variants="selectedModelVariants"
            :remembered-for="modelsByKey[effortModelKey]?.name"
            :note="effortMemory.note.value"
          />
          <AllowedChip
            :session-id="sessionId"
            :harness-type="selectedSession?.harnessType"
          />
        </template>
        <ContextRing :session-id="sessionId" />
      </div>
    </div>

  </section>
</template>

<style scoped>
/* The composer floats on the sheet, aligned with the reading column. */
.composer {
  flex-shrink: 0;
  padding: 4px 24px 18px;
  background: transparent;
}

/* A phone: the box takes the width (12px gutters, a hairline above it), and its row holds the chips whole. */
@media (max-width: 716px), (max-height: 500px) and (pointer: coarse) {
  .composer {
    padding: 8px 12px max(10px, env(safe-area-inset-bottom));
    border-top: 1px solid var(--border);
  }

  .composer-chip--agent {
    flex-shrink: 0;
  }

  .composer-chip--model {
    flex: 0 1 auto;
    min-width: 0;
  }

  /* The selector's own phone rule tints agent and model into boxes (made for the old in-frame toolbar). Under the pill they
     stay quiet text like the desktop's, with a touch-sized hit area. */
  .composer-under :deep(.selector-dropdown-root > .selector-btn) {
    height: 36px;
    background: transparent;
  }

  .composer-under :deep(.selector-dropdown-root > .selector-btn:active) {
    background: color-mix(in srgb, var(--text) 6%, transparent);
  }

  /* Idle, the Interrupt button is only a greyed-out icon taking room from the chips. */
  .composer-interrupt:disabled {
    display: none;
  }
}

.composer-error {
  max-width: 760px;
  margin: 0 auto 10px;
}

.composer-input {
  position: relative;
}

/* Above the mirror, which only paints the reference tints behind the text. */
.composer-input > textarea {
  position: relative;
}

/* Shell mode: the draft is a command, set in the terminal's type. */
.composer-input--shell > textarea,
.composer-input--shell > .composer-input__mirror {
  font-family: var(--font-mono-stack);
  font-size: 13px;
}

/* The slim composer: a one-line pill that grows with the text, its settings in a quiet row under it. */
.composer-slim {
  max-width: 760px;
  margin: 0 auto;
}

.composer-above {
  display: flex;
  margin: 8px 0;
}

.composer-changes {
  gap: 6px;
  height: 28px;
  padding: 0 12px;
  border-color: var(--border-strong);
  background: transparent;
  font-size: 12.5px;
  font-weight: 400;
}

.composer-changes__add {
  color: var(--diff-add-text);
}

.composer-changes__del {
  color: var(--diff-del-text);
}

.composer-pill {
  position: relative;
  border: 1px solid var(--border-strong);
  border-radius: var(--radius-composer);
  background: var(--panel-bg);
  transition: border-color var(--transition);
}

.composer-pill:focus-within {
  border-color: color-mix(in srgb, var(--accent) 55%, var(--border-strong));
}

.composer-pill--shell,
.composer-pill--shell:focus-within,
.composer-pill--side,
.composer-pill--side:focus-within {
  border-color: color-mix(in srgb, var(--accent) 70%, var(--border-strong));
}

.composer-pill--dragging {
  border-color: var(--accent);
  background: color-mix(in srgb, var(--accent) 5%, var(--panel-bg));
}

.composer-pill__row {
  display: flex;
  align-items: flex-end;
  gap: 6px;
  min-height: 44px;
  padding: 8px 8px 8px 8px;
}

.composer-pill__row > * {
  flex-shrink: 0;
}

.composer-pill__row > .composer-input {
  flex: 1 1 auto;
  min-width: 0;
}

.composer-attach {
  align-self: flex-end;
  color: var(--muted);
}

.composer-pill .composer-where {
  flex-shrink: 0;
  max-width: 14rem;
  overflow: hidden;
  padding: 0 4px;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.composer-where--quiet {
  opacity: 0.7;
}

/* The mod's chip sits at the row's left; the agent, model and context stay at the right. */
.composer-mod-chip {
  margin-right: auto;
}

.composer-side-mode {
  align-self: center;
}

.composer-pill .composer-send-now {
  align-self: center;
}

.composer-pill .composer-frame__send {
  width: 26px;
  height: 26px;
  margin: 0 0 1px;
  padding: 0;
  align-self: flex-end;
}

.composer-pill .composer-frame__textarea {
  display: block;
  width: 100%;
  min-height: 28px;
  max-height: 180px;
  padding: 4px 0;
  border: none;
  background: transparent;
  color: var(--text);
  resize: none;
  outline: none;
  font-size: 14px;
  line-height: 20px;
}

.composer-pill .composer-frame__textarea::placeholder {
  color: var(--muted);
}

.composer-pill .attachment-strip,
.composer-pill .terminal-context-strip {
  padding: 10px 12px 0;
}

/* The pill's border shows focus; the global ring would draw a second line around the text inside it. */
@layer base {
  .composer-pill .composer-frame__textarea:focus-visible {
    border-color: transparent !important;
    box-shadow: none !important;
  }
}

/* What the box sends with: agent, model, effort and the context, as quiet text under it. */
.composer-under {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: flex-end;
  gap: 2px 4px;
  margin-top: 6px;
  color: var(--muted);
  font-size: 12px;
}

.composer-side-mode {
  display: inline-flex;
  flex-shrink: 0;
  align-items: center;
  gap: 5px;
  height: 24px;
  padding: 0 8px;
  border-radius: var(--radius-btn);
  background: var(--accent-dim);
  color: var(--accent-text);
  font-size: 12px;
  font-weight: 600;
}

.composer-side-mode__icon {
  width: 13px;
  height: 13px;
}

.composer-shell-mode {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  min-width: 0;
  padding: 0 6px;
  color: var(--muted);
  font-size: 12px;
}

.composer-shell-mode__icon {
  width: 14px;
  height: 14px;
  flex-shrink: 0;
  color: var(--accent);
}

.composer-shell-mode__label {
  flex-shrink: 0;
  color: var(--text);
  font-weight: 500;
}

.composer-shell-mode__hint {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.input-history {
  position: absolute;
  bottom: 100%;
  left: 0;
  right: 0;
  max-height: 260px;
  overflow-y: auto;
  border: 1px solid var(--border);
  border-bottom: none;
  border-radius: calc(var(--radius-panel) + 2px) calc(var(--radius-panel) + 2px) 0 0;
  background: var(--card-bg);
  z-index: 20;
  box-shadow: 0 -4px 16px rgba(0, 0, 0, 0.25);
}

.input-history__item {
  display: block;
  width: 100%;
  padding: 8px 16px;
  border: none;
  background: transparent;
  color: var(--text);
  font-size: 12px;
  line-height: 1.4;
  text-align: left;
  cursor: pointer;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.input-history__item--selected {
  background: color-mix(in srgb, var(--accent) 18%, transparent);
}

.input-history__item:hover {
  background: color-mix(in srgb, var(--accent) 12%, transparent);
}

.composer-send-now {
  height: 32px;
  padding: 0 10px;
  font-size: 12px;
}

.terminal-context-strip {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
  padding: 8px 12px 2px;
}

.terminal-context-chip {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  height: 24px;
  padding: 0 4px 0 8px;
  border-radius: calc(var(--radius-btn) - 1px);
  background: var(--accent-dim);
  color: var(--accent-text);
  font-size: 12px;
  font-weight: 500;
}

.terminal-context-chip__icon {
  width: 12px;
  height: 12px;
}

.terminal-context-chip__range {
  font-family: var(--font-mono-stack);
  font-size: 11px;
  opacity: 0.85;
}

.terminal-context-chip__remove {
  display: inline-grid;
  place-items: center;
  width: 18px;
  height: 18px;
  padding: 0;
  border: none;
  border-radius: 4px;
  background: transparent;
  color: inherit;
  opacity: 0.7;
  cursor: pointer;
  transition: opacity var(--transition), background-color var(--transition);
}

.terminal-context-chip__remove:hover {
  opacity: 1;
  background: color-mix(in srgb, var(--accent) 18%, transparent);
}

.terminal-context-chip__remove:focus-visible {
  outline: 2px solid var(--accent);
  outline-offset: 1px;
  opacity: 1;
}

.terminal-context-chip__remove-icon {
  width: 11px;
  height: 11px;
}

.attachment-strip {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  padding: 8px 12px 4px;
}

.attachment-chip {
  display: inline-flex;
  flex-direction: column;
  align-items: center;
  gap: 4px;
  padding: 6px;
  border: 1px solid var(--border);
  border-radius: var(--radius-btn);
  background: var(--panel-bg);
  font-size: 11px;
  color: var(--text);
  position: relative;
}

.attachment-chip__remove {
  position: absolute;
  top: 4px;
  right: 4px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 18px;
  height: 18px;
  padding: 0;
  border: none;
  border-radius: 50%;
  background: rgba(0, 0, 0, 0.6);
  color: #fff;
  cursor: pointer;
  opacity: 0;
  transition: opacity var(--transition);
}

.attachment-chip:hover .attachment-chip__remove {
  opacity: 1;
}

.attachment-chip__remove:hover {
  background: rgba(220, 38, 38, 0.8);
}

.paste-offer {
  display: flex;
  align-items: center;
  align-self: center;
  gap: 4px;
  margin-bottom: 6px;
  padding: 3px;
  border: 1px solid var(--border);
  border-radius: 999px;
  background: var(--panel-bg);
  font-size: 12px;
}

.paste-offer__what {
  padding: 0 8px;
  color: var(--muted);
}

.paste-offer__choice {
  padding: 3px 10px;
  border: none;
  border-radius: 999px;
  background: transparent;
  font-size: 12px;
  color: var(--text);
  cursor: pointer;
}

.paste-offer__choice--active {
  background: var(--accent);
  color: var(--primary-foreground);
}

.paste-offer__choice kbd {
  margin-left: 4px;
  font-family: inherit;
  font-size: 10px;
  opacity: 0.6;
}

.attachment-chip--file {
  flex-direction: row;
  gap: 8px;
  padding: 4px 8px;
}

.attachment-chip__ext {
  padding: 0 4px;
  border: 1px solid var(--border);
  border-radius: 3px;
  font-family: var(--font-mono, monospace);
  font-size: 9px;
  color: var(--muted);
}

.attachment-chip__file-name {
  max-width: 200px;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.attachment-chip__size {
  color: var(--muted);
  font-size: 10px;
}

.attachment-chip--file .attachment-chip__remove {
  position: static;
  width: 14px;
  height: 14px;
  background: transparent;
  color: var(--muted);
  opacity: 1;
}

.attachment-chip--file .attachment-chip__remove:hover {
  background: transparent;
  color: var(--text);
}

.attachment-chip__remove-icon {
  width: 12px;
  height: 12px;
}

.sr-only {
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
</style>
