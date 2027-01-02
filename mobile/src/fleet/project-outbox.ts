// The app's one queue of projects to make (project-outbox-core.ts): makes each through its machine's api, keeps the
// queue on the phone, and goes again whenever a machine's connection comes back. A machine whose connection is down
// isn't tried, and a try on its way when the connection goes is called off.
import type { FleetManager } from "./manager";
import { offline } from "./offline";
import { outcomeOf } from "./outbox-core";
import { madeByEarlierTry, ProjectOutbox, type PendingProject } from "./project-outbox-core";

const newId = () => `phone-project-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 10)}`;

export function makeProjectOutbox(manager: FleetManager): ProjectOutbox {
  const projects = new ProjectOutbox({
    newId,
    load: () => offline.readProjectOutbox<PendingProject>(),
    save: (queued) => void offline.saveProjectOutbox(queued),
    reachable: (machineId) => manager.isConnected(machineId),
    create: async (project) => {
      const api = manager.apiFor(project.machineId);
      if (!api) return { kind: "unreachable" };
      const reach = manager.whileConnected(project.machineId);
      try {
        const made = await api.createProject(project.name, project.description ?? undefined, reach.signal);
        return { kind: "created", projectId: made.id };
      } catch (error) {
        const outcome = outcomeOf(error);
        return outcome.kind === "refused" ? outcome : { kind: "unreachable" };
      } finally {
        reach.done();
      }
    },
    find: async (project) => {
      const api = manager.apiFor(project.machineId);
      if (!api) return { kind: "unreachable" };
      try {
        return madeByEarlierTry(project, await api.projects());
      } catch {
        return { kind: "unreachable" };
      }
    },
    // Its machine's list is read again before the pending row goes, so the project's own row takes its place (the
    // queue waits a moment for it at most).
    created: (project) => manager.refreshMachine(project.machineId),
  });
  manager.onMachineLive((machineId) => projects.nudge(machineId));
  return projects;
}
