// React side of the fleet modules: the app-wide manager, foreground/background, and the session stream.
import { useCallback, useEffect, useMemo, useRef, useState, useSyncExternalStore } from "react";
import { AppState } from "react-native";
import { foregroundChange } from "~/fleet/foreground-core";
import { applyDomainEvent, createSessionStreamState, type SessionStreamState } from "@fleet/lib/domain-event-reducer";
import { isCanvasEvent, type DomainEvent } from "@fleet/lib/domain-events";
import type { SessionSnapshot } from "@fleet/lib/session-snapshot";
import { FleetManager } from "~/fleet/manager";
import { machines, storage } from "~/fleet/machines";
import { Roster } from "~/fleet/your-fleet-core";
import { applyCanvasEvent, pagesFromCanvases, type SessionPage } from "~/fleet/pages";
import { inProject, NO_PROJECT } from "~/fleet/projects-core";
import type { SessionListItem } from "~/fleet/api";

export const manager = new FleetManager(machines, undefined, undefined, new Roster(storage));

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
}

export const useFleet = () => useSyncExternalStore(manager.subscribe, manager.snapshot);

/** The session's activity status: the list's (which keeps `waiting_input`), else its stream's. */
export function useSessionActivity(machineId: string, sessionId: string, streamStatus: string | undefined): string | undefined {
  useFleet();
  return manager.activityOf(machineId, sessionId) ?? streamStatus;
}

/**
 * A session's live conversation: the web client's own reducer (client/src/lib/domain-event-reducer.ts), fed by the
 * machine's hub, with events applied once per frame like the web client does.
 */
export function useSessionStream(machineId: string, sessionId: string, onEvent?: (event: DomainEvent) => void, onSnapshot?: () => void) {
  const [state, setState] = useState<SessionStreamState | null>(null);
  const [title, setTitle] = useState("");
  const pending = useRef<DomainEvent[]>([]);
  const frame = useRef<number | null>(null);
  const onEventRef = useRef(onEvent);
  onEventRef.current = onEvent;
  const onSnapshotRef = useRef(onSnapshot);
  onSnapshotRef.current = onSnapshot;

  useEffect(() => {
    const hub = manager.hubFor(machineId);
    if (!hub) return;
    const flush = () => {
      frame.current = null;
      const events = pending.current.splice(0);
      setState((current) => {
        if (!current) return current;
        let next = current;
        for (const event of events) {
          try {
            next = applyDomainEvent(next, event);
          } catch (error) {
            console.warn(`Skipped a ${event.type} event:`, error);
          }
        }
        return next;
      });
    };
    const onSnapshot = (snapshot: SessionSnapshot) => {
      pending.current.length = 0;
      setTitle(snapshot.session.title);
      setState(createSessionStreamState(snapshot));
      onSnapshotRef.current?.();
    };
    const onLive = (event: DomainEvent) => {
      onEventRef.current?.(event);
      pending.current.push(event);
      if (frame.current === null) frame.current = requestAnimationFrame(flush);
    };
    const unsubscribe = hub.subscribeSession(sessionId, onSnapshot, onLive);
    return () => {
      unsubscribe();
      if (frame.current !== null) cancelAnimationFrame(frame.current);
      frame.current = null;
    };
  }, [machineId, sessionId]);

  return { state, title };
}

/**
 * A session's page canvases, kept live: read from GET …/canvases, then changed by the canvas events on the session's
 * topic. Pass `onEvent` every session event and call `reload` on each snapshot (first load, and after a reconnect,
 * when events may have been missed).
 */
export function useSessionPages(machineId: string, sessionId: string) {
  const [pages, setPages] = useState<SessionPage[]>([]);
  const generation = useRef(0);
  const reading = useRef(false);
  const reload = useCallback(() => {
    const api = manager.apiFor(machineId);
    if (!api) return;
    const mine = ++generation.current;
    reading.current = true;
    void api.canvases(sessionId).then((canvases) => {
      if (mine === generation.current) setPages(pagesFromCanvases(canvases));
    }).catch(() => {}).finally(() => {
      if (mine === generation.current) reading.current = false;
    });
  }, [machineId, sessionId]);
  const onEvent = useCallback((event: DomainEvent) => {
    if (!isCanvasEvent(event)) return;
    setPages((current) => applyCanvasEvent(current, event));
    // A read on its way may predate the event and would undo it when it lands: read again instead.
    if (reading.current) reload();
  }, [reload]);
  useEffect(reload, [reload]);
  return { pages, reload, onEvent };
}

/** The session's cut-off mark (Continue / Dismiss clear it through `session.interrupted`), live from the sessions list. */
export function useSessionInterruption(machineId: string, sessionId: string) {
  useFleet();
  return manager.interruptionOf(machineId, sessionId);
}

/**
 * One project's sessions on one machine: read from the machine (more than the newest 100 the app keeps across projects),
 * read again whenever the app reads its lists again, and kept live in between from those lists (a status change moves a
 * session between Needs you, Working and Recent at once).
 */
export function useProjectSessions(machineId: string, projectId: string) {
  const { listVersion } = useFleet();
  const [read, setRead] = useState<SessionListItem[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  useEffect(() => {
    const api = manager.apiFor(machineId);
    if (!api) return;
    let current = true;
    const fetch = projectId === NO_PROJECT ? Promise.resolve(null) : api.projectSessions(projectId);
    void fetch.then((items) => {
      if (!current) return;
      setRead(items);
      setError(null);
    }).catch((e: unknown) => {
      if (current) setError(e instanceof Error ? e.message : String(e));
    });
    return () => { current = false; };
  }, [machineId, projectId, listVersion]);
  const live = manager.itemsOf(machineId);
  const items = useMemo(() => {
    const byId = new Map(live.map((item) => [item.session.id, item]));
    // The newest sessions are in the app's own list, which events keep current: use those, add the older ones read here.
    const merged = new Map<string, SessionListItem>();
    for (const item of live) if (inProject(item, projectId)) merged.set(item.session.id, item);
    for (const item of read ?? []) if (!merged.has(item.session.id) && !byId.has(item.session.id)) merged.set(item.session.id, item);
    return [...merged.values()];
  }, [live, read, projectId]);
  return { items, loading: read === null && projectId !== NO_PROJECT && !error, error };
}
