// React side of the fleet modules: the app-wide manager and foreground/background, and the hooks screens read the
// stores through. Screens keep no data of their own: what they show is in the manager, a session's store or a machine's.
import { useEffect, useMemo, useSyncExternalStore } from "react";
import { AppState } from "react-native";
import * as Network from "expo-network";
import { foregroundChange } from "~/fleet/foreground-core";
import { FleetManager } from "~/fleet/manager";
import { machines, storage } from "~/fleet/machines";
import { offline } from "~/fleet/offline";
import { makeOutbox } from "~/fleet/outbox";
import { makeProjectOutbox } from "~/fleet/project-outbox";
import { makeSessionOutbox } from "~/fleet/session-outbox";
import { networkOnline } from "~/fleet/reach-core";
import { Roster } from "~/fleet/your-fleet-core";
import type { MachineData } from "~/fleet/machine-data";
import { mergeProjectItems } from "~/fleet/projects-core";
import type { Resource, ResourceState } from "~/fleet/resource";

export const manager = new FleetManager(machines, undefined, undefined, new Roster(storage), offline);
/** Messages sent but not yet taken by their machine, sent in order as each machine can be reached. */
export const outbox = makeOutbox(manager);

/** Projects made on the phone that their machine hasn't made yet, made in order as each machine can be reached. */
export const projectOutbox = makeProjectOutbox(manager);

/** New sessions started on the phone that their machine hasn't started yet; one in a pending project waits for it. */
export const sessionOutbox = makeSessionOutbox(manager, projectOutbox);

/** The new sessions still waiting to start in one project (its id, or the phone's id for a pending one), oldest first. */
export function usePendingSessions(machineId: string, projectId: string) {
  const version = useSyncExternalStore(sessionOutbox.subscribe, sessionOutbox.snapshot);
  return useMemo(() => sessionOutbox.inProject(machineId, projectId), [version, machineId, projectId]); // eslint-disable-line react-hooks/exhaustive-deps
}

/** The projects still waiting to be made, oldest first. */
export function usePendingProjects() {
  const version = useSyncExternalStore(projectOutbox.subscribe, projectOutbox.snapshot);
  return useMemo(() => projectOutbox.all(), [version]); // eslint-disable-line react-hooks/exhaustive-deps
}

/** A session's messages still in the outbox, oldest first. */
export function useQueued(machineId: string, sessionId: string) {
  const version = useSyncExternalStore(outbox.subscribe, outbox.snapshot);
  return useMemo(() => outbox.forSession(machineId, sessionId), [version, machineId, sessionId]); // eslint-disable-line react-hooks/exhaustive-deps
}

/** Stops the sockets while the app is in the background and starts them again when it comes back. */
export function useForegroundConnections() {
  useEffect(() => {
    // Compared with the manager's own state, not a copy kept here: on Android, Back on the first screen ends the
    // activity (the manager pauses), and reopening mounts this again with the app already "active", so a copy would
    // start out in front and never resume the sockets. "inactive" is iOS's Control Center, app switcher or a
    // permission alert: the app is still in front, and coming back from it is not coming back from the background.
    const sync = (state: string) => {
      const change = foregroundChange(manager.isForeground, state);
      if (change !== null) manager.setForeground(change);
    };
    sync(AppState.currentState ?? "");
    const subscription = AppState.addEventListener("change", sync);
    return () => subscription.remove();
  }, []);
  // The phone's own network: with none at all (airplane mode, Wi-Fi off and no data) every machine is away at once,
  // instead of when each socket notices; when it's back they connect again at once.
  // Some phones tell of a change late, or not at all (seen on an Honor with MagicOS): the OS is asked again at each
  // send and each time the app comes to the front. Only the type and isConnected count: isInternetReachable can sit at
  // true or null for a while after the network has gone.
  useEffect(() => {
    let current = true;
    manager.setNetworkCheck(() => Network.getNetworkStateAsync().then((state) => (current ? networkOnline(state) : null)));
    manager.recheckNetwork();
    const subscription = Network.addNetworkStateListener((state) => manager.setNetwork(networkOnline(state)));
    const front = AppState.addEventListener("change", (state) => { if (state === "active") manager.recheckNetwork(); });
    return () => { current = false; subscription.remove(); front.remove(); };
  }, []);
}

export const useFleet = () => useSyncExternalStore(manager.subscribe, manager.snapshot);

/** The session's activity status: the list's (which keeps `waiting_input`), else its stream's. */
export function useSessionActivity(machineId: string, sessionId: string, streamStatus: string | undefined): string | undefined {
  useFleet();
  return manager.activityOf(machineId, sessionId) ?? streamStatus;
}

/**
 * One session as its store keeps it: the conversation (the web client's reducer, fed by the machine's hub), the pages,
 * the asks, the terminals and what fills the context. Screens showing the same session share the one store.
 */
export function useSession(machineId: string, sessionId: string) {
  const store = useMemo(() => manager.sessionStore(machineId, sessionId), [machineId, sessionId]);
  const view = useSyncExternalStore(store.subscribe, store.snapshot);
  return { ...view, store };
}

const noSubscription = () => () => {};
const noVersion = () => -1;

/** What the app has read from a machine beyond its sessions list (harnesses, repositories, …); undefined for one it doesn't know. */
export function useMachineData(machineId: string | undefined): MachineData | undefined {
  useFleet();
  const data = machineId ? manager.dataOf(machineId) : undefined;
  useSyncExternalStore(data?.subscribe ?? noSubscription, data?.snapshot ?? noVersion);
  return data;
}

/** A resource's state, read the first time a screen shows it. */
export function useResource<T>(resource: Resource<T> | undefined): ResourceState<T> {
  useEffect(() => resource?.ensure(), [resource]);
  return resource?.state ?? IDLE;
}
const IDLE: ResourceState<never> = { value: undefined, loading: false, error: null };

/** The session's cut-off mark (Continue / Dismiss clear it through `session.interrupted`), live from the sessions list. */
export function useSessionInterruption(machineId: string, sessionId: string) {
  useFleet();
  return manager.interruptionOf(machineId, sessionId);
}

/**
 * One project's sessions on one machine: the older ones its store read, with the newest from the app's live list (a
 * status change moves a session between Needs you, Working and Recent at once).
 */
export function useProjectSessions(machineId: string, projectId: string, enabled = true) {
  useFleet();
  const data = useMachineData(machineId);
  // A project the phone is still making has nothing on the machine to read yet.
  const read = useResource(enabled ? data?.projectSessions.get(projectId) : undefined);
  const live = manager.itemsOf(machineId);
  const items = useMemo(() => mergeProjectItems(live, read.value ?? [], projectId), [live, read.value, projectId]);
  const retry = () => void data?.projectSessions.get(projectId).load();
  return { items, loading: enabled && read.value === undefined && !read.error, error: read.error, retry };
}
