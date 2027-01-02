import { describe, expect, test } from "bun:test";
import type { ConnectionState, MachineHub } from "./hub";
import { FleetManager } from "./manager";
import { MachinesStore, type KeyValueStorage } from "./machines-core";
import { Outbox } from "./outbox-core";

/** A hub that connects at once when started, and counts its starts and stops. */
class CountingHub {
  state: ConnectionState = "offline";
  lastHeard = 0;
  starts = 0;
  stops = 0;
  /** Off, a start only gets as far as "connecting" (the network silently gone): `to` moves it on. */
  static connectOnStart = true;
  reconnects = 0;
  constructor(_route: unknown, private onState: (s: ConnectionState) => void, private onLive: () => void = () => {}) {}
  /** As the real hub: stopped, it's no longer wanted, and only start (or restart) wants it again. */
  wanted = false;
  start() {
    this.starts++;
    this.wanted = true;
    this.to(CountingHub.connectOnStart ? "connected" : "connecting");
  }
  reconnectNow() {
    if (!this.wanted || this.state === "connected") return;
    this.reconnects++;
    this.to(CountingHub.connectOnStart ? "connected" : "connecting");
  }
  to(state: ConnectionState) {
    this.state = state;
    this.onState(state);
    if (state === "connected") this.onLive();
  }
  /** Off, a stop never finishes (SignalR stopping a connect that hangs). */
  static stopFinishes = true;
  restarts = 0;
  stop(): Promise<void> {
    this.stops++;
    this.wanted = false;
    this.state = "offline";
    this.onState("offline");
    return CountingHub.stopFinishes ? Promise.resolve() : new Promise(() => {});
  }
  restart() {
    this.restarts++;
    this.wanted = true;
    this.to(CountingHub.connectOnStart ? "connected" : "connecting");
  }
  markSignedOut() {}
  subscribeSessions() {
    return () => {};
  }
}

function memory(): KeyValueStorage {
  const data = new Map<string, string>();
  return { get: async (k) => data.get(k) ?? null, set: async (k, v) => void data.set(k, v), remove: async (k) => void data.delete(k) };
}

async function setup(baseUrl = "http://127.0.0.1:1") {
  CountingHub.connectOnStart = true;
  CountingHub.stopFinishes = true;
  const hubs: CountingHub[] = [];
  const store = new MachinesStore(memory());
  await store.add({ machineId: "desk", machineName: "GEORGE-DESKTOP", baseUrl, token: "k", deviceId: "d", pairedAt: 1 });
  const manager = new FleetManager(store, undefined, ((route: unknown, onState: (s: ConnectionState) => void, onLive: () => void) => {
    const hub = new CountingHub(route, onState, onLive);
    hubs.push(hub);
    return hub as unknown as MachineHub;
  }) as never);
  const end = Date.now() + 2000;
  while (!hubs.length || !manager.isConnected("desk")) {
    if (Date.now() > end) throw new Error("no hub");
    await new Promise((r) => setTimeout(r, 5));
  }
  return { manager, hub: hubs[0] };
}

describe("the phone's own network", () => {
  test("gone: every machine is unreachable at once, sends on their way are called off, and the socket stops trying", async () => {
    const { manager, hub } = await setup();
    const send = manager.whileConnected("desk");
    manager.setNetwork(false);
    expect(manager.isConnected("desk")).toBe(false);
    expect(send.signal.aborted).toBe(true);
    expect(hub.stops).toBe(1);
    // A new send is called off before it starts.
    expect(manager.whileConnected("desk").signal.aborted).toBe(true);
    // The app coming to the front while there's no network doesn't start the socket.
    const starts = hub.starts;
    manager.setForeground(true);
    expect(hub.starts).toBe(starts);
    send.done();
  });

  test("back: the socket connects again at once, without waiting out its retry pause", async () => {
    const { manager, hub } = await setup();
    manager.setNetwork(false);
    const starts = hub.starts;
    manager.setNetwork(true);
    expect(hub.starts).toBe(starts + 1);
    expect(manager.isConnected("desk")).toBe(true);
  });

  test("a probe that found the machine gone starts its connection over, so it reads as away now", async () => {
    const { manager, hub } = await setup();
    CountingHub.connectOnStart = false;
    manager.markUnreachable("desk");
    expect(manager.isConnected("desk")).toBe(false);
    expect(hub.restarts).toBe(1);
  });
});

const stateOf = (manager: FleetManager) => manager.snapshot().machines.find((m) => m.machineId === "desk")?.state;
const settle = async (ms = 200) => {
  const end = Date.now() + ms;
  while (Date.now() < end) await new Promise((r) => setTimeout(r, 5));
};

describe("a machine known to be unreachable", () => {
  // The chat says "Checking for new messages…" while the machine's connection is being made: once the phone knows the
  // machine can't be reached, that gives way to its queued messages waiting for the machine.
  test("found gone by a probe: reads offline while its connection tries again, until it's back", async () => {
    const { manager, hub } = await setup();
    CountingHub.connectOnStart = false;
    manager.markUnreachable("desk");
    await settle(20);
    expect(hub.state).toBe("connecting");
    expect(stateOf(manager)).toBe("offline");
    hub.to("connected");
    expect(stateOf(manager)).toBe("connected");
  });

  test("a connection trying again over a network gone silent reads offline once a probe gets no answer", async () => {
    const { manager, hub } = await setup();
    // SignalR noticed (30 s on), and its tries hang. The machine's address doesn't answer (127.0.0.1:1).
    hub.to("reconnecting");
    expect(stateOf(manager)).toBe("reconnecting");
    await settle();
    expect(stateOf(manager)).toBe("offline");
    expect(manager.snapshot().machines[0].offlineSince).not.toBeNull();
  });

  test("the OS asked again (at a send, or the app coming to the front) says there's no network: away at once", async () => {
    const { manager } = await setup();
    const send = manager.whileConnected("desk");
    manager.setNetworkCheck(async () => ({ type: "NONE", isConnected: false, isInternetReachable: false }));
    manager.recheckNetwork();
    await settle(20);
    expect(manager.isConnected("desk")).toBe(false);
    expect(send.signal.aborted).toBe(true);
    expect(stateOf(manager)).toBe("offline");
  });
});

describe("a network change the OS still calls connected", () => {
  // In airplane mode with a VPN up (Tailscale), Android keeps the VPN as the default network: expo-network says
  // type "VPN", isConnected true, though nothing gets through. Any change of the network has every machine probed.
  test("has every machine probed at once: one that doesn't answer is unreachable, and sends to it are called off", async () => {
    const { manager } = await setup();
    const send = manager.whileConnected("desk");
    // Nothing gets through: the connection, made again, hangs.
    CountingHub.connectOnStart = false;
    manager.networkChanged({ type: "VPN", isConnected: true, isInternetReachable: false });
    expect(manager.isConnected("desk")).toBe(true);
    await settle();
    expect(manager.isConnected("desk")).toBe(false);
    expect(send.signal.aborted).toBe(true);
    expect(stateOf(manager)).toBe("offline");
  });

  test("none at all is offline at once, without waiting for a probe", async () => {
    const { manager } = await setup();
    manager.networkChanged({ type: "NONE", isConnected: false, isInternetReachable: false });
    expect(manager.isConnected("desk")).toBe(false);
  });
});

/** The machine's probe (GET /api/version) through a stand-in fetch: answered while `up`, no answer otherwise. */
function machineAt() {
  const machine = { up: true };
  const real = globalThis.fetch;
  globalThis.fetch = (async (url: string) => {
    if (!machine.up) throw new TypeError("Network request failed");
    return new Response(JSON.stringify(String(url).endsWith("/api/version") ? { version: "1" } : []), { status: 200 });
  }) as unknown as typeof fetch;
  return { machine, url: "http://desk.test", close: () => void (globalThis.fetch = real) };
}

describe("the way back", () => {
  test("network returns: the machine is reconnected at once, not after its retry pause, and the queue goes", async () => {
    const { manager, hub } = await setup();
    const sent: string[] = [];
    const outbox = new Outbox({
      newId: () => "m1", load: async () => [], save: () => {},
      reachable: (id) => manager.isConnected(id),
      send: async (m) => { sent.push(m.text); return { kind: "sent" }; },
    });
    manager.onMachineLive((id) => outbox.nudge(id));
    await outbox.ready();
    // Offline a while: the connection lost and waiting out a long retry pause, the message queued.
    CountingHub.connectOnStart = false;
    hub.to("reconnecting");
    outbox.add("desk", "s1", "Hello");
    expect(sent).toEqual([]);

    CountingHub.connectOnStart = true;
    manager.networkChanged({ type: "WIFI", isConnected: true, isInternetReachable: true });
    expect(hub.reconnects).toBe(1);
    expect(manager.isConnected("desk")).toBe(true);
    await settle(20);
    expect(sent).toEqual(["Hello"]);
  });

  test("with no word from the OS (a VPN up throughout), a machine away is probed every few seconds and reconnected once it answers", async () => {
    const m = machineAt();
    try {
      const { manager, hub } = await setup(m.url);
      Object.assign(manager, { awayProbeMs: 100 });
      m.machine.up = false;
      CountingHub.connectOnStart = false;
      manager.markUnreachable("desk");
      await settle(50);
      expect(stateOf(manager)).toBe("offline");
      const reconnects = hub.reconnects;

      m.machine.up = true;
      CountingHub.connectOnStart = true;
      // Every awayProbeMs (PROBE_EVERY_MS, 5 s, in the app).
      const end = Date.now() + 1_000;
      while (!manager.isConnected("desk") && Date.now() < end) await settle(50);
      expect(manager.isConnected("desk")).toBe(true);
      expect(hub.reconnects).toBe(reconnects + 1);
    } finally {
      m.close();
    }
  });

  // George had to restart the app: the probe found the machine gone, stopping its hanging connect never finished, and
  // the hub was never started again.
  test("the machine found gone while the old connection won't stop: it comes back when the network does, no restart", async () => {
    const m = machineAt();
    try {
      const { manager, hub } = await setup(m.url);
      Object.assign(manager, { awayProbeMs: 100 });
      m.machine.up = false;
      CountingHub.connectOnStart = false;
      CountingHub.stopFinishes = false;
      manager.markUnreachable("desk");
      await settle(50);
      expect(manager.isConnected("desk")).toBe(false);

      // Airplane mode off: no word from the OS (a VPN up throughout), but the machine answers again.
      m.machine.up = true;
      CountingHub.connectOnStart = true;
      const end = Date.now() + 1_000;
      while (!manager.isConnected("desk") && Date.now() < end) await settle(50);
      expect(manager.isConnected("desk")).toBe(true);
    } finally {
      m.close();
    }
  });
});
