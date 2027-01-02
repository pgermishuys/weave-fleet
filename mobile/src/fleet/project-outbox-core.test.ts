import { describe, expect, test } from "bun:test";
import { BACKOFF_MS } from "./outbox-core";
import { ATTEMPT_WAIT_MS, CREATED_WAIT_MS, madeByEarlierTry, pendingLabel, ProjectOutbox, type CreateOutcome, type PendingProject } from "./project-outbox-core";

/** A clock you move by hand; each create and find the queue made, answered when the test says. */
function rig(saved: PendingProject[] = [], reachable: (machineId: string) => boolean = () => true, afterCreated?: () => Promise<void>) {
  let now = 1_000;
  let ids = 0;
  const timers: { at: number; run: () => void; cancelled: boolean }[] = [];
  const creates: { project: PendingProject; answer: (outcome: CreateOutcome) => void }[] = [];
  const finds: { project: PendingProject; answer: (found: string | null | { kind: "unreachable" }) => void }[] = [];
  const made: string[] = [];
  const disk: PendingProject[][] = [];
  const queue = new ProjectOutbox({
    newId: () => `p${++ids}`,
    load: async () => saved,
    save: (projects) => void disk.push(projects),
    create: (project) => new Promise((answer) => creates.push({ project, answer })),
    find: (project) => new Promise((answer) => finds.push({ project, answer })),
    created: async (project, projectId) => {
      made.push(`${project.name}=${projectId}`);
      await afterCreated?.();
    },
    reachable,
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
  const states = () => queue.all().map((p) => [p.name, p.state]);
  return { queue, creates, finds, made, disk, tick, states };
}

const flush = () => new Promise((resolve) => setTimeout(resolve, 0));

describe("ProjectOutbox", () => {
  test("shows a project at once, makes it, and lets it go once the list has been read again", async () => {
    const { queue, creates, made, states } = rig();
    await queue.ready();
    const heard: string[] = [];
    queue.onCreated((project, id) => heard.push(`${project.id}=${id}`));

    queue.add("m1", "Checkout", "The new flow", []);
    expect(states()).toEqual([["Checkout", "creating"]]);
    expect(creates[0].project).toMatchObject({ name: "Checkout", description: "The new flow" });

    creates[0].answer({ kind: "created", projectId: "proj-1" });
    await flush();
    expect(made).toEqual(["Checkout=proj-1"]);
    expect(heard).toEqual(["p1=proj-1"]);
    expect(states()).toEqual([]);
  });

  test("makes one machine's projects one at a time, in order; other machines side by side", async () => {
    const { queue, creates } = rig();
    await queue.ready();
    queue.add("m1", "First", null, []);
    queue.add("m1", "Second", null, []);
    queue.add("m2", "Elsewhere", null, []);
    expect(creates.map((c) => c.project.name)).toEqual(["First", "Elsewhere"]);

    creates[0].answer({ kind: "created", projectId: "a" });
    await flush();
    expect(creates.map((c) => c.project.name)).toEqual(["First", "Elsewhere", "Second"]);
  });

  test("with the machine's connection down, waits without trying, and goes when it's back", async () => {
    let up = false;
    const { queue, creates, states } = rig([], () => up);
    await queue.ready();
    queue.add("m1", "Offline idea", null, null);
    expect(creates).toHaveLength(0);
    expect(states()).toEqual([["Offline idea", "waiting"]]);

    up = true;
    queue.nudge("m1");
    expect(creates).toHaveLength(1);
  });

  test("after a try whose answer was lost, looks for the project it may have made before making another", async () => {
    const { queue, creates, finds, made, tick, states } = rig();
    await queue.ready();
    queue.add("m1", "Checkout", null, ["old"]);
    creates[0].answer({ kind: "unreachable" });
    await flush();
    expect(states()).toEqual([["Checkout", "waiting"]]);
    expect(queue.all()[0].tried).toBe(true);

    await tick(BACKOFF_MS[0]);
    expect(finds).toHaveLength(1);
    expect(creates).toHaveLength(1);
    finds[0].answer("proj-made");
    await flush();
    expect(made).toEqual(["Checkout=proj-made"]);
    expect(creates).toHaveLength(1);
    expect(states()).toEqual([]);
  });

  test("makes it when the lost try didn't arrive", async () => {
    const { queue, creates, finds, tick } = rig();
    await queue.ready();
    queue.add("m1", "Checkout", null, []);
    creates[0].answer({ kind: "unreachable" });
    await flush();
    await tick(BACKOFF_MS[0]);
    finds[0].answer(null);
    await flush();
    expect(creates).toHaveLength(2);
  });

  test("a refused project waits for you, holding back the ones behind it; Try again makes it without looking", async () => {
    const { queue, creates, finds, states } = rig();
    await queue.ready();
    const first = queue.add("m1", "Bad", null, []);
    queue.add("m1", "Behind", null, []);
    creates[0].answer({ kind: "refused", error: "Name taken" });
    await flush();
    expect(states()).toEqual([["Bad", "failed"], ["Behind", "waiting"]]);
    expect(queue.get(first.id)?.error).toBe("Name taken");
    expect(creates).toHaveLength(1);

    queue.retry(first.id);
    expect(finds).toHaveLength(0);
    expect(creates.map((c) => c.project.name)).toEqual(["Bad", "Bad"]);
  });

  test("removing a refused project lets the next one go; one on its way can't be removed", async () => {
    const { queue, creates } = rig();
    await queue.ready();
    const bad = queue.add("m1", "Bad", null, []);
    queue.add("m1", "Next", null, []);
    expect(queue.remove(bad.id)).toBe(false);
    creates[0].answer({ kind: "refused", error: "No" });
    await flush();

    expect(queue.remove(bad.id)).toBe(true);
    expect(creates.map((c) => c.project.name)).toEqual(["Bad", "Next"]);
  });

  test("keeps the queue on the phone; one on its way when the app closed is looked for before it's made again", async () => {
    const saved: PendingProject = { id: "p9", machineId: "m1", name: "Kept", description: null, queuedAt: 1, state: "creating", error: null, tried: false, existing: [] };
    const { queue, finds, creates, disk } = rig([saved]);
    await queue.ready();
    await flush();
    expect(finds.map((f) => f.project.name)).toEqual(["Kept"]);
    expect(creates).toHaveLength(0);

    queue.add("m2", "New", null, null);
    expect(disk.at(-1)?.map((p) => p.name)).toEqual(["Kept", "New"]);
  });
});

describe("ProjectOutbox never leaves a project creating without a try on its way", () => {
  // The phone on 2 Jan 2027: "Test" was made, then the list read that follows (every machine's, one of them offline)
  // never ended; "Test" sat on Creating… and "Test2" waited behind it.
  test("a list read after it's made that never ends doesn't hold it, or the ones behind it", async () => {
    const { queue, creates, tick, states } = rig([], () => true, () => new Promise<void>(() => {}));
    await queue.ready();
    queue.add("m1", "Test", null, []);
    queue.add("m1", "Test2", null, []);
    creates[0].answer({ kind: "created", projectId: "made" });
    await flush();

    await tick(CREATED_WAIT_MS);
    expect(states()).toEqual([["Test2", "creating"]]);
    expect(creates.map((c) => c.project.name)).toEqual(["Test", "Test2"]);
  });

  // The phone again, online throughout: "Test2" was made once, but its row stayed on Creating… because the read of
  // every machine's list (one of them offline, its read never ending) held it.
  test("a made project leaves the saved queue and the screen hears it, even when the read after it never ends", async () => {
    const { queue, creates, disk, tick } = rig([], () => true, () => new Promise<void>(() => {}));
    await queue.ready();
    let heard = 0;
    queue.subscribe(() => heard++);
    const before = queue.snapshot();
    queue.add("m1", "Test2", null, []);
    creates[0].answer({ kind: "created", projectId: "0f947b95" });
    await flush();

    await tick(CREATED_WAIT_MS);
    expect(queue.all()).toEqual([]);
    expect(disk.at(-1)).toEqual([]);
    expect(queue.snapshot()).toBeGreaterThan(before);
    expect(heard).toBeGreaterThan(0);
  });

  test("a create that never answers goes back to waiting, and the next try looks for it first", async () => {
    const { queue, creates, finds, tick, states, made } = rig();
    await queue.ready();
    queue.add("m1", "Test", null, []);
    queue.add("m1", "Test2", null, []);

    await tick(ATTEMPT_WAIT_MS);
    expect(states()).toEqual([["Test", "waiting"], ["Test2", "waiting"]]);

    await tick(BACKOFF_MS[0]);
    expect(finds.map((f) => f.project.name)).toEqual(["Test"]);
    finds[0].answer("made-by-the-lost-try");
    await flush();
    expect(made).toEqual(["Test=made-by-the-lost-try"]);
    expect(creates.map((c) => c.project.name)).toEqual(["Test", "Test2"]);

    // The lost try's answer turning up late changes nothing.
    creates[0].answer({ kind: "created", projectId: "late" });
    await flush();
    expect(made).toEqual(["Test=made-by-the-lost-try"]);
  });

  test("a look for it that never answers goes back to waiting too", async () => {
    const { queue, creates, finds, tick, states } = rig();
    await queue.ready();
    queue.add("m1", "Test", null, []);
    creates[0].answer({ kind: "unreachable" });
    await flush();
    await tick(BACKOFF_MS[0]);
    expect(finds).toHaveLength(1);

    await tick(ATTEMPT_WAIT_MS);
    expect(states()).toEqual([["Test", "waiting"]]);
  });

  test("the machine coming back drops a try still on its way and goes again, looking for it first", async () => {
    const { queue, creates, finds, states } = rig();
    await queue.ready();
    queue.add("m1", "Test", null, []);
    expect(states()).toEqual([["Test", "creating"]]);

    queue.nudge("m1");
    expect(finds.map((f) => f.project.name)).toEqual(["Test"]);
    expect(states()).toEqual([["Test", "creating"]]);
    finds[0].answer(null);
    await flush();
    expect(creates).toHaveLength(2);
  });
});

describe("madeByEarlierTry", () => {
  test("is a project of that name the machine didn't have when it was queued", () => {
    const projects = [{ id: "old", name: "Checkout" }, { id: "new", name: "Checkout" }, { id: "x", name: "Other" }];
    expect(madeByEarlierTry({ name: "Checkout", existing: ["old"] }, projects)).toBe("new");
    expect(madeByEarlierTry({ name: "Checkout", existing: ["old", "new"] }, projects)).toBeNull();
    expect(madeByEarlierTry({ name: "Missing", existing: [] }, projects)).toBeNull();
  });
});

describe("pendingLabel", () => {
  test("says where it is", () => {
    expect(pendingLabel({ state: "waiting", error: null }, "Studio", false)).toBe("Waiting for Studio");
    expect(pendingLabel({ state: "waiting", error: null }, "Studio", true)).toBe("Waiting to be created");
    expect(pendingLabel({ state: "creating", error: null }, "Studio", true)).toBe("Creating…");
    expect(pendingLabel({ state: "failed", error: "Name taken" }, "Studio", true)).toBe("Not created: Name taken");
  });
});
