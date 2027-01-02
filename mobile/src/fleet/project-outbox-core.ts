// Projects you've made on the phone that their machine hasn't made yet (make-queue-core.ts does the queueing). Create
// puts one here and it shows in the Projects list at once, marked as waiting. The machine doesn't dedupe projects, so a
// try whose answer was lost is looked for first: a project of that name the machine didn't have when you made yours is
// taken to be it. No React Native in here: project-outbox.ts gives it the api and the disk.
import { MakeQueue, type MakeQueueDeps } from "./make-queue-core";

export { ATTEMPT_WAIT_MS, CREATED_WAIT_MS } from "./make-queue-core";

export type PendingProjectState = "waiting" | "creating" | "failed";

export interface PendingProject {
  /** The phone's own id for it, until the machine gives it one. */
  id: string;
  machineId: string;
  name: string;
  description: string | null;
  queuedAt: number;
  state: PendingProjectState;
  /** Why the machine refused it, when it did. */
  error: string | null;
  /** A try went out whose answer never came: the machine may have made it. */
  tried: boolean;
  /** The ids of the machine's projects with this name when it was queued (null: the phone didn't know them). */
  existing: string[] | null;
}

export type CreateOutcome =
  | { kind: "created"; projectId: string }
  /** No answer, or the machine away: it goes again later. */
  | { kind: "unreachable" }
  /** The machine said no: it waits for you (Try again or Remove). */
  | { kind: "refused"; error: string };

export interface ProjectOutboxDeps extends Omit<MakeQueueDeps<PendingProject>, "create" | "gate"> {
  create: (project: PendingProject) => Promise<CreateOutcome>;
  newId: () => string;
}

/** The phone's ids for projects it made start with this, so a screen can tell one that's still pending. */
export const PENDING_PROJECT_PREFIX = "phone-project-";

export class ProjectOutbox extends MakeQueue<PendingProject, "creating"> {
  constructor(private projectDeps: ProjectOutboxDeps) {
    super({
      ...projectDeps,
      create: async (project) => {
        const outcome = await projectDeps.create(project);
        return outcome.kind === "created" ? { kind: "created", id: outcome.projectId } : outcome;
      },
    }, "creating");
  }

  add(machineId: string, name: string, description: string | null, existing: string[] | null): PendingProject {
    return this.enqueue({
      id: this.projectDeps.newId(), machineId, name, description, queuedAt: this.now(), state: "waiting", error: null, tried: false, existing,
    });
  }
}

/** The project a lost try made: one with the name that wasn't among the machine's when it was queued. */
export function madeByEarlierTry(project: Pick<PendingProject, "name" | "existing">, projects: readonly { id: string; name: string }[]): string | null {
  const before = new Set(project.existing ?? []);
  return projects.find((p) => p.name === project.name && !before.has(p.id))?.id ?? null;
}

/** What a pending project's row says under its name. */
export function pendingLabel(project: Pick<PendingProject, "state" | "error">, machineName: string, connected: boolean): string {
  if (project.state === "failed") return project.error ? `Not created: ${project.error}` : "Not created";
  if (project.state === "creating") return "Creating…";
  return connected ? "Waiting to be created" : `Waiting for ${machineName}`;
}
