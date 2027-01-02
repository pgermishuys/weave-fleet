import { describe, expect, test } from "bun:test";
import { againstConversation, BACKOFF_MS, deliveryFor, Outbox, outcomeOf, SENT_KEEP_MS, type QueuedMessage, type SendOutcome } from "./outbox-core";

/** A clock you move by hand, and the sends the outbox made, each answered when the test says. */
function rig(saved: QueuedMessage[] = [], reachable: (machineId: string) => boolean = () => true) {
  let now = 1_000;
  let ids = 0;
  const timers: { at: number; run: () => void; cancelled: boolean }[] = [];
  const sends: { message: QueuedMessage; answer: (outcome: SendOutcome) => void }[] = [];
  const disk: QueuedMessage[][] = [];
  const outbox = new Outbox({
    newId: () => `q${++ids}`,
    load: async () => saved,
    save: (messages) => void disk.push(messages),
    send: (message) => new Promise((answer) => sends.push({ message, answer })),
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
  return { outbox, sends, disk, tick, states: (s = "s1") => outbox.forSession("m1", s).map((m) => [m.text, m.state]) };
}

const flush = () => new Promise((resolve) => setTimeout(resolve, 0));

describe("Outbox", () => {
  test("sends a session's messages one at a time, in order", async () => {
    const { outbox, sends, states } = rig();
    await outbox.ready();
    outbox.add("m1", "s1", "first");
    outbox.add("m1", "s1", "second");

    expect(sends.map((s) => s.message.text)).toEqual(["first"]);
    expect(states()).toEqual([["first", "sending"], ["second", "waiting"]]);

    sends[0].answer({ kind: "sent" });
    await flush();
    expect(sends.map((s) => s.message.text)).toEqual(["first", "second"]);
    expect(states()).toEqual([["second", "sending"]]);
  });

  test("sends different sessions side by side", async () => {
    const { outbox, sends } = rig();
    await outbox.ready();
    outbox.add("m1", "s1", "to one");
    outbox.add("m1", "s2", "to two");

    expect(sends.map((s) => s.message.text)).toEqual(["to one", "to two"]);
  });

  test("keeps a sent message, with the message it became, until the conversation shows it", async () => {
    const { outbox, sends, states } = rig();
    await outbox.ready();
    const queued = outbox.add("m1", "s1", "hello");
    sends[0].answer({ kind: "sent", messageId: "msg-9" });
    await flush();

    expect(outbox.forSession("m1", "s1")).toMatchObject([{ state: "sent", messageId: "msg-9" }]);
    outbox.settle([queued.id]);
    expect(states()).toEqual([]);
  });

  test("lets a sent message go by itself if the conversation never shows it", async () => {
    const { outbox, sends, states, tick } = rig();
    await outbox.ready();
    outbox.add("m1", "s1", "hello");
    sends[0].answer({ kind: "sent", messageId: "msg-9" });
    await flush();

    await tick(SENT_KEEP_MS);
    expect(states()).toEqual([]);
  });

  test("a sent message doesn't hold up the next one", async () => {
    const { outbox, sends } = rig();
    await outbox.ready();
    outbox.add("m1", "s1", "first");
    outbox.add("m1", "s1", "second");
    sends[0].answer({ kind: "sent", messageId: "msg-1" });
    await flush();

    expect(sends.map((s) => s.message.text)).toEqual(["first", "second"]);
  });

  test("with the machine away, tries again under the same id, waiting longer each time", async () => {
    const { outbox, sends, tick } = rig();
    await outbox.ready();
    outbox.add("m1", "s1", "hello");
    sends[0].answer({ kind: "unreachable" });
    await flush();

    await tick(BACKOFF_MS[0] - 1);
    expect(sends).toHaveLength(1);
    await tick(1);
    expect(sends).toHaveLength(2);
    expect(sends[1].message.id).toBe(sends[0].message.id);

    sends[1].answer({ kind: "unreachable" });
    await flush();
    await tick(BACKOFF_MS[0]);
    expect(sends).toHaveLength(2);
    await tick(BACKOFF_MS[1] - BACKOFF_MS[0]);
    expect(sends).toHaveLength(3);
  });

  test("goes at once when the machine comes back, without waiting out the pause", async () => {
    const { outbox, sends } = rig();
    await outbox.ready();
    outbox.add("m1", "s1", "hello");
    sends[0].answer({ kind: "unreachable" });
    await flush();

    outbox.nudge("m1");
    expect(sends).toHaveLength(2);
  });

  test("a refused message waits for you, holding back the ones behind it", async () => {
    const { outbox, sends, states, tick } = rig();
    await outbox.ready();
    const first = outbox.add("m1", "s1", "first");
    outbox.add("m1", "s1", "second");
    sends[0].answer({ kind: "refused", error: "The session was deleted." });
    await flush();
    await tick(60_000);

    expect(states()).toEqual([["first", "failed"], ["second", "waiting"]]);
    expect(outbox.forSession("m1", "s1")[0].error).toBe("The session was deleted.");
    expect(sends).toHaveLength(1);

    outbox.retry(first.id);
    expect(sends).toHaveLength(2);
    expect(sends[1].message.text).toBe("first");
  });

  test("removing a refused message lets the next one go", async () => {
    const { outbox, sends, states } = rig();
    await outbox.ready();
    const first = outbox.add("m1", "s1", "first");
    outbox.add("m1", "s1", "second");
    sends[0].answer({ kind: "refused", error: "No." });
    await flush();

    expect(outbox.remove(first.id)).toBe(true);
    expect(states()).toEqual([["second", "sending"]]);
  });

  test("won't remove a message on its way or already sent", async () => {
    const { outbox, sends } = rig();
    await outbox.ready();
    const sending = outbox.add("m1", "s1", "hello");
    expect(outbox.remove(sending.id)).toBe(false);

    sends[0].answer({ kind: "sent", messageId: "msg-1" });
    await flush();
    expect(outbox.remove(sending.id)).toBe(false);
  });

  test("keeps the queue on the phone, and after a restart sends what was waiting or on its way", async () => {
    const saved: QueuedMessage[] = [
      { id: "a", machineId: "m1", sessionId: "s1", text: "was sending", queuedAt: 1, state: "sending", error: null },
      { id: "b", machineId: "m1", sessionId: "s2", text: "was sent", queuedAt: 2, state: "sent", error: null, messageId: "msg-1" },
    ];
    const { outbox, sends, disk } = rig(saved);
    await outbox.ready();
    await flush();

    expect(sends.map((s) => [s.message.id, s.message.text])).toEqual([["a", "was sending"]]);
    expect(outbox.forSession("m1", "s2")).toEqual([]);
    expect(disk.at(-1)?.map((m) => m.id)).toEqual(["a"]);
  });
});

describe("outcomeOf", () => {
  test("no answer, a sign-in problem, a timeout, too many requests or a server error mean try again later", () => {
    for (const status of [0, 401, 408, 429, 500, 503]) {
      expect(outcomeOf(Object.assign(new Error("x"), { status }))).toEqual({ kind: "unreachable" });
    }
    expect(outcomeOf(new TypeError("Network request failed"))).toEqual({ kind: "unreachable" });
  });

  test("any other answer is a refusal, with the machine's words", () => {
    expect(outcomeOf(Object.assign(new Error("That session is gone."), { status: 404 })))
      .toEqual({ kind: "refused", error: "That session is gone." });
  });
});

describe("againstConversation", () => {
  const message = (id: string, state: QueuedMessage["state"], messageId?: string): QueuedMessage =>
    ({ id, machineId: "m1", sessionId: "s1", text: id, queuedAt: 1, state, error: null, messageId });

  test("draws what's queued, and a sent message until the conversation shows it", () => {
    const queued = [message("a", "sent", "msg-1"), message("b", "sent", "msg-2"), message("c", "waiting")];
    const { show, settled } = againstConversation(queued, new Set(["msg-1"]));
    expect(show.map((m) => m.id)).toEqual(["b", "c"]);
    expect(settled).toEqual(["a"]);
  });
});

describe("deliveryFor", () => {
  const harnesses = [
    { type: "claude-code", capabilities: { supportsSteering: true, steersByDefault: true } },
    { type: "opencode", capabilities: { supportsSteering: true, steersByDefault: false } },
    { type: "pi", capabilities: { supportsSteering: false } },
  ];

  // A prompt that isn't steered waits on the machine for a running turn to end, holding the send open the whole turn:
  // the phone reads it as unsent, and a dropped connection makes it try again and again.
  test("steers into a harness that steers by default, as the desktop's Enter does", () => {
    expect(deliveryFor("claude-code", harnesses)).toBe("steer");
  });

  test("sends as usual where the harness doesn't steer by default, can't steer, or isn't known", () => {
    expect(deliveryFor("opencode", harnesses)).toBeUndefined();
    expect(deliveryFor("pi", harnesses)).toBeUndefined();
    expect(deliveryFor("claude-code", undefined)).toBeUndefined();
    expect(deliveryFor(undefined, harnesses)).toBeUndefined();
  });

  test("doesn't try a machine whose connection is down: the message waits, without a spinner, until it's back", async () => {
    let up = false;
    const { outbox, sends, states } = rig([], () => up);
    await outbox.ready();
    outbox.add("m1", "s1", "while away");

    expect(sends).toHaveLength(0);
    expect(states()).toEqual([["while away", "waiting"]]);

    up = true;
    outbox.nudge("m1");
    expect(sends.map((s) => s.message.text)).toEqual(["while away"]);
    expect(states()).toEqual([["while away", "sending"]]);
  });

  test("a send called off as the connection goes waits for the machine, not for the pause", async () => {
    let up = true;
    const { outbox, sends, states, tick } = rig([], () => up);
    await outbox.ready();
    outbox.add("m1", "s1", "cut off");
    up = false;
    sends[0].answer({ kind: "unreachable" });
    await flush();
    expect(states()).toEqual([["cut off", "waiting"]]);

    // The pause runs out while the machine is still away: no try.
    await tick(BACKOFF_MS[0]);
    expect(sends).toHaveLength(1);

    up = true;
    outbox.nudge("m1");
    expect(sends.map((s) => s.message.id)).toEqual(["q1", "q1"]);
  });

  test("the machine coming back drops a send still on its way and sends again under the same id; the old answer changes nothing", async () => {
    const { outbox, sends, states } = rig();
    await outbox.ready();
    outbox.add("m1", "s1", "stuck");
    outbox.add("m1", "s1", "behind");

    outbox.nudge("m1");
    expect(sends.map((s) => s.message.id)).toEqual(["q1", "q1"]);
    expect(states()).toEqual([["stuck", "sending"], ["behind", "waiting"]]);

    // The first try's answer turning up late: the queue is already on the second.
    sends[0].answer({ kind: "unreachable" });
    await flush();
    expect(states()).toEqual([["stuck", "sending"], ["behind", "waiting"]]);

    sends[1].answer({ kind: "sent" });
    await flush();
    expect(sends.map((s) => s.message.text)).toEqual(["stuck", "stuck", "behind"]);
  });
});
