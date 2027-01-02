import { describe, expect, test } from "bun:test";
import type { ConnectionState, MachineHub } from "./hub";
import { FleetManager } from "./manager";
import { MachinesStore, type KeyValueStorage } from "./machines-core";

/** A hub that connects at once when started, and counts its starts and stops. */
class CountingHub {
  state: ConnectionState = "offline";
  lastHeard = 0;
  starts = 0;
  stops = 0;
  /** Off, a start only gets as far as "connecting" (the network silently gone): `to` moves it on. */
  static connectOnStart = true;
  constructor(_route: unknown, private onState: (s: ConnectionState) => void) {}
  start() {
    this.starts++;
    this.to(CountingHub.connectOnStart ? "connected" : "connecting");
  }
  to(state: ConnectionState) {
    this.state = state;
    this.onState(state);
  }
  async stop() {
    this.stops++;
    this.state = "offline";
    this.onState("offline");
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

async function setup() {
  CountingHub.connectOnStart = true;
  const hubs: CountingHub[] = [];
  const store = new MachinesStore(memory());
  await store.add({ machineId: "desk", machineName: "GEORGE-DESKTOP", baseUrl: "http://127.0.0.1:1", token: "k", deviceId: "d", pairedAt: 1 });
  const manager = new FleetManager(store, undefined, ((route: unknown, onState: (s: ConnectionState) => void) => {
    const hub = new CountingHub(route, onState);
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
    manager.markUnreachable("desk");
    expect(manager.isConnected("desk")).toBe(false);
    await new Promise((r) => setTimeout(r, 0));
    expect(hub.starts).toBe(2);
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
