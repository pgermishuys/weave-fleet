import { describe, expect, test } from "bun:test";
import { Outbox, sendQueued, type QueuedMessage } from "./outbox-core";
import { PROBE_AFTER_MS, whileConnected } from "./reach-core";

const flush = async () => {
  for (let i = 0; i < 5; i++) await new Promise((resolve) => setTimeout(resolve, 0));
};
const never = <T,>() => new Promise<T>(() => {});

/**
 * The phone as George had it: the network gone without a word from the OS, and the machine's connection still reading
 * "connected" (SignalR takes 30 s to notice). Nothing the phone asks gets an answer: not the harness lookup before the
 * send, not the send, not the probe. A clock moved by hand.
 */
function silentlyOffline(opts: { harnessesKnown: boolean }) {
  let now = 50_000;
  const timers: { at: number; run: () => void; done: boolean }[] = [];
  const probes: ((there: boolean) => void)[] = [];
  let unreachable = 0;
  const schedule = (run: () => void, ms: number) => {
    const timer = { at: now + ms, run, done: false };
    timers.push(timer);
    return () => void (timer.done = true);
  };
  const lookups: number[] = [];
  const outbox = new Outbox({
    newId: () => "m1",
    load: async () => [],
    save: () => {},
    // The hub still says connected.
    reachable: () => true,
    schedule,
    now: () => now,
    send: (message) => sendQueued({
      reach: whileConnected({
        connected: () => true,
        subscribe: () => () => {},
        probe: () => new Promise<boolean>((answer) => probes.push(answer)),
        // The last event came in just before the network went.
        lastHeard: () => 50_000,
        onUnreachable: () => void unreachable++,
        schedule,
        now: () => now,
      }),
      delivery: () => {
        lookups.push(now);
        return opts.harnessesKnown ? Promise.resolve(undefined) : never();
      },
      prompt: () => never(),
    }),
  });
  return {
    outbox,
    probes,
    get unreachable() {
      return unreachable;
    },
    async advance(ms: number) {
      now += ms;
      for (const timer of timers.filter((t) => !t.done && t.at <= now)) {
        timer.done = true;
        timer.run();
      }
      await flush();
    },
  };
}

const stateOf = (outbox: Outbox) => outbox.forSession("desk", "s1").map((m: QueuedMessage) => m.state);

describe("a send made while the hub still says connected but the network is gone", () => {
  for (const harnessesKnown of [true, false]) {
    test(`shows as sending at once, then waits for the machine within seconds (harnesses ${harnessesKnown ? "known" : "not read yet"})`, async () => {
      const phone = silentlyOffline({ harnessesKnown });
      await phone.outbox.ready();
      phone.outbox.add("desk", "s1", "Hello");
      // Drawn at once, as sending, not nothing.
      expect(stateOf(phone.outbox)).toEqual(["sending"]);

      // Hearing nothing for PROBE_AFTER_MS, the machine is probed: the network event never came, so this is what finds it.
      await phone.advance(PROBE_AFTER_MS);
      expect(phone.probes).toHaveLength(1);
      phone.probes[0](false);
      await flush();

      // Waiting for the machine, a few seconds after Send, not half a minute; and the machine is marked away.
      expect(stateOf(phone.outbox)).toEqual(["waiting"]);
      expect(phone.unreachable).toBe(1);
    });
  }

  test("the probe starts 3 s after the send when the machine has been quiet", () => {
    expect(PROBE_AFTER_MS).toBe(3_000);
  });
});
