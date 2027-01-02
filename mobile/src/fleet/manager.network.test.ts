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
  constructor(_route: unknown, private onState: (s: ConnectionState) => void) {}
  start() {
    this.starts++;
    this.state = "connected";
    this.onState("connected");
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
