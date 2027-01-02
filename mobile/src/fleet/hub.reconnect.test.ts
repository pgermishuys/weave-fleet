import { describe, expect, test } from "bun:test";
import type { HubConnection } from "@microsoft/signalr";
import { MachineHub } from "./hub";

/** SignalR's connection as the network leaves it: a start that fails, holds, or hangs (a VPN swallowing packets). */
class FakeConnection {
  stopped = false;
  constructor(private outcome: "holds" | "fails" | "hangs") {}
  on() {}
  onreconnecting() {}
  onreconnected() {}
  onclose() {}
  start(): Promise<void> {
    if (this.outcome === "hangs") return new Promise(() => {});
    return this.outcome === "holds" ? Promise.resolve() : Promise.reject(new Error("WebSocket failed to connect"));
  }
  stop(): Promise<void> {
    this.stopped = true;
    // SignalR's stop waits for a start still on its way: with the start hanging, so does the stop.
    return this.outcome === "hangs" ? new Promise(() => {}) : Promise.resolve();
  }
  async invoke() {
    return undefined;
  }
}

class TestHub extends MachineHub {
  built: FakeConnection[] = [];
  next: "holds" | "fails" | "hangs" = "holds";
  protected connectTimeoutMs = 40;
  protected connectTo(): HubConnection {
    const connection = new FakeConnection(this.next);
    this.built.push(connection);
    return connection as unknown as HubConnection;
  }
}

const until = async (ok: () => boolean, ms: number) => {
  const end = Date.now() + ms;
  while (!ok()) {
    if (Date.now() > end) return false;
    await new Promise((r) => setTimeout(r, 2));
  }
  return true;
};

describe("the way back", () => {
  test("a connect that hangs is given up after a while and tried again", async () => {
    const hub = new TestHub({ baseUrl: "http://m", token: "k" }, () => {}, () => {});
    hub.next = "hangs";
    hub.start();
    await until(() => hub.built.length === 1, 100);
    hub.next = "holds";
    // Given up at 40 ms, then the first retry pause (1 s).
    expect(await until(() => hub.state === "connected", 1_500)).toBe(true);
    expect(hub.built[0].stopped).toBe(true);
  });

  test("reconnectNow: a hung attempt is dropped and the machine connected to at once", async () => {
    const hub = new TestHub({ baseUrl: "http://m", token: "k" }, () => {}, () => {});
    Object.assign(hub, { connectTimeoutMs: 60_000 });
    hub.next = "hangs";
    hub.start();
    await until(() => hub.built.length === 1, 100);
    hub.next = "holds";
    hub.reconnectNow();
    expect(await until(() => hub.state === "connected", 50)).toBe(true);
    expect(hub.built[0].stopped).toBe(true);
  });

  test("reconnectNow: a retry pause isn't waited out", async () => {
    let lives = 0;
    const hub = new TestHub({ baseUrl: "http://m", token: "k" }, () => {}, () => lives++);
    hub.next = "fails";
    hub.start();
    await until(() => hub.state === "offline" && hub.built.length === 1, 100);
    hub.next = "holds";
    hub.reconnectNow();
    expect(await until(() => hub.state === "connected", 50)).toBe(true);
    expect(lives).toBe(1);
  });

  test("reconnectNow leaves a stopped or connected hub alone", async () => {
    const hub = new TestHub({ baseUrl: "http://m", token: "k" }, () => {}, () => {});
    hub.reconnectNow();
    expect(hub.built).toHaveLength(0);
    hub.start();
    await until(() => hub.state === "connected", 100);
    hub.reconnectNow();
    expect(hub.built).toHaveLength(1);
  });

  test("restart: a connection found dead starts over at once, without waiting for the old one to stop", async () => {
    const hub = new TestHub({ baseUrl: "http://m", token: "k" }, () => {}, () => {});
    Object.assign(hub, { connectTimeoutMs: 60_000 });
    hub.start();
    await until(() => hub.state === "connected", 100);
    // The network went: the next connect hangs, and so does stopping it.
    hub.next = "hangs";
    hub.restart();
    await until(() => hub.built.length === 2, 100);
    hub.restart();
    await until(() => hub.built.length === 3, 100);
    expect(hub.built[1].stopped).toBe(true);
    // The network is back.
    hub.next = "holds";
    hub.reconnectNow();
    expect(await until(() => hub.state === "connected", 50)).toBe(true);
    expect(hub.built).toHaveLength(4);
  });
});
