import { afterEach, describe, expect, it, vi } from "vitest"
import { nextTick } from "vue"
import { useDraftState } from "@/composables/use-draft-state"
import { useSendPrompt, useSentPrompts, confirmSentPrompt } from "@/composables/use-send-prompt"
import type { DelegationDto } from "@/lib/client-types"

vi.mock("@/api/client", () => ({
  api: {
    GET: vi.fn(),
    POST: vi.fn(),
    PUT: vi.fn(),
    DELETE: vi.fn(),
    PATCH: vi.fn(),
  },
}))

vi.mock("@/composables/use-agents", async () => {
  const { computed, ref } = await import("vue")
  const agents = ref([{ id: "agent-1", name: "Loom", description: "" }])
  const agentsById = ref({ "agent-1": agents.value[0] })

  return {
    useAgents: () => ({
      agents,
      agentsById,
      defaultAgentId: computed(() => "agent-1"),
      isLoading: ref(false),
      error: ref(undefined),
      refresh: vi.fn(),
    }),
  }
})

vi.mock("@/composables/use-models", async () => {
  const { computed, ref } = await import("vue")
  const model = { id: "model-1", name: "Model", providerId: "provider-1", selectionKey: "model-key", provider: "Provider", description: "" }
  const models = ref([model])
  const modelsByKey = ref({ "model-key": model })

  return {
    useModels: () => ({
      models,
      modelsByKey,
      defaultModelKey: computed(() => "model-key"),
      isLoading: ref(false),
      error: ref(undefined),
      refresh: vi.fn(),
    }),
  }
})

import { api } from "@/api/client"

const mockApi = vi.mocked(api)

afterEach(() => {
  mockApi.POST.mockReset()
  vi.restoreAllMocks()
})
import { applyDomainEvent, createSessionStreamState, isDelegationWaiting, isStreamWorking, type SessionStreamState } from "@/lib/domain-event-reducer"
import type { DomainEvent, MessageLifecyclePayload } from "@/lib/domain-events"
import type { SessionSnapshot, SessionSnapshotDelegation } from "@/lib/session-snapshot"

function createDelegation(overrides: Partial<DelegationDto> = {}): DelegationDto {
  return {
    delegationId: "delegation-1",
    parentToolCallId: "tool-1",
    childSessionId: "child-1",
    title: "Delegate work",
    status: "running",
    createdAt: "2026-01-01T00:00:00Z",
    ...overrides,
  }
}

function createSnapshotDelegation(overrides: Partial<SessionSnapshotDelegation> = {}): SessionSnapshotDelegation {
  return {
    delegationId: "delegation-1",
    parentToolCallId: "tool-1",
    childSessionId: "child-1",
    title: "Delegate work",
    status: "running",
    createdAt: "2026-01-01T00:00:00Z",
    ...overrides,
  }
}

function applyDelegationCreatedEvent(
  state: SessionStreamState,
  overrides: Partial<{
    delegationId: string
    parentSessionId: string
    parentToolCallId: string | null
    childSessionId: string | null
    title: string
    status: string
    createdAt: string
  }> = {},
): SessionStreamState {
  return applyDomainEvent(state, {
    type: "delegation.created",
    payload: {
      delegationId: "delegation-1",
      parentSessionId: "session-1",
      parentToolCallId: "tool-1",
      childSessionId: "child-1",
      title: "Delegate work",
      status: "running",
      createdAt: "2026-01-01T00:00:00Z",
      ...overrides,
    },
  })
}

function applyDelegationCompletedEvent(
  state: SessionStreamState,
  overrides: Partial<{
    delegationId: string
    parentSessionId: string
    parentToolCallId: string | null
    childSessionId: string | null
    title: string
    status: string
    createdAt: string
    completedAt: string
  }> = {},
): SessionStreamState {
  return applyDomainEvent(state, {
    type: "delegation.completed",
    payload: {
      delegationId: "delegation-1",
      parentSessionId: "session-1",
      parentToolCallId: "tool-1",
      childSessionId: "child-1",
      title: "Delegate work",
      status: "completed",
      createdAt: "2026-01-01T00:00:00Z",
      completedAt: "2026-01-01T00:01:00Z",
      ...overrides,
    },
  })
}

function createSnapshot(overrides: Partial<SessionSnapshot> = {}): SessionSnapshot {
  return {
    session: {
      id: "session-1",
      title: "Session 1",
      status: "running",
    },
    messages: [],
    delegations: [],
    activityStatus: "idle",
    lastEventId: 1,
    hasMore: false,
    cursor: null,
    isPartial: false,
    ...overrides,
  }
}

function createMessageLifecyclePayload(
  overrides: Partial<MessageLifecyclePayload["info"]> & {
    id: string
    role: string
    createdAt: number
    completedAt?: number | null
    text?: string
    partId?: string
  },
): MessageLifecyclePayload {
  const partId = overrides.partId ?? `${overrides.id}-text-1`
  const text = overrides.text

  return {
    info: {
      id: overrides.id,
      role: overrides.role,
      sessionID: overrides.sessionID ?? "session-1",
      agent: overrides.agent ?? null,
      modelID: overrides.modelID ?? null,
      parentID: overrides.parentID ?? null,
      time: {
        created: overrides.createdAt,
        completed: overrides.completedAt ?? null,
      },
      cost: overrides.cost ?? null,
      tokens: overrides.tokens ?? null,
      turnError: overrides.turnError ?? null,
      finish: overrides.finish ?? null,
      ...(overrides.steered ? { steered: overrides.steered } : {}),
      ...(overrides.mod ? { mod: overrides.mod } : {}),
    },
    parts: text == null
      ? []
      : [{
          id: partId,
          sessionID: overrides.sessionID ?? "session-1",
          messageID: overrides.id,
          type: "text",
          text,
        }],
  }
}

function createState(overrides: Partial<SessionStreamState> = {}): SessionStreamState {
  return {
    messages: [],
    delegations: [],
    runningWork: [],
    context: null,
    explicitStatus: "idle",
    sessionStatus: "idle",
    lastEventId: null,
    ...overrides,
  }
}

function applyEvents(state: SessionStreamState, events: DomainEvent[]): SessionStreamState {
  return events.reduce((currentState, event) => applyDomainEvent(currentState, event), state)
}

function createJsonResponse<T>(body: T, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { "Content-Type": "application/json" },
  })
}

function deferResponse(): { promise: Promise<{ data: unknown; error: undefined; response: Response }>; resolve: (value: { data: unknown; error: undefined; response: Response }) => void } {
  let resolve!: (value: { data: unknown; error: undefined; response: Response }) => void
  const promise = new Promise<{ data: unknown; error: undefined; response: Response }>((resolvePromise) => {
    resolve = resolvePromise
  })

  return { promise, resolve }
}

describe("domain-event-reducer prompts a mod sent or rewrote", () => {
  it("keeps the mod mark on the prompt, live and from a snapshot, and leaves the others alone", () => {
    const typed = createMessageLifecyclePayload({ id: "msg_0001", role: "user", createdAt: 1000, text: "ship it" })
    const sent = createMessageLifecyclePayload({ id: "msg_0002", role: "user", createdAt: 2000, text: "Run the tests", mod: { kind: "sent", name: "tests-after-edits" } })

    const live = applyDomainEvent(createSessionStreamState(createSnapshot({ messages: [typed] })), { type: "message.updated", payload: sent })
    const reloaded = createSessionStreamState(createSnapshot({ messages: [typed, sent] }))

    for (const state of [live, reloaded]) {
      expect(state.messages.map((m) => m.mod)).toEqual([undefined, { kind: "sent", name: "tests-after-edits" }])
    }
  })
})

describe("domain-event-reducer steered prompts", () => {
  it("keeps the mark on a prompt sent into a running turn, live and from a snapshot", () => {
    const step = createMessageLifecyclePayload({ id: "msg_0001", role: "assistant", createdAt: 1000, text: "Running the tests", finish: "tool-calls" })
    const steered = createMessageLifecyclePayload({ id: "msg_0002", role: "user", createdAt: 2000, text: "stop, wrong file", steered: true })
    const nextStep = createMessageLifecyclePayload({ id: "msg_0003", role: "assistant", createdAt: 3000, text: "Switching files" })

    const live = [steered, nextStep].reduce(
      (state, payload) => applyDomainEvent(state, { type: "message.updated", payload }),
      createSessionStreamState(createSnapshot({ messages: [step] })),
    )
    const reloaded = createSessionStreamState(createSnapshot({ messages: [step, steered, nextStep] }))

    for (const state of [live, reloaded]) {
      expect(state.messages.map((m) => [m.messageId, m.steered ?? false])).toEqual([
        ["msg_0001", false],
        ["msg_0002", true],
        ["msg_0003", false],
      ])
    }
  })

  it("marks a prompt the server says was steered after it was first shown without the mark", () => {
    const plain = createMessageLifecyclePayload({ id: "msg_0002", role: "user", createdAt: 2000, text: "stop" })
    const marked = createMessageLifecyclePayload({ id: "msg_0002", role: "user", createdAt: 2000, text: "stop", steered: true })

    const state = applyDomainEvent(createSessionStreamState(createSnapshot({ messages: [plain] })), {
      type: "message.updated",
      payload: marked,
    })

    expect(state.messages[0]?.steered).toBe(true)
  })
})

describe("domain-event-reducer prompts the server refused", () => {
  it("takes back a prompt it showed when the harness refuses it, so a resend shows it once", () => {
    const earlier = createMessageLifecyclePayload({ id: "msg_0001", role: "user", createdAt: 1000, text: "warm up the folder" })
    const refused = createMessageLifecyclePayload({ id: "msg_0002", role: "user", createdAt: 2000, text: "Can you tidy up the changelog wording?" })
    const resent = createMessageLifecyclePayload({ id: "msg_0003", role: "user", createdAt: 3000, text: "Can you tidy up the changelog wording?" })

    const state = applyEvents(createSessionStreamState(createSnapshot({ messages: [earlier] })), [
      { type: "message.updated", payload: refused },
      { type: "message.removed", payload: { sessionID: "session-1", messageID: "msg_0002" } },
      { type: "message.updated", payload: resent },
    ])

    expect(state.messages.map((m) => m.messageId)).toEqual(["msg_0001", "msg_0003"])
  })

  it("leaves the conversation as it is when the message taken back isn't in it", () => {
    const shown = createMessageLifecyclePayload({ id: "msg_0001", role: "user", createdAt: 1000, text: "hello" })
    const before = createSessionStreamState(createSnapshot({ messages: [shown] }))

    const after = applyDomainEvent(before, { type: "message.removed", payload: { sessionID: "session-1", messageID: "msg_9999" } })

    expect(after).toBe(before)
  })
})

describe("domain-event-reducer", () => {
  it("keeps_user_prompt_before_assistant_response_when_lifecycle_events_have_equal_timestamps", () => {
    const userPrompt = createMessageLifecyclePayload({
      id: "user-message-1",
      role: "user",
      createdAt: 1000,
      text: "Explain why stream ordering matters.",
    })
    const assistantCreated = createMessageLifecyclePayload({
      id: "assistant-message-1",
      role: "assistant",
      createdAt: 1000,
    })
    const assistantUpdated = createMessageLifecyclePayload({
      id: "assistant-message-1",
      role: "assistant",
      createdAt: 1000,
      completedAt: 2000,
      text: "The assistant response is now complete.",
      partId: "assistant-text-1",
    })
    const initialState = createSessionStreamState(createSnapshot({
      messages: [userPrompt],
    }))

    const createdState = applyDomainEvent(initialState, {
      type: "message.created",
      payload: assistantCreated,
    })
    const streamedState = applyDomainEvent(createdState, {
      type: "message.part.delta.streamed",
      payload: {
        sessionID: "session-1",
        messageID: "assistant-message-1",
        partID: "assistant-text-1",
        field: "text",
        delta: "The assistant response is now partial.",
      },
    })
    const updatedState = applyDomainEvent(streamedState, {
      type: "message.updated",
      payload: assistantUpdated,
    })

    expect(updatedState.messages.filter((message) => message.role === "user")).toHaveLength(1)
    expect(updatedState.messages.filter((message) => message.role === "assistant")).toHaveLength(1)
    expect(updatedState.messages.map((message) => message.role)).toEqual(["user", "assistant"])

    const assistantMessage = updatedState.messages.find((message) => message.role === "assistant")
    expect(assistantMessage?.parts).toEqual([
      {
        partId: "assistant-text-1",
        type: "text",
        text: "The assistant response is now complete.",
      },
    ])
  })

  it("does_not_duplicate_assistant_message_when_part_update_arrives_before_lifecycle_events", () => {
    const userPrompt = createMessageLifecyclePayload({
      id: "user-message-1",
      role: "user",
      createdAt: 1000,
      text: "Explain why out-of-order events must merge.",
    })
    const assistantCreated = createMessageLifecyclePayload({
      id: "assistant-message-1",
      role: "assistant",
      createdAt: 1000,
      text: "Partial response from the part update with extra streamed text.",
      partId: "assistant-text-1",
    })
    const assistantUpdated = createMessageLifecyclePayload({
      id: "assistant-message-1",
      role: "assistant",
      createdAt: 1000,
      completedAt: 2000,
      text: "Partial response from the part update.",
      partId: "assistant-text-1",
    })
    const initialState = createSessionStreamState(createSnapshot({
      messages: [userPrompt],
    }))

    const partUpdatedState = applyDomainEvent(initialState, {
      type: "message.part.updated",
      payload: {
        sessionID: "session-1",
        part: {
          id: "assistant-text-1",
          sessionID: "session-1",
          messageID: "assistant-message-1",
          type: "text",
          text: "Partial response from the part update with extra streamed text.",
        },
      },
    })
    const createdState = applyDomainEvent(partUpdatedState, {
      type: "message.created",
      payload: assistantCreated,
    })
    const updatedState = applyDomainEvent(createdState, {
      type: "message.updated",
      payload: assistantUpdated,
    })

    expect(updatedState.messages.filter((message) => message.messageId === "assistant-message-1")).toHaveLength(1)
    expect(updatedState.messages.filter((message) => message.role === "user")).toHaveLength(1)
    expect(updatedState.messages.filter((message) => message.role === "assistant")).toHaveLength(1)
    expect(updatedState.messages.map((message) => message.role)).toEqual(["user", "assistant"])
    expect(updatedState.messages.map((message) => message.messageId)).toEqual(["user-message-1", "assistant-message-1"])

    const assistantMessage = updatedState.messages.find((message) => message.messageId === "assistant-message-1")
    expect(assistantMessage).toMatchObject({
      role: "assistant",
      createdAt: 1000,
      completedAt: 2000,
    })
    expect(assistantMessage?.parts).toEqual([
      {
        partId: "assistant-text-1",
        type: "text",
        text: "Partial response from the part update with extra streamed text.",
      },
    ])
  })

  it("reconciles_text_delta_placeholder_with_lifecycle_without_duplicating_final_snapshot_text", () => {
    const assistantCreated = createMessageLifecyclePayload({
      id: "assistant-message-1",
      role: "assistant",
      createdAt: 1000,
      text: "Streamed response text.",
      partId: "assistant-text-1",
    })
    const assistantUpdated = createMessageLifecyclePayload({
      id: "assistant-message-1",
      role: "assistant",
      createdAt: 1000,
      completedAt: 2000,
      text: "Streamed response text.",
      partId: "assistant-text-1",
    })

    const streamedState = applyDomainEvent(createState(), {
      type: "message.part.delta.streamed",
      payload: {
        sessionID: "session-1",
        messageID: "assistant-message-1",
        partID: "assistant-text-1",
        field: "text",
        delta: "Streamed response text.",
      },
    })
    const createdState = applyDomainEvent(streamedState, {
      type: "message.created",
      payload: assistantCreated,
    })
    const updatedState = applyDomainEvent(createdState, {
      type: "message.updated",
      payload: assistantUpdated,
    })

    expect(updatedState.messages.filter((message) => message.messageId === "assistant-message-1")).toHaveLength(1)

    const assistantMessage = updatedState.messages.find((message) => message.messageId === "assistant-message-1")
    expect(assistantMessage).toMatchObject({
      messageId: "assistant-message-1",
      sessionId: "session-1",
      role: "assistant",
      createdAt: 1000,
      completedAt: 2000,
    })
    expect(assistantMessage?.parts).toEqual([
      {
        partId: "assistant-text-1",
        type: "text",
        text: "Streamed response text.",
      },
    ])
  })

  it("preserves_longer_streamed_text_when_shorter_final_lifecycle_snapshot_arrives", () => {
    const assistantCreated = createMessageLifecyclePayload({
      id: "assistant-message-1",
      role: "assistant",
      createdAt: 1000,
      text: "Streamed response text with additional delta words.",
      partId: "assistant-text-1",
    })
    const assistantUpdated = createMessageLifecyclePayload({
      id: "assistant-message-1",
      role: "assistant",
      createdAt: 1000,
      completedAt: 2000,
      text: "Streamed response text.",
      partId: "assistant-text-1",
    })

    const streamedState = applyDomainEvent(createState(), {
      type: "message.part.delta.streamed",
      payload: {
        sessionID: "session-1",
        messageID: "assistant-message-1",
        partID: "assistant-text-1",
        field: "text",
        delta: "Streamed response text with additional delta words.",
      },
    })
    const createdState = applyDomainEvent(streamedState, {
      type: "message.created",
      payload: assistantCreated,
    })
    const updatedState = applyDomainEvent(createdState, {
      type: "message.updated",
      payload: assistantUpdated,
    })

    expect(updatedState.messages.filter((message) => message.messageId === "assistant-message-1")).toHaveLength(1)

    const assistantMessage = updatedState.messages.find((message) => message.messageId === "assistant-message-1")
    expect(assistantMessage).toMatchObject({
      role: "assistant",
      createdAt: 1000,
      completedAt: 2000,
    })
    expect(assistantMessage?.parts).toEqual([
      {
        partId: "assistant-text-1",
        type: "text",
        text: "Streamed response text with additional delta words.",
      },
    ])
  })

  it("keeps_live_stream_and_reconnect_snapshot_plus_pending_events_equivalent_without_duplicate_messages", () => {
    const userPrompt = createMessageLifecyclePayload({
      id: "user-message-1",
      role: "user",
      createdAt: 1000,
      text: "Explain reconnect parity.",
      partId: "user-text-1",
    })
    const assistantCreated = createMessageLifecyclePayload({
      id: "assistant-message-1",
      role: "assistant",
      createdAt: 1000,
      text: "Reconnect ",
      partId: "assistant-text-1",
    })
    const assistantCompleted = createMessageLifecyclePayload({
      id: "assistant-message-1",
      role: "assistant",
      createdAt: 1000,
      completedAt: 2000,
      text: "Reconnect parity is preserved.",
      partId: "assistant-text-1",
      cost: 0.042,
      tokens: {
        input: 17,
        output: 23,
        reasoning: 5,
      },
    })
    const pendingEvents: DomainEvent[] = [
      {
        type: "message.part.delta.streamed",
        payload: {
          sessionID: "session-1",
          messageID: "assistant-message-1",
          partID: "assistant-text-1",
          field: "text",
          delta: "parity is preserved.",
        },
      },
      {
        type: "message.updated",
        payload: assistantCompleted,
      },
    ]

    const liveState = applyEvents(createState(), [
      {
        type: "message.created",
        payload: userPrompt,
      },
      {
        type: "message.created",
        payload: assistantCreated,
      },
      ...pendingEvents,
    ])
    const reconnectedState = applyEvents(createSessionStreamState(createSnapshot({
      messages: [userPrompt, assistantCreated],
      lastEventId: 2,
    })), pendingEvents)

    expect(reconnectedState.messages).toEqual(liveState.messages)
    expect(reconnectedState.messages.map((message) => message.role)).toEqual(["user", "assistant"])
    expect(reconnectedState.messages.map((message) => message.parts)).toEqual(liveState.messages.map((message) => message.parts))
    expect(reconnectedState.messages.map((message) => ({
      cost: message.cost,
      tokens: message.tokens,
      completedAt: message.completedAt,
    }))).toEqual(liveState.messages.map((message) => ({
      cost: message.cost,
      tokens: message.tokens,
      completedAt: message.completedAt,
    })))
    expect(reconnectedState.messages.filter((message) => message.role === "user")).toHaveLength(1)
    expect(reconnectedState.messages.filter((message) => message.role === "assistant")).toHaveLength(1)
    expect(new Set(reconnectedState.messages.map((message) => message.messageId)).size).toBe(reconnectedState.messages.length)
  })

  it("keeps_the_snapshot_when_a_pending_message_update_has_no_parts", () => {
    const userPrompt = createMessageLifecyclePayload({
      id: "user-message-1",
      role: "user",
      createdAt: 1000,
      text: "Carry on in the worktree",
      partId: "user-text-1",
    })
    const assistant = createMessageLifecyclePayload({
      id: "assistant-message-1",
      role: "assistant",
      createdAt: 1100,
      text: "On it.",
      partId: "assistant-text-1",
    })
    // The harness's own message.updated shape: info only, no parts. It can arrive before the
    // snapshot, and is then replayed on top of it.
    const assistantUpdatedWithoutParts = {
      type: "message.updated",
      payload: { info: { ...assistant.info, time: { created: 1100, completed: 1500 } } },
    } as unknown as DomainEvent

    const state = applyEvents(createSessionStreamState(createSnapshot({
      messages: [userPrompt, assistant],
    })), [assistantUpdatedWithoutParts])

    expect(state.messages.map((message) => message.role)).toEqual(["user", "assistant"])
    expect(state.messages[1].parts).toEqual(createSessionStreamState(createSnapshot({ messages: [userPrompt, assistant] })).messages[1].parts)
    expect(state.messages[1].completedAt).toBe(1500)
  })

  it("reconciles_optimistic_prompt_when_committed_event_has_matching_correlation_id", async () => {
    const sessionId = "session-prompt-reconcile"
    const { sentPrompts, hasPendingPrompts } = useSentPrompts(sessionId)
    const promptRequest = deferResponse()
    mockApi.POST.mockReturnValueOnce(promptRequest.promise)
    vi.spyOn(crypto, "randomUUID")
      .mockReturnValueOnce("optimistic-id" as `${string}-${string}-${string}-${string}-${string}`)
      .mockReturnValueOnce("corr-reconcile" as `${string}-${string}-${string}-${string}-${string}`)
    useDraftState(sessionId, { agentId: "", modelId: "" }).setText("Ship the feature")
    useSendPrompt(sessionId).sendPrompt()
    await nextTick()

    expect(sentPrompts.value).toHaveLength(1)
    expect(sentPrompts.value[0]).toMatchObject({
      id: "user-optimisticid",
      correlationId: "prompt-corrreconcile",
      status: "pending",
    })

    const state = applyDomainEvent(createState(), {
      type: "user.prompt.committed",
      eventId: 31,
      payload: {
        correlationId: "prompt-corrreconcile",
        ...createMessageLifecyclePayload({
          id: "user-server-id",
          role: "user",
          sessionID: sessionId,
          createdAt: 1_000,
          text: "Ship the feature",
        }),
      },
    })

    expect(state.messages).toHaveLength(1)
    expect(state.messages[0]?.messageId).toBe("user-server-id")
    expect(sentPrompts.value).toHaveLength(1)
    expect(sentPrompts.value[0]).toMatchObject({
      id: "user-server-id",
      serverMessageId: "user-server-id",
      correlationId: "prompt-corrreconcile",
      eventId: 31,
      status: "confirmed",
    })
    expect(hasPendingPrompts.value).toBe(false)

    promptRequest.resolve({
      data: { eventId: 31, correlationId: "prompt-corrreconcile" },
      error: undefined,
      response: createJsonResponse({ eventId: 31, correlationId: "prompt-corrreconcile" }),
    })
  })

  it("confirming_same_correlation_id_twice_is_idempotent", async () => {
    const sessionId = "session-prompt-idempotent"
    const { sentPrompts, hasPendingPrompts } = useSentPrompts(sessionId)
    const promptRequest = deferResponse()
    mockApi.POST.mockReturnValueOnce(promptRequest.promise)
    vi.spyOn(crypto, "randomUUID")
      .mockReturnValueOnce("optimistic-id" as `${string}-${string}-${string}-${string}-${string}`)
      .mockReturnValueOnce("corr-idempotent" as `${string}-${string}-${string}-${string}-${string}`)
    useDraftState(sessionId, { agentId: "", modelId: "" }).setText("Do it once")
    useSendPrompt(sessionId).sendPrompt()
    await nextTick()

    confirmSentPrompt(sessionId, {
      correlationId: "prompt-corridempotent",
      eventId: 31,
      serverMessageId: "user-server-id",
    })
    confirmSentPrompt(sessionId, {
      correlationId: "prompt-corridempotent",
      eventId: 31,
      serverMessageId: "user-server-id",
    })

    expect(sentPrompts.value).toHaveLength(1)
    expect(sentPrompts.value[0]).toMatchObject({
      id: "user-server-id",
      serverMessageId: "user-server-id",
      correlationId: "prompt-corridempotent",
      eventId: 31,
      status: "confirmed",
    })
    expect(hasPendingPrompts.value).toBe(false)

    promptRequest.resolve({
      data: { eventId: 31, correlationId: "prompt-corridempotent" },
      error: undefined,
      response: createJsonResponse({ eventId: 31, correlationId: "prompt-corridempotent" }),
    })
  })

  it("derives delegating status from idle snapshots with active delegations", () => {
    const state = createSessionStreamState(createSnapshot({
      delegations: [createSnapshotDelegation()],
    }))

    expect(state.explicitStatus).toBe("idle")
    expect(state.sessionStatus).toBe("delegating")
  })

  // Coming back to a session that's retrying a model error (e.g. a rate limit): it's still
  // working, so the conversation must not look finished.
  it("hydrates a retrying snapshot as working", () => {
    const state = createSessionStreamState(createSnapshot({ activityStatus: "retry" }))

    expect(state.sessionStatus).toBe("retry")
    expect(isStreamWorking(state.sessionStatus)).toBe(true)
  })

  it("shows work for every status but idle", () => {
    expect(isStreamWorking("busy")).toBe(true)
    expect(isStreamWorking("delegating")).toBe(true)
    expect(isStreamWorking("retry")).toBe(true)
    expect(isStreamWorking("idle")).toBe(false)
  })

  it("hydrates as delegating from busy snapshots with active delegations", () => {
    const state = createSessionStreamState(createSnapshot({
      activityStatus: "busy",
      delegations: [createSnapshotDelegation({ status: "pending" })],
    }))

    expect(state.explicitStatus).toBe("busy")
    expect(state.sessionStatus).toBe("delegating")
  })

  it("keeps busy status while turns are active even with delegations", () => {
    const state = applyDomainEvent(createState({
      delegations: [createDelegation()],
      sessionStatus: "delegating",
    }), {
      type: "turn.started",
      payload: {
        sessionID: "session-1",
        messageID: "message-1",
        index: 0,
        agent: null,
        modelID: null,
        parentID: null,
      },
    })

    expect(state.explicitStatus).toBe("busy")
    expect(state.sessionStatus).toBe("busy")
  })

  it("enters delegating when an active delegation is created while explicitly idle", () => {
    const state = applyDelegationCreatedEvent(createState())

    expect(state.explicitStatus).toBe("idle")
    expect(state.sessionStatus).toBe("delegating")
  })

  it("keeps a session non-idle when a turn ends with an active delegation", () => {
    const state = applyDomainEvent(createState({
      delegations: [createDelegation({ status: "pending" })],
      explicitStatus: "busy",
      sessionStatus: "busy",
    }), {
      type: "turn.ended",
      payload: {
        sessionID: "session-1",
        messageID: "message-1",
        index: 0,
        reason: null,
        cost: 0,
        tokens: null,
        completedAt: null,
      },
    })

    expect(state.explicitStatus).toBe("idle")
    expect(state.sessionStatus).toBe("delegating")
  })

  it("stays delegating after explicit idle until the final active delegation completes", () => {
    const idledState = applyDomainEvent(createState({
      delegations: [createDelegation()],
      explicitStatus: "busy",
      sessionStatus: "busy",
    }), {
      type: "session.idled",
      payload: {
        sessionId: "session-1",
      },
    })

    expect(idledState.explicitStatus).toBe("idle")
    expect(idledState.sessionStatus).toBe("delegating")

    const completedState = applyDelegationCompletedEvent(idledState)

    expect(completedState.explicitStatus).toBe("idle")
    expect(completedState.sessionStatus).toBe("idle")
  })

  it("returns to idle when the final active delegation completes", () => {
    const state = applyDelegationCompletedEvent(createState({
      delegations: [createDelegation()],
      sessionStatus: "delegating",
    }))

    expect(state.explicitStatus).toBe("idle")
    expect(state.sessionStatus).toBe("idle")
  })

  it("stays busy when the final active delegation completes before explicit idle", () => {
    const state = applyDelegationCompletedEvent(createState({
      delegations: [createDelegation()],
      explicitStatus: "busy",
      sessionStatus: "busy",
    }))

    expect(state.explicitStatus).toBe("busy")
    expect(state.sessionStatus).toBe("busy")
  })

  it("does not return to idle until all active delegations are terminal", () => {
    const stateWithDelegations = createState({
      delegations: [
        createDelegation({ delegationId: "delegation-1", parentToolCallId: "tool-1", childSessionId: "child-1", status: "running" }),
        createDelegation({ delegationId: "delegation-2", parentToolCallId: "tool-2", childSessionId: "child-2", status: "pending" }),
        createDelegation({ delegationId: "delegation-3", parentToolCallId: "tool-3", childSessionId: "child-3", status: "completed" }),
      ],
      explicitStatus: "idle",
      sessionStatus: "delegating",
    })

    const afterFirstCompletion = applyDelegationCompletedEvent(stateWithDelegations, {
      delegationId: "delegation-1",
      parentToolCallId: "tool-1",
      childSessionId: "child-1",
    })

    expect(afterFirstCompletion.sessionStatus).toBe("delegating")

    const afterSecondCompletion = applyDelegationCompletedEvent(afterFirstCompletion, {
      delegationId: "delegation-2",
      parentToolCallId: "tool-2",
      childSessionId: "child-2",
    })

    expect(afterSecondCompletion.explicitStatus).toBe("idle")
    expect(afterSecondCompletion.sessionStatus).toBe("idle")
  })

  it("treats error and cancelled delegations as terminal states", () => {
    const afterError = applyDelegationCompletedEvent(createState({
      delegations: [createDelegation()],
      explicitStatus: "idle",
      sessionStatus: "delegating",
    }), {
      status: "error",
    })

    expect(afterError.sessionStatus).toBe("idle")

    const afterCancelled = applyDelegationCompletedEvent(createState({
      delegations: [createDelegation()],
      explicitStatus: "idle",
      sessionStatus: "delegating",
    }), {
      status: "cancelled",
    })

    expect(afterCancelled.sessionStatus).toBe("idle")
  })

  it("becomes idle when a session idles with no delegations", () => {
    const state = applyDomainEvent(createState({
      explicitStatus: "busy",
      sessionStatus: "busy",
    }), {
      type: "session.idled",
      payload: {
        sessionId: "session-1",
      },
    })

    expect(state.explicitStatus).toBe("idle")
    expect(state.sessionStatus).toBe("idle")
  })

  it("initializes as delegating from an idle snapshot when any delegation is active", () => {
    const state = createSessionStreamState(createSnapshot({
      delegations: [
        createSnapshotDelegation({ delegationId: "delegation-1", status: "completed" }),
        createSnapshotDelegation({ delegationId: "delegation-2", parentToolCallId: "tool-2", childSessionId: "child-2", status: "running" }),
      ],
    }))

    expect(state.explicitStatus).toBe("idle")
    expect(state.sessionStatus).toBe("delegating")
  })

  it("does not oscillate to idle when the child idles before parent delegation completion", () => {
    const withDelegation = applyDelegationCreatedEvent(createState({
      explicitStatus: "busy",
      sessionStatus: "busy",
    }))

    expect(withDelegation.sessionStatus).toBe("busy")

    const afterChildIdle = applyDomainEvent(withDelegation, {
      type: "session.idled",
      payload: {
        sessionId: "child-1",
      },
    })

    expect(afterChildIdle.explicitStatus).toBe("idle")
    expect(afterChildIdle.sessionStatus).toBe("delegating")
    expect(afterChildIdle.delegations[0]?.status).toBe("running")

    const afterParentTurnEnded = applyDomainEvent(afterChildIdle, {
      type: "turn.ended",
      payload: {
        sessionID: "session-1",
        messageID: "message-1",
        index: 0,
        reason: null,
        cost: 0,
        tokens: null,
        completedAt: null,
      },
    })

    expect(afterParentTurnEnded.explicitStatus).toBe("idle")
    expect(afterParentTurnEnded.sessionStatus).toBe("delegating")

    const afterParentDelegationCompleted = applyDelegationCompletedEvent(afterParentTurnEnded)

     expect(afterParentDelegationCompleted.explicitStatus).toBe("idle")
    expect(afterParentDelegationCompleted.sessionStatus).toBe("idle")
  })

  it("transitions to idle when turn.ended arrives without a preceding session.idled and no active delegations", () => {
    const busyState = applyDomainEvent(createState(), {
      type: "turn.started",
      payload: {
        sessionID: "session-1",
        messageID: "message-1",
        index: 0,
        agent: null,
        modelID: null,
        parentID: null,
      },
    })

    expect(busyState.explicitStatus).toBe("busy")
    expect(busyState.sessionStatus).toBe("busy")

    const afterTurnEnded = applyDomainEvent(busyState, {
      type: "turn.ended",
      payload: {
        sessionID: "session-1",
        messageID: "message-1",
        index: 0,
        reason: null,
        cost: 0,
        tokens: null,
        completedAt: null,
      },
    })

    expect(afterTurnEnded.explicitStatus).toBe("idle")
    expect(afterTurnEnded.sessionStatus).toBe("idle")
  })

  it("stays delegating when turn.ended arrives with active delegations", () => {
    const busyWithDelegations = createState({
      delegations: [createDelegation({ status: "running" })],
      explicitStatus: "busy",
      sessionStatus: "busy",
    })

    const afterTurnEnded = applyDomainEvent(busyWithDelegations, {
      type: "turn.ended",
      payload: {
        sessionID: "session-1",
        messageID: "message-1",
        index: 0,
        reason: null,
        cost: 0,
        tokens: null,
        completedAt: null,
      },
    })

    expect(afterTurnEnded.explicitStatus).toBe("idle")
    expect(afterTurnEnded.sessionStatus).toBe("delegating")
  })
})

describe("joining a reply mid-stream", () => {
  function delta(text: string, offset?: number): DomainEvent {
    return {
      type: "message.part.delta.streamed",
      payload: { sessionID: "session-1", messageID: "msg_reply", partID: "prt_reply", field: "text", delta: text, offset },
    }
  }

  function replyText(state: SessionStreamState): string | undefined {
    const part = state.messages.find((message) => message.messageId === "msg_reply")?.parts[0]
    return part && "text" in part ? part.text : undefined
  }

  function joinedWith(text: string): SessionStreamState {
    return createSessionStreamState(createSnapshot({
      activityStatus: "busy",
      messages: [createMessageLifecyclePayload({ id: "msg_reply", role: "assistant", createdAt: 1000, text, partId: "prt_reply" })],
    }))
  }

  // The snapshot came with the reply so far; deltas that went out while it was read arrive too, and say where they start.
  it("skips a delta the snapshot already has", () => {
    expect(replyText(applyDomainEvent(joinedWith("Checking the rate limit "), delta("rate limit ", 13)))).toBe("Checking the rate limit ")
  })

  it("adds only the part of a delta the snapshot doesn't have", () => {
    expect(replyText(applyDomainEvent(joinedWith("Checking the rate"), delta("rate limit ", 13)))).toBe("Checking the rate limit ")
  })

  it("adds a delta that starts where the snapshot ends", () => {
    expect(replyText(applyDomainEvent(joinedWith("Checking the "), delta("rate limit ", 13)))).toBe("Checking the rate limit ")
  })

  it("adds a delta without an offset whole, as from a Fleet that doesn't send one", () => {
    expect(replyText(applyDomainEvent(joinedWith("Checking the "), delta("rate limit ")))).toBe("Checking the rate limit ")
  })

  it("streams on from the snapshot with no text twice", () => {
    const state = applyEvents(joinedWith("Checking the rate"), [delta("Checking the ", 0), delta("rate limit ", 13), delta("headers", 24), delta(".", 31)])

    expect(replyText(state)).toBe("Checking the rate limit headers.")
  })
})

describe("turn.failed", () => {
  const error = { name: "APIError", message: "Overloaded", isRetryable: false }

  it("pins the failure to the assistant message the turn produced", () => {
    const withMessage = applyDomainEvent(createState(), {
      type: "message.created",
      payload: createMessageLifecyclePayload({ id: "message-1", role: "assistant", createdAt: 1, text: "Half an ans" }),
    })

    const failed = applyDomainEvent(withMessage, {
      type: "turn.failed",
      payload: { sessionID: "session-1", messageID: "message-1", error },
    })

    expect(failed.messages).toHaveLength(1)
    expect(failed.messages[0].turnError).toEqual(error)
    expect(failed.messages[0].parts).toHaveLength(1)
  })

  it("falls back to the last assistant message when the failure names none", () => {
    const withMessages = applyEvents(createState(), [
      { type: "message.created", payload: createMessageLifecyclePayload({ id: "message-1", role: "user", createdAt: 1, text: "Go" }) },
      { type: "message.created", payload: createMessageLifecyclePayload({ id: "message-2", role: "assistant", createdAt: 2, text: "On it" }) },
    ])

    const failed = applyDomainEvent(withMessages, {
      type: "turn.failed",
      payload: { sessionID: "session-1", messageID: null, error },
    })

    expect(failed.messages[0].turnError).toBeUndefined()
    expect(failed.messages[1].turnError).toEqual(error)
  })

  it("gives the failure a message of its own when the turn produced none", () => {
    const withPrompt = applyDomainEvent(createState(), {
      type: "message.created",
      payload: createMessageLifecyclePayload({ id: "message-1", role: "user", createdAt: 1, text: "Go" }),
    })

    const failed = applyDomainEvent(withPrompt, {
      type: "turn.failed",
      payload: { sessionID: "session-1", messageID: null, error },
    })

    expect(failed.messages).toHaveLength(2)
    expect(failed.messages[1]).toMatchObject({ role: "assistant", sessionId: "session-1", turnError: error })
  })

  it("gives a failure before the reply its own message after the prompt, even when it names an earlier reply", () => {
    const withTurns = applyEvents(createState(), [
      { type: "message.created", payload: createMessageLifecyclePayload({ id: "message-1", role: "user", createdAt: 1, text: "Go" }) },
      { type: "message.created", payload: createMessageLifecyclePayload({ id: "message-2", role: "assistant", createdAt: 2, text: "Done" }) },
      { type: "message.created", payload: createMessageLifecyclePayload({ id: "message-3", role: "user", createdAt: 3, text: "Again" }) },
    ])

    const failed = applyDomainEvent(withTurns, {
      type: "turn.failed",
      payload: { sessionID: "session-1", messageID: "message-2", error },
    })

    expect(failed.messages[1].turnError).toBeUndefined()
    expect(failed.messages).toHaveLength(4)
    expect(failed.messages[3]).toMatchObject({ role: "assistant", turnError: error })
  })

  it("stops the session looking busy", () => {
    const failed = applyDomainEvent(createState({ explicitStatus: "busy", sessionStatus: "busy" }), {
      type: "turn.failed",
      payload: { sessionID: "session-1", messageID: null, error },
    })

    expect(failed.explicitStatus).toBe("idle")
    expect(failed.sessionStatus).toBe("idle")
  })

  it("keeps a failure that arrived on the message when it is rebuilt from a snapshot", () => {
    const state = createSessionStreamState(createSnapshot({
      messages: [createMessageLifecyclePayload({
        id: "message-1",
        role: "assistant",
        createdAt: 1,
        text: "Half an ans",
        turnError: error,
        finish: "error",
      })],
    }))

    expect(state.messages[0].turnError).toEqual(error)
    expect(state.messages[0].finish).toBe("error")
  })

  it("keeps the failure when a later message.updated carries nothing new", () => {
    const failed = applyEvents(createState(), [
      { type: "message.created", payload: createMessageLifecyclePayload({ id: "message-1", role: "assistant", createdAt: 1, text: "Half an ans" }) },
      { type: "message.updated", payload: createMessageLifecyclePayload({ id: "message-1", role: "assistant", createdAt: 1, turnError: error }) },
    ])

    expect(failed.messages[0].turnError).toEqual(error)

    const again = applyDomainEvent(failed, {
      type: "message.updated",
      payload: createMessageLifecyclePayload({ id: "message-1", role: "assistant", createdAt: 1 }),
    })

    expect(again.messages[0].turnError).toEqual(error)
  })
})

// A sub-agent stopped on a question holds up its parent: the session list and header say "Needs input", and so
// must the parent's conversation, for every harness's delegations.
describe("a sub-agent waiting on a question", () => {
  function childActivity(sessionId: string, activityStatus: string): DomainEvent {
    return {
      type: "activity_status",
      payload: { sessionId, activityStatus, capabilities: {} as never },
    }
  }

  const turnStarted: DomainEvent = {
    type: "turn.started",
    payload: { sessionID: "session-1", messageID: "message-1", index: 0, agent: null, modelID: null, parentID: null },
  }

  it("makes the parent wait on input, over its own busy turn", () => {
    const busy = applyDomainEvent(createState({ delegations: [createDelegation()] }), turnStarted)

    const waiting = applyDomainEvent(busy, childActivity("child-1", "waiting_input"))

    expect(waiting.sessionStatus).toBe("waiting_input")
    expect(waiting.delegations[0].childActivityStatus).toBe("waiting_input")
    expect(isDelegationWaiting(waiting.delegations[0])).toBe(true)
    expect(isStreamWorking(waiting.sessionStatus)).toBe(true)
  })

  it("goes back to working once answered, then idle as before", () => {
    const busy = applyDomainEvent(createState({ delegations: [createDelegation()] }), turnStarted)
    const waiting = applyDomainEvent(busy, childActivity("child-1", "waiting_input"))

    const answered = applyDomainEvent(waiting, childActivity("child-1", "busy"))
    expect(answered.sessionStatus).toBe("busy")
    expect(isDelegationWaiting(answered.delegations[0])).toBe(false)

    const childDone = applyDelegationCompletedEvent(answered)
    const idled = applyDomainEvent(childDone, { type: "session.idled", payload: { sessionId: "session-1" } })
    expect(idled.sessionStatus).toBe("idle")
  })

  it("keeps the child's status when its delegation is updated", () => {
    const waiting = applyDomainEvent(createState({ delegations: [createDelegation()] }), childActivity("child-1", "waiting_input"))

    const updated = applyDomainEvent(waiting, {
      type: "delegation.updated",
      payload: {
        delegationId: "delegation-1",
        parentSessionId: "session-1",
        parentToolCallId: "tool-1",
        childSessionId: "child-1",
        title: "Delegate work",
        status: "running",
        createdAt: "2026-01-01T00:00:00Z",
      },
    } as DomainEvent)

    expect(updated.sessionStatus).toBe("waiting_input")
  })

  it("keeps a finished delegation as it was when an update that changes nothing arrives without its details", () => {
    const finished = createDelegation({ status: "completed" })
    const state = createState({ delegations: [finished] })

    const updated = applyDomainEvent(state, {
      type: "delegation.updated",
      payload: { delegationId: "delegation-1", parentSessionId: "session-1" },
    } as unknown as DomainEvent)

    expect(updated.delegations).toEqual([finished])
  })

  it("creates a delegation from an update only when it doesn't exist yet", () => {
    const updated = applyDomainEvent(createState(), {
      type: "delegation.updated",
      payload: { delegationId: "delegation-9", parentSessionId: "session-1", title: "New", status: "running", createdAt: "2026-01-01T00:00:00Z" },
    } as unknown as DomainEvent)

    expect(updated.delegations.map((d) => d.delegationId)).toEqual(["delegation-9"])
  })

  it("leaves the state alone for a session that isn't one of its sub-agents", () => {
    const state = createState({ delegations: [createDelegation()], sessionStatus: "delegating" })

    expect(applyDomainEvent(state, childActivity("someone-else", "waiting_input"))).toBe(state)
    expect(applyDomainEvent(state, childActivity("session-1", "waiting_input"))).toBe(state)
  })

  it("stops counting once the delegation has finished", () => {
    const finished = createState({ delegations: [createDelegation({ status: "completed", childActivityStatus: "waiting_input" })] })

    expect(isDelegationWaiting(finished.delegations[0])).toBe(false)
    expect(applyDomainEvent(finished, childActivity("child-1", "waiting_input")).sessionStatus).toBe("idle")
  })

  it("hydrates from a snapshot taken while the child waits", () => {
    const state = createSessionStreamState(createSnapshot({
      activityStatus: "waiting_input",
      delegations: [createSnapshotDelegation({ childActivityStatus: "waiting_input" })],
    }))

    expect(state.sessionStatus).toBe("waiting_input")
    expect(state.delegations[0].childActivityStatus).toBe("waiting_input")
  })

  it("hydrates as delegating when the child is only working", () => {
    const state = createSessionStreamState(createSnapshot({
      activityStatus: "busy",
      delegations: [createSnapshotDelegation({ childActivityStatus: "busy" })],
    }))

    expect(state.sessionStatus).toBe("delegating")
  })
})

// A sub-agent moved into the background: its call returned, so the parent is free for the next prompt while it works,
// and wakes by itself when it's done. The conversation reads idle, as the session list and header do.
describe("a sub-agent in the background", () => {
  function childActivity(sessionId: string, activityStatus: string): DomainEvent {
    return {
      type: "activity_status",
      payload: { sessionId, activityStatus, capabilities: {} as never },
    }
  }

  function delegationUpdated(payload: { status?: string; background?: boolean } = {}): DomainEvent {
    return {
      type: "delegation.updated",
      payload: {
        delegationId: "delegation-1",
        parentSessionId: "session-1",
        parentToolCallId: "tool-1",
        childSessionId: "child-1",
        title: "Delegate work",
        status: payload.status ?? "running",
        createdAt: "2026-01-01T00:00:00Z",
        ...(payload.background === undefined ? {} : { background: payload.background }),
      },
    } as DomainEvent
  }

  const idled: DomainEvent = { type: "session.idled", payload: { sessionId: "session-1" } }

  it("reads idle once its turn is over, while the sub-agent works", () => {
    const delegating = applyDomainEvent(createState({ delegations: [createDelegation()] }), idled)
    expect(delegating.sessionStatus).toBe("delegating")

    const background = applyDomainEvent(delegating, delegationUpdated({ background: true }))

    expect(background.delegations[0].background).toBe(true)
    expect(background.sessionStatus).toBe("idle")
    expect(isStreamWorking(background.sessionStatus)).toBe(false)
  })

  it("stays in the background when a later update doesn't say so", () => {
    const background = applyDomainEvent(createState({ delegations: [createDelegation({ background: true })] }), delegationUpdated())

    expect(background.delegations[0].background).toBe(true)
    expect(background.sessionStatus).toBe("idle")
  })

  it("still works through its own turn", () => {
    const state = createState({ delegations: [createDelegation({ background: true })] })
    const busy = applyDomainEvent(state, {
      type: "turn.started",
      payload: { sessionID: "session-1", messageID: "message-1", index: 0, agent: null, modelID: null, parentID: null },
    })

    expect(busy.sessionStatus).toBe("busy")
  })

  it("waits on input when the sub-agent asks", () => {
    const state = createState({ delegations: [createDelegation({ background: true })] })

    const waiting = applyDomainEvent(state, childActivity("child-1", "waiting_input"))

    expect(waiting.sessionStatus).toBe("waiting_input")
    expect(isDelegationWaiting(waiting.delegations[0])).toBe(true)
    expect(applyDomainEvent(waiting, childActivity("child-1", "busy")).sessionStatus).toBe("idle")
  })

  it("counts a foreground sub-agent beside it as work", () => {
    const state = createState({
      delegations: [
        createDelegation({ background: true }),
        createDelegation({ delegationId: "delegation-2", parentToolCallId: "tool-2", childSessionId: "child-2" }),
      ],
    })

    expect(applyDomainEvent(state, idled).sessionStatus).toBe("delegating")
  })

  it("hydrates as idle from a snapshot taken while the sub-agent works", () => {
    const state = createSessionStreamState(createSnapshot({
      activityStatus: "idle",
      delegations: [createSnapshotDelegation({ childActivityStatus: "busy", background: true })],
    }))

    expect(state.sessionStatus).toBe("idle")
    expect(state.delegations[0].background).toBe(true)
  })

  it("hydrates as waiting on input from a snapshot taken while the sub-agent asks", () => {
    const state = createSessionStreamState(createSnapshot({
      activityStatus: "waiting_input",
      delegations: [createSnapshotDelegation({ childActivityStatus: "waiting_input", background: true })],
    }))

    expect(state.sessionStatus).toBe("waiting_input")
  })
})

describe("context.updated", () => {
  const usage = {
    sessionId: "session-1",
    used: 76000,
    limit: 200000,
    compacting: false,
    turns: [],
    updatedAt: "2026-10-06T10:00:00Z",
  }

  it("starts from the snapshot's context and takes each update whole", () => {
    const state = createSessionStreamState(createSnapshot({ context: usage }))
    expect(state.context?.used).toBe(76_000)

    const compacting = applyDomainEvent(state, { type: "context.updated", payload: { ...usage, compacting: true } })
    expect(compacting.context?.compacting).toBe(true)
    expect(compacting.messages).toBe(state.messages)
  })

  it("is null until the harness reports, and ignores a payload that isn't one", () => {
    const state = createSessionStreamState(createSnapshot({}))
    expect(state.context).toBeNull()
    expect(applyDomainEvent(state, { type: "context.updated", payload: { nope: true } })).toBe(state)
  })
})
