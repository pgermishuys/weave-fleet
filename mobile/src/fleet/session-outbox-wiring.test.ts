import { describe, expect, test } from "bun:test";
import type { MakeOutcome } from "./make-queue-core";
import { ProjectOutbox, type CreateOutcome } from "./project-outbox-core";
import { SessionOutbox } from "./session-outbox-core";

const flush = () => new Promise((resolve) => setTimeout(resolve, 0));

// The two queues joined as session-outbox.ts joins them: a session in a pending project waits, then lands in it.
function joined() {
  const projectCreates: ((o: CreateOutcome) => void)[] = [];
  const sessionCreates: { projectId: string | null; answer: (o: MakeOutcome) => void }[] = [];
  let ids = 0;
  const projects = new ProjectOutbox({
    newId: () => `phone-project-${++ids}`, load: async () => [], save: () => {},
    create: () => new Promise((answer) => projectCreates.push(answer)), find: async () => null,
  });
  const sessions = new SessionOutbox({
    newId: () => `phone-session-${++ids}`, load: async () => [], save: () => {},
    create: (s) => new Promise((answer) => sessionCreates.push({ projectId: s.projectId, answer })), find: async () => null,
    projectOf: (id) => (projects.get(id) ? "pending" : "gone"),
  });
  projects.onCreated((project, projectId) => sessions.projectMade(project.id, projectId));
  projects.subscribe(() => {
    for (const machineId of new Set(sessions.all().filter((s) => s.pendingProjectId).map((s) => s.machineId))) sessions.poke(machineId);
  });
  return { projects, sessions, projectCreates, sessionCreates };
}

describe("a new session in a project the phone is still making", () => {
  test("starts in the project once it's made, and never reads it as gone on the way", async () => {
    const { projects, sessions, projectCreates, sessionCreates } = joined();
    await Promise.all([projects.ready(), sessions.ready()]);
    const project = projects.add("m1", "Test", null, []);
    sessions.add({ machineId: "m1", projectId: null, pendingProjectId: project.id, folder: null, workspace: { kind: "new" }, harnessType: null, model: null, text: "Go", known: [] });
    expect(sessionCreates).toHaveLength(0);

    projectCreates[0]({ kind: "created", projectId: "real" });
    await flush();
    expect(sessions.all().map((s) => [s.state, s.error])).toEqual([["starting", null]]);
    expect(sessionCreates.map((c) => c.projectId)).toEqual(["real"]);
  });

  test("Scratch shows sessions with no project", async () => {
    const { sessions } = joined();
    await sessions.ready();
    sessions.add({ machineId: "m1", projectId: null, pendingProjectId: null, folder: null, workspace: { kind: "new" }, harnessType: null, model: null, text: "Quick", known: [] });
    expect(sessions.inProject("m1", "none").map((s) => s.text)).toEqual(["Quick"]);
  });
});
