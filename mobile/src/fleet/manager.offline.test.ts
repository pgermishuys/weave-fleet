import { describe, expect, test } from "bun:test";
import type { SessionListItem } from "./api";
import type { ConnectionState, MachineHub } from "./hub";
import { FleetManager } from "./manager";
import { MachinesStore, type KeyValueStorage } from "./machines-core";
import { OfflineStore, type Disk } from "./offline-core";

/** A hub whose machine never answers: the phone is offline. */
class AwayHub {
  state: ConnectionState = "offline";
  start() {}
  async stop() {}
  markSignedOut() {}
  subscribeSessions() {
    return () => {};
  }
}

const item = (id: string): SessionListItem => ({
  instanceId: "i", workspaceId: "w", workspaceDirectory: "/home/me/src/shop", workspaceDisplayName: "shop", isolationStrategy: "existing",
  sessionStatus: "idle", instanceStatus: "running", lifecycleStatus: "running", retentionStatus: "kept", typedInstanceStatus: "running",
  isHidden: false, harnessType: "opencode", tags: [], branch: "main",
  session: { id, title: "Plan the weekly shop", time: { created: 1, updated: 1 } } as SessionListItem["session"],
} as SessionListItem);

function memory(): KeyValueStorage & Disk {
  const data = new Map<string, string>();
  return {
    get: async (k) => data.get(k) ?? null, set: async (k, v) => void data.set(k, v), remove: async (k) => void data.delete(k),
    read: async (k) => data.get(k) ?? null, write: async (k, v) => void data.set(k, v),
  };
}

async function until(check: () => boolean, ms = 2000) {
  const end = Date.now() + ms;
  while (!check()) {
    if (Date.now() > end) throw new Error("timed out");
    await new Promise((r) => setTimeout(r, 5));
  }
}

describe("the phone's copy of the sessions list", () => {
  test("a machine that can't be reached shows the sessions it listed last time", async () => {
    const offline = new OfflineStore(memory());
    offline.saveList("studio", { items: [item("s1")], projects: [] });
    await offline.flush();
    const store = new MachinesStore(memory());
    await store.add({ machineId: "studio", machineName: "studio", baseUrl: "http://192.168.1.42:2113", token: "k", deviceId: "d", pairedAt: 1 });
    const manager = new FleetManager(store, undefined, () => new AwayHub() as unknown as MachineHub, undefined, offline);
    await until(() => manager.itemsOf("studio").length > 0);
    expect(manager.itemsOf("studio").map((i) => i.session.id)).toEqual(["s1"]);
  });
});
