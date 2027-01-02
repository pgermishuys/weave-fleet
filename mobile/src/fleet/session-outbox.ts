// The app's one queue of new sessions to start (session-outbox-core.ts): starts each through its machine's api, once
// it has read what the machine has (harnesses, repositories), keeps the queue on the phone, and goes again whenever a
// machine's connection comes back. A session in a project the phone is still making waits for the project queue.
import type { FleetManager } from "./manager";
import { offline } from "./offline";
import { outcomeOf } from "./outbox-core";
import { untilAborted } from "./reach-core";
import type { ProjectOutbox } from "./project-outbox-core";
import { requestFor, sessionMadeByEarlierTry, SessionOutbox, type PendingSession } from "./session-outbox-core";

const newId = () => `phone-session-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 10)}`;

export function makeSessionOutbox(manager: FleetManager, projects: ProjectOutbox): SessionOutbox {
  const sessions = new SessionOutbox({
    newId,
    load: () => offline.readSessionOutbox<PendingSession>(),
    save: (queued) => void offline.saveSessionOutbox(queued),
    reachable: (machineId) => manager.isConnected(machineId),
    projectOf: (pendingProjectId) => (projects.get(pendingProjectId) ? "pending" : "gone"),
    create: async (session) => {
      const api = manager.apiFor(session.machineId);
      const data = manager.dataOf(session.machineId);
      if (!api || !data) return { kind: "unreachable" };
      // Watched from the start: the reads before the start give up too when the machine is found gone.
      const reach = manager.whileConnected(session.machineId);
      try {
        // What the machine has now decides what's sent (the phone may not have known it when you pressed Send).
        await untilAborted(Promise.all([
          data.harnesses.state.value === undefined ? data.harnesses.load() : undefined,
          session.folder !== null && data.repositories.state.value === undefined ? data.repositories.load() : undefined,
        ]), reach.signal);
        const harnesses = data.harnesses.state.value;
        const repositories = session.folder === null ? [] : data.repositories.state.value;
        if (!harnesses || !repositories) return { kind: "unreachable" };
        const built = requestFor(session, harnesses, repositories);
        if (!built.ok) return { kind: "refused", error: built.error };
        const created = await untilAborted(api.createSession(built.request, reach.signal), reach.signal);
        return { kind: "created", id: created.session.id };
      } catch (error) {
        const outcome = outcomeOf(error);
        return outcome.kind === "refused" && !reach.signal.aborted ? outcome : { kind: "unreachable" };
      } finally {
        reach.done();
      }
    },
    find: async (session) => {
      const api = manager.apiFor(session.machineId);
      if (!api) return { kind: "unreachable" };
      try {
        return sessionMadeByEarlierTry(session, await api.sessions());
      } catch {
        return { kind: "unreachable" };
      }
    },
    // Its machine's list is read again before the pending row goes, so the session's own row takes its place.
    created: (session) => manager.refreshMachine(session.machineId),
  });
  manager.onMachineLive((machineId) => sessions.nudge(machineId));
  // A project the sessions waited for: made, they land in it; removed, they say so.
  projects.onCreated((project, projectId) => sessions.projectMade(project.id, projectId));
  projects.subscribe(() => {
    for (const machineId of new Set(sessions.all().filter((s) => s.pendingProjectId).map((s) => s.machineId))) sessions.poke(machineId);
  });
  return sessions;
}
