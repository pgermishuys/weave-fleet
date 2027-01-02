import { describe, expect, test } from "bun:test";
import type { HarnessInfo, SessionListItem } from "@fleet/api/client";
import { BACKOFF_MS } from "./outbox-core";
import type { MakeOutcome } from "./make-queue-core";
import { pendingSessionLabel, requestFor, SessionOutbox, sessionMadeByEarlierTry, titleFor, type NewPendingSession, type PendingSession } from "./session-outbox-core";

const input = (over: Partial<NewPendingSession> = {}): NewPendingSession => ({
  machineId: "m1", projectId: "proj", pendingProjectId: null, folder: "D:/src/demo-app", workspace: { kind: "new" },
  harnessType: null, model: null, text: "Test queued message", known: ["older"], ...over,
});

/** A clock you move by hand; each start and look-up the queue made, answered when the test says. */
function rig(opts: { reachable?: () => boolean; projects?: Map<string, "pending" | "gone">; saved?: PendingSession[] } = {}) {
  let now = 1_000;
  let ids = 0;
  const timers: { at: number; run: () => void; cancelled: boolean }[] = [];
  const creates: { session: PendingSession; answer: (o: MakeOutcome) => void }[] = [];
  const finds: { session: PendingSession; answer: (found: string | null) => void }[] = [];
  const made: string[] = [];
  const queue = new SessionOutbox({
    newId: () => `s${++ids}`,
    load: async () => opts.saved ?? [],
    save: () => {},
    create: (session) => new Promise((answer) => creates.push({ session, answer })),
    find: (session) => new Promise((answer) => finds.push({ session, answer })),
    created: async (session, id) => void made.push(`${session.text}=${id}`),
    projectOf: (id) => opts.projects?.get(id) ?? "gone",
    reachable: opts.reachable,
    schedule: (run, ms) => {
      const timer = { at: now + ms, run, cancelled: false };
      timers.push(timer);
      return () => { timer.cancelled = true; };
    },
    now: () => now,
  });
  const tick = async (ms: number) => {
    now += ms;
    for (const timer of timers.filter((t) => !t.cancelled && t.at <= now)) {
      timer.cancelled = true;
      timer.run();
    }
    await flush();
  };
  const states = () => queue.all().map((s) => [s.text, s.state]);
  return { queue, creates, finds, made, tick, states };
}

const flush = () => new Promise((resolve) => setTimeout(resolve, 0));

describe("SessionOutbox", () => {
  // George, 2 Jan 2027: offline, New session in "Test" with "Test queued message" got "Couldn't start it".
  test("offline, a new session is kept and shown at once, and starts when the machine is back", async () => {
    let up = false;
    const { queue, creates, made, states } = rig({ reachable: () => up });
    await queue.ready();
    queue.add(input());
    expect(states()).toEqual([["Test queued message", "waiting"]]);
    expect(queue.inProject("m1", "proj").map((s) => s.title)).toEqual(["Test queued message"]);
    expect(creates).toHaveLength(0);

    up = true;
    queue.nudge("m1");
    expect(states()).toEqual([["Test queued message", "starting"]]);
    creates[0].answer({ kind: "created", id: "sess-1" });
    await flush();
    expect(made).toEqual(["Test queued message=sess-1"]);
    expect(states()).toEqual([]);
  });

  test("after a try whose answer was lost, looks for the session it may have started before starting another", async () => {
    const { queue, creates, finds, made, tick } = rig();
    await queue.ready();
    queue.add(input());
    creates[0].answer({ kind: "unreachable" });
    await flush();
    await tick(BACKOFF_MS[0]);
    expect(finds).toHaveLength(1);
    finds[0].answer("sess-made");
    await flush();
    expect(made).toEqual(["Test queued message=sess-made"]);
    expect(creates).toHaveLength(1);
  });

  test("a session in a project the phone is still making waits for it, then lands in it", async () => {
    const projects = new Map<string, "pending" | "gone">([["phone-project-1", "pending"]]);
    const { queue, creates, states } = rig({ projects });
    await queue.ready();
    const s = queue.add(input({ projectId: null, pendingProjectId: "phone-project-1" }));
    expect(states()).toEqual([["Test queued message", "waiting"]]);
    expect(creates).toHaveLength(0);
    expect(queue.inProject("m1", "phone-project-1").map((x) => x.id)).toEqual([s.id]);

    projects.delete("phone-project-1");
    queue.projectMade("phone-project-1", "real-proj");
    expect(creates).toHaveLength(1);
    expect(creates[0].session).toMatchObject({ projectId: "real-proj", pendingProjectId: null });
  });

  test("a session whose project went (removed before it was made) waits for you, with the reason", async () => {
    const { queue, states } = rig({ projects: new Map() });
    await queue.ready();
    const s = queue.add(input({ projectId: null, pendingProjectId: "phone-project-gone" }));
    expect(states()).toEqual([["Test queued message", "failed"]]);
    expect(queue.get(s.id)?.error).toBe("Its project wasn't made.");
  });
});

const harness = (type: string, over: Partial<HarnessInfo> = {}) =>
  ({ type, displayName: type, available: true, state: "ready", isDefault: false, userEnabled: true, ...over }) as HarnessInfo;
const pending = (over: Partial<PendingSession> = {}): PendingSession => ({
  ...input(), id: "s1", queuedAt: 0, state: "waiting", error: null, tried: false, title: "Test queued message", ...over,
});

describe("requestFor", () => {
  test("with no harness picked, starts on the machine's default, in a new worktree of a repository, in its project", () => {
    const built = requestFor(pending(), [harness("claude-code"), harness("opencode2", { isDefault: true })], [{ path: "D:/src/demo-app" } as never]);
    expect(built.ok).toBe(true);
    if (!built.ok) return;
    expect(built.harness.type).toBe("opencode2");
    expect(built.request.directory).toBe("D:/src/demo-app");
    expect(built.request.options).toMatchObject({ harnessType: "opencode2", isolationStrategy: "worktree", projectId: "proj", initialPrompt: "Test queued message" });
  });

  test("keeps the harness and model picked while that harness is ready; drops the model on another", () => {
    const model = { providerId: "p", modelId: "m" } as never;
    const picked = requestFor(pending({ harnessType: "claude-code", model }), [harness("claude-code"), harness("opencode2", { isDefault: true })], []);
    expect(picked.ok && picked.request.options).toMatchObject({ harnessType: "claude-code", model });
    const gone = requestFor(pending({ harnessType: "claude-code", model }), [harness("claude-code", { state: "not-working" }), harness("opencode2", { isDefault: true })], []);
    expect(gone.ok && gone.request.options.harnessType).toBe("opencode2");
    expect(gone.ok && "model" in gone.request.options).toBe(false);
  });

  test("a folder that isn't one of the machine's repositories is used as it is; no harness ready is a refusal", () => {
    const plain = requestFor(pending(), [harness("opencode2")], []);
    expect(plain.ok && plain.request.options.isolationStrategy).toBe("existing");
    expect(requestFor(pending(), [harness("opencode2", { state: "not-working", reason: "Not set up." })], [])).toEqual({ ok: false, error: "Not set up." });
  });
});

describe("sessionMadeByEarlierTry", () => {
  const item = (id: string, over: Partial<SessionListItem> & { title?: string } = {}) =>
    ({ session: { id, title: over.title ?? "Test queued message" }, projectId: "proj", workspaceDirectory: "D:/src/demo-app/.worktrees/x", sourceDirectory: "D:/src/demo-app", parentSessionId: null, ...over }) as unknown as SessionListItem;

  test("is a new session of yours in the same project and folder, with the request's title", () => {
    const s = pending({ known: ["older"] });
    expect(sessionMadeByEarlierTry(s, [item("older"), item("new")])).toBe("new");
    expect(sessionMadeByEarlierTry(s, [item("other", { title: "Something else" })])).toBeNull();
    expect(sessionMadeByEarlierTry(s, [item("spawned", { parentSessionId: "p" })])).toBeNull();
    expect(sessionMadeByEarlierTry(s, [item("elsewhere", { projectId: "other" })])).toBeNull();
    expect(sessionMadeByEarlierTry(s, [item("older")])).toBeNull();
  });
});

describe("pendingSessionLabel and titleFor", () => {
  test("say where it is", () => {
    expect(pendingSessionLabel({ state: "waiting", error: null, pendingProjectId: null }, "GEORGE-DESKTOP", false)).toBe("Waiting for GEORGE-DESKTOP");
    expect(pendingSessionLabel({ state: "waiting", error: null, pendingProjectId: "p" }, "GEORGE-DESKTOP", true)).toBe("Waiting for its project");
    expect(pendingSessionLabel({ state: "starting", error: null, pendingProjectId: null }, "x", true)).toBe("Starting…");
    expect(pendingSessionLabel({ state: "failed", error: "No harness.", pendingProjectId: null }, "x", true)).toBe("Not started: No harness.");
    expect(titleFor("Test queued message\nmore")).toBe("Test queued message");
  });
});
