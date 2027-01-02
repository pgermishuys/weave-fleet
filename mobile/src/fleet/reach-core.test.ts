import { describe, expect, test } from "bun:test";
import { networkOnline, PROBE_AFTER_MS, PROBE_EVERY_MS, whileConnected } from "./reach-core";

function app(connected: boolean) {
  const listeners = new Set<() => void>();
  const state = { connected };
  return {
    state,
    listeners,
    connected: () => state.connected,
    subscribe: (listener: () => void) => {
      listeners.add(listener);
      return () => void listeners.delete(listener);
    },
    change(connected: boolean) {
      state.connected = connected;
      for (const listener of [...listeners]) listener();
    },
  };
}

describe("whileConnected", () => {
  test("is aborted at once when the machine isn't connected", () => {
    const a = app(false);
    const { signal } = whileConnected(a.connected, a.subscribe);
    expect(signal.aborted).toBe(true);
    expect(a.listeners.size).toBe(0);
  });

  test("is aborted when the connection goes, and stops listening", () => {
    const a = app(true);
    const { signal } = whileConnected(a.connected, a.subscribe);
    a.change(true);
    expect(signal.aborted).toBe(false);

    a.change(false);
    expect(signal.aborted).toBe(true);
    expect(a.listeners.size).toBe(0);
  });

  test("done stops listening: a later drop doesn't abort a send that's over", () => {
    const a = app(true);
    const { signal, done } = whileConnected(a.connected, a.subscribe);
    done();
    a.change(false);
    expect(signal.aborted).toBe(false);
    expect(a.listeners.size).toBe(0);
  });
});


/** A clock you move by hand, and a probe answered when the test says. */
function watched(opts: { heard?: number } = {}) {
  let now = 10_000;
  const timers: { at: number; run: () => void; cancelled: boolean }[] = [];
  const probes: ((there: boolean) => void)[] = [];
  let unreachable = 0;
  const listeners = new Set<() => void>();
  const w = whileConnected({
    connected: () => true,
    subscribe: (l) => { listeners.add(l); return () => void listeners.delete(l); },
    probe: () => new Promise<boolean>((answer) => probes.push(answer)),
    lastHeard: () => opts.heard ?? 0,
    onUnreachable: () => unreachable++,
    schedule: (run, ms) => {
      const t = { at: now + ms, run, cancelled: false };
      timers.push(t);
      return () => { t.cancelled = true; };
    },
    now: () => now,
  });
  const tick = async (ms: number) => {
    now += ms;
    for (const t of timers.filter((x) => !x.cancelled && x.at <= now)) { t.cancelled = true; t.run(); }
    await new Promise((r) => setTimeout(r, 0));
  };
  return { ...w, probes, tick, unreachable: () => unreachable, setHeard: (at: number) => { opts.heard = at; }, now: () => now };
}

describe("a send with nothing heard from its machine", () => {
  test("is called off within PROBE_AFTER_MS + the probe when the probe gets no answer (Wi-Fi up, machine gone)", async () => {
    const w = watched();
    await w.tick(PROBE_AFTER_MS - 1);
    expect(w.probes).toHaveLength(0);
    await w.tick(1);
    expect(w.probes).toHaveLength(1);
    w.probes[0](false);
    await w.tick(0);
    expect(w.signal.aborted).toBe(true);
    expect(w.unreachable()).toBe(1);
  });

  test("keeps waiting while the machine answers, probing again every PROBE_EVERY_MS", async () => {
    const w = watched();
    await w.tick(PROBE_AFTER_MS);
    w.probes[0](true);
    await w.tick(0);
    expect(w.signal.aborted).toBe(false);
    await w.tick(PROBE_EVERY_MS);
    expect(w.probes).toHaveLength(2);
  });

  test("isn't probed while the machine has been heard from lately (a long turn, a worktree being made)", async () => {
    const w = watched();
    w.setHeard(10_000 + PROBE_AFTER_MS - 1000);
    await w.tick(PROBE_AFTER_MS);
    expect(w.probes).toHaveLength(0);
    expect(w.signal.aborted).toBe(false);
  });

  test("once done, is never probed or called off", async () => {
    const w = watched();
    w.done();
    await w.tick(PROBE_AFTER_MS * 3);
    expect(w.probes).toHaveLength(0);
    expect(w.signal.aborted).toBe(false);
  });
});

describe("networkOnline", () => {
  test("is offline only when the OS says there's no network at all", () => {
    expect(networkOnline({ type: "NONE", isConnected: false, isInternetReachable: false })).toBe(false);
    expect(networkOnline({ type: "WIFI", isConnected: false })).toBe(false);
    // Wi-Fi with no internet: a machine on the local network or the tailnet may still answer.
    expect(networkOnline({ type: "WIFI", isConnected: true, isInternetReachable: false })).toBe(true);
    expect(networkOnline({ type: "UNKNOWN" })).toBe(true);
    expect(networkOnline(null)).toBe(true);
  });
});
