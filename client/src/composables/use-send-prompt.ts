import { randomId } from "@/lib/random-id";
import { draftAfterRefusal } from "@/lib/refused-draft";
import { computed, reactive, readonly, shallowRef } from "vue";
import type { SessionListItem } from "@/api/client";
import type { components } from "@/api/generated/schema";
import { useAgents } from "@/composables/use-agents";
import { useDraftState, type EffortLevel } from "@/composables/use-draft-state";
import { useModels } from "@/composables/use-models";
import type { AccumulatedMessage, ImageAttachment } from "@/lib/client-types";
import { effortToSend } from "@/lib/effort-memory";
import { modelFromKey } from "@/lib/agent-model-choice";
import { diagLog } from "@/lib/message-diagnostics";
import { sessionReferencesIn, stripSessionReferences, type SessionReference } from "@/lib/session-references";
import { sessionSkillNames, skillNamesIn } from "@/lib/skill-mentions";
import { modelPickerKey, useModelPickerStore } from "@/stores/model-picker";
import { useSessionsStore } from "@/stores/sessions";
import { useMachineTarget } from "@/lib/machine-target";
import { tidyPrompt } from "@/lib/prompt-text";

export interface SentPromptImage {
  url: string;
  filename: string;
}

export interface SentPromptMessage {
  id: string;
  correlationId: string;
  eventId?: number;
  serverMessageId?: string;
  status: "pending" | "confirmed" | "needs_retry";
  body: string;
  createdAt: number;
  agentId: string;
  agentName: string;
  modelId: string;
  modelName: string;
  effort: EffortLevel;
  images: SentPromptImage[];
  /** Sent into a running turn (steered) rather than after it. */
  steered?: boolean;
  /** Sessions picked from the `@` list whose tokens are in the body: shown as chips. */
  sessionReferences?: SessionReference[];
}

const sentPromptRegistry = reactive<Record<string, SentPromptMessage[]>>({});
const pendingPromptRegistry = reactive<Record<string, number>>({});
const promptConfirmationTimers = new Map<string, ReturnType<typeof setTimeout>>();
const PROMPT_CONFIRMATION_TIMEOUT_MS = 15_000;

function buildPromptTimerKey(sessionId: string, correlationId: string): string {
  return `${sessionId}:${correlationId}`;
}

function ensureSentPrompts(sessionId: string): SentPromptMessage[] {
  const existingPrompts = sentPromptRegistry[sessionId];
  if (existingPrompts) {
    return existingPrompts;
  }

  const prompts: SentPromptMessage[] = [];
  sentPromptRegistry[sessionId] = prompts;
  return prompts;
}

function ensurePendingPromptCount(sessionId: string): number {
  const existingCount = pendingPromptRegistry[sessionId];
  if (typeof existingCount === "number") {
    return existingCount;
  }

  pendingPromptRegistry[sessionId] = 0;
  return 0;
}

function removeSentPromptByCorrelationId(sessionId: string, correlationId: string): void {
  const prompts = sentPromptRegistry[sessionId];
  if (!prompts) {
    return;
  }

  const promptIndex = prompts.findIndex((prompt) => prompt.correlationId === correlationId);
  if (promptIndex >= 0) {
    clearPromptConfirmationTimeout(sessionId, correlationId);
    prompts.splice(promptIndex, 1);
  }
}

function clearPromptConfirmationTimeout(sessionId: string, correlationId: string): void {
  const timerKey = buildPromptTimerKey(sessionId, correlationId);
  const timer = promptConfirmationTimers.get(timerKey);
  if (!timer) {
    return;
  }

  clearTimeout(timer);
  promptConfirmationTimers.delete(timerKey);
}

function schedulePromptConfirmationTimeout(sessionId: string, correlationId: string): void {
  clearPromptConfirmationTimeout(sessionId, correlationId);

  const timerKey = buildPromptTimerKey(sessionId, correlationId);
  promptConfirmationTimers.set(timerKey, setTimeout(() => {
    promptConfirmationTimers.delete(timerKey);

    const prompts = sentPromptRegistry[sessionId];
    const prompt = prompts?.find((item) => item.correlationId === correlationId);
    if (!prompt || prompt.status === "confirmed") {
      return;
    }

    if (prompt.status === "pending") {
      decrementPendingPrompts(sessionId);
    }

    prompt.status = "needs_retry";
  }, PROMPT_CONFIRMATION_TIMEOUT_MS));
}

/**
 * Called for prompts leaving the registry without going through confirmSentPrompt.
 * A prompt still pending stops counting as pending here; otherwise its late
 * confirmation finds nothing to confirm and the count never returns to zero.
 */
function releaseRemovedPrompts(sessionId: string, removed: readonly SentPromptMessage[]): void {
  for (const prompt of removed) {
    clearPromptConfirmationTimeout(sessionId, prompt.correlationId);
    if (prompt.status === "pending") {
      decrementPendingPrompts(sessionId);
    }
  }
}

export function clearSentPrompts(sessionId: string): void {
  const existing = sentPromptRegistry[sessionId];
  if (existing && existing.length > 0) {
    diagLog("prompt.clear", `clearing ${existing.length} optimistic prompt(s)`, {
      sessionId,
      prompts: existing.map((p) => ({ id: p.id, bodySnippet: p.body.slice(0, 60) })),
    });
  }
  releaseRemovedPrompts(sessionId, existing ?? []);
  delete sentPromptRegistry[sessionId];
}

export function incrementPendingPrompts(sessionId: string): void {
  pendingPromptRegistry[sessionId] = (pendingPromptRegistry[sessionId] ?? 0) + 1;
}

export function decrementPendingPrompts(sessionId: string): void {
  const nextCount = (pendingPromptRegistry[sessionId] ?? 0) - 1;
  if (nextCount > 0) {
    pendingPromptRegistry[sessionId] = nextCount;
    return;
  }

  delete pendingPromptRegistry[sessionId];
}

export function clearPendingPrompts(sessionId: string): void {
  delete pendingPromptRegistry[sessionId];
}

/** Read-only snapshot of prompt tracking, for E2E failure diagnostics. */
export function getPromptTrackingState(): {
  sent: Record<string, Array<Pick<SentPromptMessage, "id" | "correlationId" | "status" | "body">>>;
  pending: Record<string, number>;
} {
  return {
    sent: Object.fromEntries(
      Object.entries(sentPromptRegistry).map(([sessionId, prompts]) => [
        sessionId,
        prompts.map(({ id, correlationId, status, body }) => ({ id, correlationId, status, body })),
      ]),
    ),
    pending: { ...pendingPromptRegistry },
  };
}

/**
 * What a delivered user message matches a sent prompt by: its text, or "" for a message that is only pictures (a
 * pasted screenshot sent with nothing typed), which a prompt with an empty body matches. Undefined while the message
 * has neither yet: its parts can come after it, and a sent prompt must not give way to an empty bubble.
 */
function deliveredPromptKey(message: AccumulatedMessage): string | undefined {
  // A message with @ sessions came back with Fleet's block for the agent after what was typed.
  const text = tidyPrompt(stripSessionReferences(message.parts
    .filter((part): part is Extract<AccumulatedMessage["parts"][number], { type: "text" }> => part.type === "text")
    .map((part) => part.text)
    .join("\n\n")));

  if (text) {
    return text;
  }

  return message.parts.some((part) => part.type === "file" && part.mime.startsWith("image/")) ? "" : undefined;
}

function buildDeliveredPromptCounts(messages: readonly AccumulatedMessage[]): Map<string, number> {
  const deliveredPromptCounts = new Map<string, number>();

  for (const message of messages) {
    if (message.role !== "user") {
      continue;
    }

    const key = deliveredPromptKey(message);
    if (key === undefined) {
      continue;
    }

    deliveredPromptCounts.set(key, (deliveredPromptCounts.get(key) ?? 0) + 1);
  }

  return deliveredPromptCounts;
}

/**
 * User messages the session already had while no prompt was in flight. The matching by text
 * fallback must not count them as the delivery of a prompt sent since.
 */
const baselineUserMessageIds = new Map<string, Set<string>>();

export function reconcileSentPrompts(sessionId: string, messages: readonly AccumulatedMessage[]): void {
  const prompts = sentPromptRegistry[sessionId];
  if (!prompts || prompts.length === 0) {
    baselineUserMessageIds.set(
      sessionId,
      new Set(messages.filter((message) => message.role === "user").map((message) => message.messageId)),
    );
    return;
  }
  const baseline = baselineUserMessageIds.get(sessionId);
  messages = baseline ? messages.filter((message) => message.role !== "user" || !baseline.has(message.messageId)) : messages;

  const deliveredPromptIds = new Set(
    messages
      .filter((message) => message.role === "user")
      .map((message) => message.messageId),
  );

  const remainingAfterIdMatch = prompts.filter((prompt) => !deliveredPromptIds.has(prompt.id));
  if (remainingAfterIdMatch.length !== prompts.length) {
    releaseRemovedPrompts(sessionId, prompts.filter((prompt) => deliveredPromptIds.has(prompt.id)));

    diagLog("prompt.reconcile", `removed ${prompts.length - remainingAfterIdMatch.length} optimistic prompt(s) by id`, {
      sessionId,
      removedPromptIds: prompts
        .filter((prompt) => deliveredPromptIds.has(prompt.id))
        .map((prompt) => prompt.id),
    });

    if (remainingAfterIdMatch.length === 0) {
      delete sentPromptRegistry[sessionId];
      return;
    }

    sentPromptRegistry[sessionId] = remainingAfterIdMatch;
    return;
  }

  const deliveredPromptCounts = buildDeliveredPromptCounts(messages);
  let unmatchedDeliveredPromptCount = 0;

  for (const message of messages) {
    if (message.role !== "user") {
      continue;
    }

    // Only count user messages that have their text or pictures as "delivered".
    // Messages that arrived via message.updated but haven't received their
    // message.part.updated yet have empty parts and must NOT be counted —
    // otherwise the optimistic prompt is removed before the delivered
    // message has anything, causing a blank bubble.
    if (deliveredPromptKey(message) !== undefined) {
      unmatchedDeliveredPromptCount += 1;
    }
  }

  const remainingPrompts = prompts.filter((prompt) => {
    const deliveredCount = deliveredPromptCounts.get(prompt.body) ?? 0;
    if (deliveredCount > 0) {
      deliveredPromptCounts.set(prompt.body, deliveredCount - 1);
      unmatchedDeliveredPromptCount -= 1;
      return false;
    }

    if (unmatchedDeliveredPromptCount > 0) {
      unmatchedDeliveredPromptCount -= 1;
      return false;
    }

    return true;
  });

  if (remainingPrompts.length < prompts.length) {
    releaseRemovedPrompts(sessionId, prompts.filter((prompt) => !remainingPrompts.includes(prompt)));

    diagLog("prompt.reconcile", `removed ${prompts.length - remainingPrompts.length} of ${prompts.length} optimistic prompt(s)`, {
      sessionId,
      totalUserMessages: messages.filter((m) => m.role === "user").length,
      userMessagesWithText: messages.filter((m) => m.role === "user" && m.parts.some((p) => p.type === "text" && p.text.trim().length > 0)).length,
      remaining: remainingPrompts.length,
    });
  }

  if (remainingPrompts.length === prompts.length) {
    return;
  }

  if (remainingPrompts.length === 0) {
    delete sentPromptRegistry[sessionId];
    return;
  }

  sentPromptRegistry[sessionId] = remainingPrompts;
}

export interface ConfirmSentPromptOptions {
  correlationId?: string;
  eventId?: number | null;
  serverMessageId?: string;
}

export function confirmSentPrompt(sessionId: string, options: ConfirmSentPromptOptions): void {
  const prompts = sentPromptRegistry[sessionId];
  if (!prompts || prompts.length === 0) {
    return;
  }

  const prompt = prompts.find((candidate) => {
    if (options.correlationId && candidate.correlationId === options.correlationId) {
      return true;
    }

    return Boolean(options.serverMessageId && candidate.id === options.serverMessageId);
  });

  if (!prompt) {
    return;
  }

  if (prompt.status !== "confirmed") {
    decrementPendingPrompts(sessionId);
  }

  if (options.correlationId && prompt.correlationId !== options.correlationId) {
    clearPromptConfirmationTimeout(sessionId, prompt.correlationId);
    prompt.correlationId = options.correlationId;
  }

  clearPromptConfirmationTimeout(sessionId, prompt.correlationId);
  prompt.status = "confirmed";

  if (typeof options.eventId === "number") {
    prompt.eventId = options.eventId;
  }

  if (options.serverMessageId) {
    prompt.serverMessageId = options.serverMessageId;
    prompt.id = options.serverMessageId;
  }
}

/**
 * Shows a message the server was given another way (a new session's first message, sent by the
 * create request) as sent, so the session page has it before the session's history loads. It is
 * reconciled against that history like any other sent prompt, so it never shows twice.
 */
export function seedSentPrompt(
  sessionId: string,
  body: string,
  createdAt: number = Date.now(),
  sessionReferences: readonly SessionReference[] = [],
  images: readonly SentPromptImage[] = [],
): void {
  const text = tidyPrompt(body);
  if (!text) {
    return;
  }

  const correlationId = `prompt-${randomId().replaceAll("-", "")}`;
  ensureSentPrompts(sessionId).push({
    id: `user-${randomId().replaceAll("-", "")}`,
    correlationId,
    status: "pending",
    body: text,
    createdAt,
    agentId: "",
    agentName: "",
    modelId: "",
    modelName: "",
    effort: "",
    images: [...images],
    ...(sessionReferences.length > 0 ? { sessionReferences: [...sessionReferences] } : {}),
  });
  incrementPendingPrompts(sessionId);
  schedulePromptConfirmationTimeout(sessionId, correlationId);
}

/**
 * Shows a prompt the server has already taken, under the id it stored it with, until the conversation has it: a side
 * question (`/btw`), which goes to a session the page only learns of from the answer.
 */
export function showSentPrompt(sessionId: string, prompt: { id: string; correlationId: string; body: string }): void {
  const text = prompt.body.trim();
  if (!text) {
    return;
  }

  ensureSentPrompts(sessionId).push({
    id: prompt.id,
    correlationId: prompt.correlationId,
    serverMessageId: prompt.id,
    status: "confirmed",
    body: text,
    createdAt: Date.now(),
    agentId: "",
    agentName: "",
    modelId: "",
    modelName: "",
    effort: "",
    images: [],
  });
}

export function useSentPrompts(sessionId: string) {
  ensureSentPrompts(sessionId);
  ensurePendingPromptCount(sessionId);

  const sentPrompts = computed(() => [...(sentPromptRegistry[sessionId] ?? [])]);
  const hasPendingPrompts = computed(() => (pendingPromptRegistry[sessionId] ?? 0) > 0);

  return {
    sentPrompts,
    hasPendingPrompts,
  };
}

interface BackendSendPromptRequest {
  text: string;
  agent?: string;
  model?: { providerID: string; modelID: string };
  attachments?: ImageAttachment[];
  userMessageId?: string;
  correlationId: string;
  effort?: string;
  /** "steer": into the running turn, at the agent's next step. Left out, the prompt is a turn of its own. */
  delivery?: "steer";
  /** Sessions picked from the `@` list, by the token each left in the text. */
  sessionReferences?: { token: string; sessionId: string }[];
  /** The skills the text's `$` tokens name, in order; the harness decides how each reaches the agent. */
  skills?: string[];
}

export interface SendPromptOptions {
  /** Send into the running turn instead of waiting for it to end; only for a harness that supports steering. */
  steer?: boolean;
  /**
   * Called when the server refuses the prompt or it never gets there, after the typed text is back in the composer:
   * for whatever else the caller cleared when it sent (images, terminal lines).
   */
  onRefused?: () => void;
}

/** How the session was shown before a send marked it working, to put back if the server refuses the prompt. */
export type SessionStatusBeforeSend = Pick<SessionListItem, "activityStatus" | "lifecycleStatus" | "sessionStatus">;

interface BackendSendPromptResponse {
  eventId?: number | null;
  correlationId?: string;
}

/**
 * What the server said when it refused a prompt. The API client has already read the body into `error` (parsed when it
 * was JSON), so the response's own body is used up by then.
 */
export function readPromptErrorMessage(error: unknown, response: Response): string {
  if (typeof error === "string" && error.trim().length > 0) {
    return error.trim();
  }

  if (error && typeof error === "object") {
    const body = error as Record<string, unknown>;
    for (const field of ["error", "detail", "title"]) {
      const value = body[field];
      if (typeof value === "string" && value.trim().length > 0) {
        return value;
      }
    }
  }

  return `HTTP ${response.status}`;
}

export function useSendPrompt(sessionId: string) {
  const { api } = useMachineTarget();
  const sessionsStore = useSessionsStore();
  const modelPicker = useModelPickerStore();
  const { defaultAgentId, agentsById } = useAgents(sessionId);
  const { defaultModelKey, modelsByKey } = useModels(sessionId);
  const sendError = shallowRef<string | undefined>(undefined);
  const { draft, setText, resetText } = useDraftState(sessionId, {
    agentId: "",
    modelId: "",
  });

  const selectedSession = computed(() => {
    return sessionsStore.sessionById(sessionId);
  });

  const sentPrompts = computed(() => sentPromptRegistry[sessionId] ?? []);
  const canSend = computed(() => {
    const session = selectedSession.value;
    if (!session) {
      return true;
    }

    if (session.retentionStatus === "archived") {
      return false;
    }

    if (session.capabilities) {
      return session.capabilities.canPrompt;
    }

    return session.lifecycleStatus === "running";
  });

  async function postPrompt(request: BackendSendPromptRequest, onRefused: () => void, before?: SessionStatusBeforeSend): Promise<void> {
    try {
      const { data, error, response } = await api.POST("/api/sessions/{id}/prompt", {
        params: {
          path: { id: sessionId },
        },
        body: request as components["schemas"]["SendPromptApiRequest"],
      });

      if (error || !response.ok) {
        throw new Error(readPromptErrorMessage(error, response));
      }

      const receipt = data as unknown as BackendSendPromptResponse;
      confirmSentPrompt(sessionId, {
        correlationId: receipt.correlationId ?? request.correlationId,
        eventId: receipt.eventId,
      });

      sendError.value = undefined;
      // Sent with, not just browsed, and taken: this is what Recent lists.
      const harnessType = selectedSession.value?.harnessType;
      if (request.model && harnessType) {
        void modelPicker.recordRecent(modelPickerKey(harnessType, request.model.providerID, request.model.modelID));
      }
    } catch (caughtError) {
      removeSentPromptByCorrelationId(sessionId, request.correlationId);
      decrementPendingPrompts(sessionId);
      // Nothing started, so no status event will come to undo the working it was shown as.
      if (before && selectedSession.value?.activityStatus === "busy") {
        Object.assign(selectedSession.value, before);
      }
      const message = caughtError instanceof Error ? caughtError.message : "Failed to send prompt";
      sendError.value = message;
      console.error("Failed to send prompt", caughtError);
      onRefused();
    }
  }

  /**
   * Sends the composer draft, or `overrideText` when re-sending a prompt whose turn failed or sending a queued one now.
   * An override leaves the draft alone: the user may well have started typing something else.
   * The draft clears at once and comes back if the server refuses it, unless something new was typed meanwhile.
   */
  function sendPrompt(attachments?: ImageAttachment[], overrideText?: string, options?: SendPromptOptions): boolean {
    if (!canSend.value) {
      return false;
    }

    const isRetry = typeof overrideText === "string";
    const typed = draft.text;
    const body = tidyPrompt(isRetry ? overrideText : typed);
    if (!body && (!attachments || attachments.length === 0)) {
      return false;
    }

    sendError.value = undefined;

    // A pick the harness no longer lists (its agent file removed, its provider signed out) is sent as picked, not
    // swapped for another: the harness says what's wrong with it.
    const agent = draft.agentId ? agentsById.value[draft.agentId] : agentsById.value[defaultAgentId.value];
    const pickedModel = modelFromKey(draft.modelId);
    const model = draft.modelId ? modelsByKey.value[draft.modelId] : modelsByKey.value[defaultModelKey.value];
    const now = new Date();
    const promptId = `user-${randomId().replaceAll("-", "")}`;
    const correlationId = `prompt-${randomId().replaceAll("-", "")}`;
    const resolvedAgentId = draft.agentId || agent?.id || defaultAgentId.value;
    const resolvedModelId = model?.id ?? pickedModel?.modelID ?? "";
    const usesDefaultAgent = !draft.agentId;
    const sessionReferences = sessionReferencesIn(sessionId, body);
    const skills = skillNamesIn(body, sessionSkillNames(sessionId));

    ensureSentPrompts(sessionId).push({
      id: promptId,
      correlationId,
      status: "pending",
      body,
      createdAt: now.getTime(),
      agentId: resolvedAgentId,
      agentName: agent?.name ?? (draft.agentId || "Unknown agent"),
      modelId: resolvedModelId,
      modelName: model?.name ?? pickedModel?.modelID ?? "Unknown model",
      effort: draft.effort,
      images: attachments
        ? attachments.map((a) => ({
            url: `data:${a.mime};base64,${a.data}`,
            filename: a.filename ?? "image.png",
          }))
        : [],
      ...(options?.steer ? { steered: true } : {}),
      ...(sessionReferences.length > 0 ? { sessionReferences } : {}),
    });
    incrementPendingPrompts(sessionId);
    schedulePromptConfirmationTimeout(sessionId, correlationId);

    const before = selectedSession.value
      ? {
          activityStatus: selectedSession.value.activityStatus,
          lifecycleStatus: selectedSession.value.lifecycleStatus,
          sessionStatus: selectedSession.value.sessionStatus,
        }
      : undefined;
    if (selectedSession.value) {
      selectedSession.value.activityStatus = "busy";
      selectedSession.value.lifecycleStatus = "running";
      selectedSession.value.sessionStatus = "active";
    }

    if (!isRetry) {
      resetText();
    }

    const request: BackendSendPromptRequest = {
      text: body,
      userMessageId: promptId,
      correlationId,
    };

    if (resolvedAgentId && !usesDefaultAgent) {
      request.agent = resolvedAgentId;
    }

    if (pickedModel) {
      request.model = pickedModel;
    }

    // The server keeps a named agent or model as the session's own, which "Default" then means.
    if (selectedSession.value && request.agent) {
      selectedSession.value.selectedAgent = request.agent;
    }
    if (selectedSession.value && request.model?.providerID) {
      selectedSession.value.selectedModel = request.model;
    }

    if (attachments && attachments.length > 0) {
      request.attachments = attachments;
    }

    const effort = effortToSend(draft.effort, model?.variants);
    if (effort) {
      request.effort = effort;
    }

    if (options?.steer) {
      request.delivery = "steer";
    }

    if (sessionReferences.length > 0) {
      request.sessionReferences = sessionReferences.map(({ token, sessionId: referencedId }) => ({ token, sessionId: referencedId }));
    }

    if (skills.length > 0) {
      request.skills = skills;
    }

    const onRefused = (): void => {
      // The refused text comes back in front of anything typed since, so neither is lost.
      if (!isRetry) setText(draftAfterRefusal(typed, draft.text));
      options?.onRefused?.();
    };
    void postPrompt(request, onRefused, before);

    return true;
  }

  /** Re-sends a prompt whose turn failed, leaving whatever is in the composer untouched. */
  function retryPrompt(text: string): boolean {
    return sendPrompt(undefined, text);
  }

  return {
    canSend,
    error: readonly(sendError),
    sendPrompt,
    retryPrompt,
    sentPrompts,
  };
}
