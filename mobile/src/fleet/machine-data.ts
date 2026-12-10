// What the app reads from one machine beyond its sessions list: its harnesses and repositories, a project's older
// sessions, a folder's worktrees and a harness's models. Each is read when a screen first wants it, kept, and read again
// when the machine reconnects; screens only read them (useMachineData).
import type { HarnessCatalog, HarnessInfo, ScannedRepository, WorktreeInfo } from "@fleet/api/client";
import type { MachineApi, SessionListItem } from "./api";
import { NO_PROJECT } from "./projects-core";
import { Resource, ResourceMap } from "./resource";

export class MachineData {
  readonly harnesses: Resource<HarnessInfo[]>;
  readonly repositories: Resource<ScannedRepository[]>;
  /** A project's sessions, more than the newest 100 the app keeps across projects. Scratch reads none: its are in the list. */
  readonly projectSessions: ResourceMap<string, SessionListItem[]>;
  readonly worktrees: ResourceMap<string, WorktreeInfo[]>;
  readonly catalogs: ResourceMap<{ harnessType: string; directory?: string }, HarnessCatalog>;
  private version = 0;
  private listeners = new Set<() => void>();

  constructor(api: () => MachineApi | undefined) {
    const changed = () => this.publish();
    const call = <T>(read: (api: MachineApi) => Promise<T>) => {
      const machine = api();
      return machine ? read(machine) : Promise.reject(new Error("The machine isn't connected."));
    };
    this.harnesses = new Resource(() => call((a) => a.harnesses()), changed);
    this.repositories = new Resource(() => call(async (a) => (await a.repositories()).repositories), changed);
    this.projectSessions = new ResourceMap((id) => id, (id) => (id === NO_PROJECT ? Promise.resolve([]) : call((a) => a.projectSessions(id))), changed);
    this.worktrees = new ResourceMap((path) => path, (path) => call(async (a) => (await a.worktrees(path)).worktrees), changed);
    this.catalogs = new ResourceMap(
      ({ harnessType, directory }) => `${harnessType}\n${directory ?? ""}`,
      ({ harnessType, directory }) => call((a) => a.catalog(harnessType, directory)),
      changed,
    );
  }

  subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  };

  /** Changes whenever any of it does. */
  snapshot = (): number => this.version;

  /** After a reconnect: read again what screens have read. */
  refreshAll(): void {
    this.harnesses.refresh();
    this.repositories.refresh();
    this.projectSessions.refreshAll();
    this.worktrees.refreshAll();
    this.catalogs.refreshAll();
  }

  private publish() {
    this.version += 1;
    for (const listener of this.listeners) listener();
  }
}
