// New sessions you've started on the phone that their machine hasn't started yet (make-queue-core.ts does the
// queueing). Send on the New session screen puts one here and it shows at once in its project, marked as waiting; it
// starts when the machine can be reached. What's sent is worked out then, from what the machine says: a harness picked
// on the phone if it's still ready, else the machine's default, and the folder as a repository (a new worktree) or a
// plain folder. A session in a project the phone is still making waits for that project. The machine doesn't dedupe new
// sessions, so a try whose answer was lost is looked for first. No React Native in here: session-outbox.ts gives it the
// api and the disk.
import type { HarnessInfo, ModelReference, ScannedRepository, SessionListItem } from "@fleet/api/client";
import { buildCreateSessionRequest, type NewSessionRequest, type NewSessionWorkspace } from "@fleet/lib/new-session-request";
import { MakeQueue, type Gate, type MakeQueueDeps } from "./make-queue-core";
import { chooseHarness, folderFor, noHarnessReason, readyHarnesses } from "./new-session-core";
import { NO_PROJECT } from "./projects-core";

export type PendingSessionState = "waiting" | "starting" | "failed";

export interface PendingSession {
  /** The phone's own id for it, until the machine gives it one. */
  id: string;
  machineId: string;
  queuedAt: number;
  state: PendingSessionState;
  error: string | null;
  tried: boolean;
  /** The project it lands in (null: none), once the machine knows it. */
  projectId: string | null;
  /** The phone's id for a project it's still making: the session waits for it. */
  pendingProjectId: string | null;
  /** The folder it runs in; null for a quick chat with no folder. */
  folder: string | null;
  workspace: NewSessionWorkspace;
  /** The harness picked on the phone; null for the machine's default. */
  harnessType: string | null;
  model: ModelReference | null;
  text: string;
  /** The title the request gives it, which an earlier try's session is known by. */
  title: string;
  /** The ids of the machine's sessions the phone knew when it was queued. */
  known: string[];
}

export interface NewPendingSession {
  machineId: string;
  projectId: string | null;
  pendingProjectId: string | null;
  folder: string | null;
  workspace: NewSessionWorkspace;
  harnessType: string | null;
  model: ModelReference | null;
  text: string;
  known: string[];
}

export interface SessionOutboxDeps extends Omit<MakeQueueDeps<PendingSession>, "gate"> {
  newId: () => string;
  /** Where the project a session waits for is: still being made, made (with its id), or gone from the queue. */
  projectOf?: (pendingProjectId: string) => "pending" | "gone";
}

export class SessionOutbox extends MakeQueue<PendingSession, "starting"> {
  constructor(private sessionDeps: SessionOutboxDeps) {
    super({ ...sessionDeps, gate: (session) => gateFor(session, sessionDeps.projectOf) }, "starting");
  }

  add(input: NewPendingSession): PendingSession {
    return this.enqueue({
      ...input, id: this.sessionDeps.newId(), queuedAt: this.now(), state: "waiting", error: null, tried: false, title: titleFor(input.text),
    });
  }

  /** The project these sessions waited for was made: they land in it, and go. */
  projectMade(pendingProjectId: string, projectId: string): void {
    for (const session of this.all().filter((s) => s.pendingProjectId === pendingProjectId)) {
      this.update(session.id, { pendingProjectId: null, projectId });
      this.poke(session.machineId);
    }
  }

  /** Sessions in a project: its real id, the phone's id for one it's still making, or NO_PROJECT for Scratch. */
  inProject(machineId: string, projectId: string): PendingSession[] {
    const scratch = projectId === NO_PROJECT;
    return this.all().filter((s) => s.machineId === machineId
      && (scratch ? s.projectId === null && !s.pendingProjectId : s.projectId === projectId || s.pendingProjectId === projectId));
  }
}

/** A session waits for the project it lands in while the phone is still making it; one whose project went fails. */
export function gateFor(session: PendingSession, projectOf?: (pendingProjectId: string) => "pending" | "gone"): Gate {
  if (!session.pendingProjectId) return { kind: "go" };
  return projectOf?.(session.pendingProjectId) === "pending" ? { kind: "wait" } : { kind: "refused", error: "Its project wasn't made." };
}

/** The title the machine gives a session started with this message (the request's own). */
export function titleFor(text: string): string {
  const built = buildCreateSessionRequest({ folder: { kind: "none" }, workspace: { kind: "new" }, message: text });
  return built.ok ? (built.options.title ?? "") : "";
}

/**
 * What to send, from what the machine says now: the harness picked on the phone while it's ready, else the machine's
 * default; the folder as one of its repositories (a worktree, as picked) or as a plain folder.
 */
export function requestFor(
  session: PendingSession,
  harnesses: readonly HarnessInfo[],
  repositories: readonly ScannedRepository[],
): { ok: true; request: NewSessionRequest; harness: HarnessInfo } | { ok: false; error: string } {
  const ready = readyHarnesses(harnesses);
  const harness = ready.find((h) => h.type === session.harnessType) ?? chooseHarness(harnesses);
  if (!harness) return { ok: false, error: noHarnessReason(harnesses) ?? "No harness is ready on the machine." };
  // The model was picked for the harness that was picked: on another one it means nothing.
  const model = harness.type === session.harnessType ? session.model : null;
  const built = buildCreateSessionRequest({
    folder: session.folder === null ? { kind: "none" } : folderFor(session.folder, repositories),
    workspace: session.workspace, message: session.text, harnessType: harness.type,
    ...(model ? { model } : {}),
    ...(session.projectId ? { projectId: session.projectId } : {}),
  });
  if (!built.ok) return { ok: false, error: built.error };
  return { ok: true, request: built, harness };
}

/**
 * The session a lost try started: one the phone didn't know when it was queued, started by you (not by an agent), in
 * the same project and folder, with the title the request gave it. A session renamed since is missed, and starts again:
 * better twice than not at all.
 */
export function sessionMadeByEarlierTry(session: Pick<PendingSession, "known" | "projectId" | "folder" | "title">, items: readonly SessionListItem[]): string | null {
  const known = new Set(session.known);
  const found = items.find((item) =>
    !known.has(item.session.id)
    && !item.parentSessionId
    && (item.projectId ?? null) === session.projectId
    && (session.folder === null ? true : (item.sourceDirectory || item.workspaceDirectory) === session.folder)
    && item.session.title === session.title);
  return found?.session.id ?? null;
}

/** What a pending session's row says under its message. */
export function pendingSessionLabel(session: Pick<PendingSession, "state" | "error" | "pendingProjectId">, machineName: string, connected: boolean): string {
  if (session.state === "failed") return session.error ? `Not started: ${session.error}` : "Not started";
  if (session.state === "starting") return "Starting…";
  if (session.pendingProjectId) return "Waiting for its project";
  return connected ? "Waiting to start" : `Waiting for ${machineName}`;
}
