import type { AccumulatedMessage, DelegationDto } from "@/lib/client-types"
import { confirmSentPrompt } from "@/composables/use-send-prompt"
import { applyDelegationCreated, applyDelegationUpdated } from "@/lib/delegation-state"
import type { DelegationCompleted, DelegationCreated, DelegationUpdated, DomainEvent, MessageLifecyclePayload, TurnFailedPayload } from "@/lib/domain-events"
import { toContextUsage, type SessionContextUsage } from "@/lib/context-usage"
import { applyPartUpdate, applyTextDelta, ensureMessage, mergeMessageUpdate } from "@/lib/event-state"
import { applyWorkItem, toRunningWorkItem, toRunningWorkItems, type RunningWorkItem } from "@/lib/running-work"
import type { SessionSnapshot, SessionSnapshotDelegation } from "@/lib/session-snapshot"

export type SessionStreamExplicitStatus = "idle" | "busy" | "retry"

/**
 * "waiting_input" is a sub-agent stopped on a question: nothing moves until you answer it, so it outranks
 * the parent's own work, as it does in the session list and header.
 */
export type SessionStreamStatus = SessionStreamExplicitStatus | "delegating" | "waiting_input"

export interface SessionStreamState {
  messages: AccumulatedMessage[]
  delegations: DelegationDto[]
  /**
   * The work the agent left running, and what ended recently: the snapshot's `runningWork`, kept current by the
   * `work.*` events. Background work isn't the session's own, so it doesn't change `sessionStatus`.
   */
  runningWork: RunningWorkItem[]
  /** How full the context window is: the snapshot's `context`, replaced by each `context.updated`. */
  context: SessionContextUsage | null
  explicitStatus: SessionStreamExplicitStatus
  /**
   * Derived reducer/composable status. This may be tri-state even while
   * downstream list/store activity badges temporarily map "delegating" to
   * busy/active until those consumers become delegation-aware.
   */
  sessionStatus: SessionStreamStatus
  lastEventId: number | null
}

const IDLE_ACTIVITY_STATUSES = new Set(["idle"])
const BUSY_ACTIVITY_STATUSES = new Set(["busy", "working"])
const RETRY_ACTIVITY_STATUSES = new Set(["retry"])
const ACTIVE_DELEGATION_STATUSES = new Set<DelegationDto["status"]>(["pending", "running"])

/**
 * Whether the conversation shows the agent at work. Anything but idle is work: a turn,
 * a sub-agent, or a retry after a model error (e.g. a rate limit) that hasn't given up. A
 * sub-agent waiting on a question counts too: the turn hasn't ended, it waits on you.
 */
export function isStreamWorking(status: SessionStreamStatus): boolean {
  return status !== "idle"
}

export function createSessionStreamState(snapshot: SessionSnapshot): SessionStreamState {
  const explicitStatus = toExplicitStatus(snapshot.activityStatus)
  const delegations = snapshot.delegations.map(mapSnapshotDelegation)

  const baseState: SessionStreamState = {
    messages: [],
    delegations,
    runningWork: toRunningWorkItems(snapshot.runningWork),
    context: toContextUsage(snapshot.context),
    explicitStatus,
    sessionStatus: deriveSnapshotSessionStatus(explicitStatus, delegations),
    lastEventId: snapshot.lastEventId ?? snapshot.lastSequenceNumber ?? null,
  }

  return snapshot.messages.reduce<SessionStreamState>(
    (state, message) => applyDomainEvent(state, { type: "message.created", payload: message }),
    baseState,
  )
}

export function applyDomainEvent(state: SessionStreamState, event: DomainEvent): SessionStreamState {
  switch (event.type) {
    case "message.created":
      return {
        ...state,
        messages: applyMessageLifecycle(state.messages, event.payload),
      }

    case "message.updated":
      return {
        ...state,
        messages: applyMessageLifecycle(state.messages, event.payload),
      }

    // A prompt the harness refused before it had it: shown when it came in, so taken back, or a resend shows it twice.
    case "message.removed": {
      const messages = state.messages.filter((m) => m.messageId !== event.payload.messageID)
      return messages.length === state.messages.length ? state : { ...state, messages }
    }

    case "user.prompt.committed":
      confirmSentPrompt(event.payload.info.sessionID, {
        correlationId: event.payload.correlationId ?? undefined,
        eventId: event.eventId,
        serverMessageId: event.payload.info.id,
      })

      return {
        ...state,
        messages: applyMessageLifecycle(state.messages, event.payload),
      }

    case "message.part.updated":
      return {
        ...state,
        messages: applyPartUpdate(state.messages, event.payload.part),
      }

    case "message.part.delta.streamed":
      if (event.payload.field !== "text") {
        return state
      }

      return {
        ...state,
        messages: applyTextDelta(
          state.messages,
          event.payload.messageID,
          event.payload.partID,
          event.payload.sessionID,
          event.payload.delta,
          event.payload.offset,
        ),
      }

    case "turn.started":
      return withExplicitStatus(state, "busy")

    case "turn.ended":
      return withExplicitStatus(state, "idle")

    case "turn.failed":
      // The turn is over and the harness has already used up its own retries, so the session stops
      // looking busy here rather than waiting for the idle that follows.
      return {
        ...withExplicitStatus(state, "idle"),
        messages: applyTurnFailure(state.messages, event.payload),
      }

    case "delegation.created":
      return withDelegations(state, applyDelegationCreated(state.delegations, mapDelegationEvent(event)))

    case "delegation.updated":
    case "delegation.completed":
      return withDelegations(state, upsertDelegation(state.delegations, mapDelegationEvent(event)))

    case "work.started":
    case "work.updated":
    case "work.ended":
      return withWorkItem(state, event.payload)

    case "context.updated": {
      const context = toContextUsage(event.payload)
      return context ? { ...state, context } : state
    }

    case "session.idled":
      return withExplicitStatus(state, "idle")

    // Only a sub-agent's status is read here; the session's own comes from its turn events.
    case "activity_status":
      return withChildActivity(state, event.payload.sessionId, event.payload.activityStatus)

    default:
      return state
  }
}

function applyMessageLifecycle(messages: AccumulatedMessage[], payload: MessageLifecyclePayload): AccumulatedMessage[] {
  return mergeMessageUpdate(ensureMessage(messages, payload.info), {
    ...payload.info,
    time: {
      created: payload.info.time.created,
      completed: payload.info.time.completed ?? undefined,
    },
    cost: payload.info.cost ?? undefined,
    tokens: payload.info.tokens ?? undefined,
    turnError: payload.info.turnError ?? undefined,
    finish: payload.info.finish ?? undefined,
    // Live message.updated events can carry the harness's payload, which has no parts; the parts
    // the message already has are kept.
    parts: Array.isArray(payload.parts)
      ? payload.parts.map((part) => ({ ...part } as Record<string, unknown>))
      : undefined,
  })
}

/**
 * Puts the failure on the message it belongs to. When the turn died before producing one — a provider
 * that refuses the request outright never streams anything — the failure gets a message of its own, so
 * it is never the case that a turn failed and the conversation shows nothing.
 */
function applyTurnFailure(messages: AccumulatedMessage[], payload: TurnFailedPayload): AccumulatedMessage[] {
  const named = payload.messageID
    ? messages.findIndex((m) => m.messageId === payload.messageID)
    : -1
  const candidate = named !== -1
    ? named
    : messages.findLastIndex((m) => m.role === "assistant")
  // The failure is the latest turn's. A reply before the latest prompt answered an earlier turn (the server can name
  // one when this turn failed before replying), and pinning it there hid the failure above the prompt it answered.
  const target = candidate > messages.findLastIndex((m) => m.role === "user") ? candidate : -1

  if (target === -1) {
    return [
      ...messages,
      {
        messageId: `turn-failed-${payload.sessionID}-${messages.length}`,
        sessionId: payload.sessionID,
        role: "assistant",
        parts: [],
        createdAt: Date.now(),
        turnError: payload.error,
      },
    ]
  }

  const updated = messages.slice()
  updated[target] = { ...updated[target], turnError: payload.error }
  return updated
}

function toExplicitStatus(activityStatus: string): SessionStreamExplicitStatus {
  if (BUSY_ACTIVITY_STATUSES.has(activityStatus)) {
    return "busy"
  }

  if (RETRY_ACTIVITY_STATUSES.has(activityStatus)) {
    return "retry"
  }

  if (IDLE_ACTIVITY_STATUSES.has(activityStatus)) {
    return "idle"
  }

  return "idle"
}

function deriveSessionStatus(
  explicitStatus: SessionStreamExplicitStatus,
  delegations: DelegationDto[],
): SessionStreamStatus {
  if (hasWaitingDelegation(delegations)) {
    return "waiting_input"
  }

  if (explicitStatus === "busy") {
    return "busy"
  }

  if (explicitStatus === "retry") {
    return "retry"
  }

  if (hasActiveDelegations(delegations)) {
    return "delegating"
  }

  return "idle"
}

function deriveSnapshotSessionStatus(
  explicitStatus: SessionStreamExplicitStatus,
  delegations: DelegationDto[],
): SessionStreamStatus {
  // Snapshot hydration/reconnect can land while the parent activity status still
  // reflects turn work, but active delegations must surface immediately.
  if (hasActiveDelegations(delegations) && !hasWaitingDelegation(delegations)) {
    return "delegating"
  }

  return deriveSessionStatus(explicitStatus, delegations)
}

/**
 * Whether a sub-agent is doing the session's work. One in the background isn't: its call returned, the session is free
 * for the next prompt, and it wakes by itself when the sub-agent finishes. Its question still counts (see
 * {@link isDelegationWaiting}).
 */
function hasActiveDelegations(delegations: DelegationDto[]): boolean {
  return delegations.some((delegation) => ACTIVE_DELEGATION_STATUSES.has(delegation.status) && delegation.background !== true)
}

/** Whether a sub-agent that is still at work has stopped on a question. */
export function isDelegationWaiting(delegation: DelegationDto): boolean {
  return ACTIVE_DELEGATION_STATUSES.has(delegation.status) && delegation.childActivityStatus === "waiting_input"
}

function hasWaitingDelegation(delegations: DelegationDto[]): boolean {
  return delegations.some(isDelegationWaiting)
}

/** Records what a sub-agent's session shows now; an event for any other session leaves the state as it was. */
function withChildActivity(state: SessionStreamState, sessionId: string | undefined, activityStatus: string | undefined): SessionStreamState {
  if (!sessionId || !activityStatus) {
    return state
  }

  let changed = false
  const delegations = state.delegations.map((delegation) => {
    if (delegation.childSessionId !== sessionId || delegation.childActivityStatus === activityStatus) {
      return delegation
    }

    changed = true
    return { ...delegation, childActivityStatus: activityStatus }
  })

  return changed ? withDelegations(state, delegations) : state
}

/** The state with the work item a `work.*` event carries; a payload that isn't one leaves it as it was. */
function withWorkItem(state: SessionStreamState, payload: unknown): SessionStreamState {
  const item = toRunningWorkItem(payload)
  if (!item) {
    return state
  }

  const runningWork = applyWorkItem(state.runningWork, item)
  return runningWork === state.runningWork ? state : { ...state, runningWork }
}

/** The state with its status taken from the session list's activity status, which the sessions topic keeps current. */
export function withActivityStatus(state: SessionStreamState, activityStatus: string): SessionStreamState {
  return withExplicitStatus(state, toExplicitStatus(activityStatus))
}

function withExplicitStatus(state: SessionStreamState, explicitStatus: SessionStreamExplicitStatus): SessionStreamState {
  return {
    ...state,
    explicitStatus,
    sessionStatus: deriveSessionStatus(explicitStatus, state.delegations),
  }
}

function withDelegations(state: SessionStreamState, delegations: DelegationDto[]): SessionStreamState {
  return {
    ...state,
    delegations,
    sessionStatus: deriveSessionStatus(state.explicitStatus, delegations),
  }
}

function mapSnapshotDelegation(delegation: SessionSnapshotDelegation): DelegationDto {
  return {
    delegationId: delegation.delegationId,
    parentToolCallId: delegation.parentToolCallId,
    childSessionId: delegation.childSessionId,
    title: delegation.title,
    status: toDelegationStatus(delegation.status),
    createdAt: delegation.createdAt,
    childActivityStatus: delegation.childActivityStatus ?? null,
    ...(delegation.background ? { background: true } : {}),
  }
}

function mapDelegationEvent(event: DelegationCreated | DelegationUpdated | DelegationCompleted): Partial<DelegationDto> & Pick<DelegationDto, "delegationId"> {
  return {
    delegationId: event.payload.delegationId,
    parentToolCallId: event.payload.parentToolCallId,
    childSessionId: event.payload.childSessionId,
    title: event.payload.title,
    // A missing status stays missing, so an update that leaves it out keeps the delegation's own.
    status: event.payload.status == null ? undefined : toDelegationStatus(event.payload.status),
    createdAt: event.payload.createdAt,
    ...(event.payload.background ? { background: true } : {}),
  }
}

function upsertDelegation(delegations: DelegationDto[], delegation: ReturnType<typeof mapDelegationEvent>): DelegationDto[] {
  // An existing delegation is only ever updated: an update that changes nothing must not re-create it from the event's bare fields.
  if (delegations.some((item) => item.delegationId === delegation.delegationId)) {
    return applyDelegationUpdated(delegations, delegation)
  }

  return applyDelegationCreated(delegations, delegation)
}

function toDelegationStatus(status: string): DelegationDto["status"] {
  switch (status) {
    case "pending":
    case "running":
    case "completed":
    case "error":
    case "cancelled":
      return status
    default:
      return "pending"
  }
}
