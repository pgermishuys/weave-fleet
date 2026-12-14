import { onDomainEvent } from "@/composables/on-domain-event";
import { onBeforeUnmount, toValue, watch, type MaybeRefOrGetter } from "vue";
import { apiFetchOn } from "@/lib/api-client";
import { useMachineTarget, type MachineTarget } from "@/lib/machine-target";
import { isAppEvent, isCanvasEvent, type AppUpdated, type CanvasEvent } from "@/lib/domain-events";
import { contributeDeclaredKinds, contributeOffModKinds, isDeclaredKind, isServerCanvasKind } from "@/lib/canvas-registry";
import { CANVAS_KINDS_PREFERENCE_KEY } from "@/lib/canvas-kinds";
import { forgetDeclaredKinds, loadDeclaredKinds } from "@/lib/declared-canvas";
import { usePreferencesStore } from "@/stores/preferences";
import type { ServerCanvasSnapshot } from "@/lib/server-canvas";
import { useAppRunsStore } from "@/stores/app-runs";
import { serverCanvasTabId, useCanvasesStore } from "@/stores/canvases";
import { onReconnect, useWeaveSocket } from "@/composables/use-weave-socket";

function canvasesPath(sessionId: string): string {
  return `/api/sessions/${encodeURIComponent(sessionId)}/canvases`;
}

export async function fetchServerCanvases(machine: MachineTarget, sessionId: string): Promise<ServerCanvasSnapshot[]> {
  const response = await apiFetchOn(machine.connection, canvasesPath(sessionId));
  if (!response.ok) throw new Error(`HTTP ${response.status}`);
  const body: unknown = await response.json();
  if (!Array.isArray(body)) return [];
  // A kind this client doesn't show (a retired one from an older server) is left out, not turned into an empty tab.
  // A mod's kind whose mod is off still has its canvas, with a note saying so.
  contributeOffModKinds(body as ServerCanvasSnapshot[]);
  return (body as ServerCanvasSnapshot[]).filter((canvas) => isServerCanvasKind(canvas?.kind));
}

/**
 * Close a server canvas: the tab goes at once, and the server sends
 * `canvas.closed`, which then finds nothing to remove. If the server refuses,
 * the session's canvases are loaded again so the tab comes back.
 */
export async function closeServerCanvas(machine: MachineTarget, sessionId: string, canvasId: string): Promise<void> {
  const store = useCanvasesStore();
  store.applyCanvasEvent({ type: "canvas.closed", payload: { sessionId, canvasId } });

  try {
    const response = await apiFetchOn(machine.connection, `${canvasesPath(sessionId)}/${encodeURIComponent(canvasId)}`, { method: "DELETE" });
    if (!response.ok) throw new Error(`HTTP ${response.status}`);
  } catch (error) {
    console.warn(`Failed to close canvas ${canvasId}:`, error);
    try {
      store.setServerCanvases(sessionId, await fetchServerCanvases(machine, sessionId));
    } catch {
      // The next session switch or reconnect loads them again.
    }
  }
}

/**
 * Bring a server canvas forward: at once when its tab is open here, and through Fleet, which reopens it if it
 * was closed and tells every open client (`canvas.updated`, `canvas.focused`).
 */
export async function focusServerCanvas(machine: MachineTarget, sessionId: string, canvasId: string): Promise<void> {
  const store = useCanvasesStore();
  store.activate(sessionId, serverCanvasTabId(canvasId));

  try {
    const response = await apiFetchOn(machine.connection, `${canvasesPath(sessionId)}/${encodeURIComponent(canvasId)}/focus`, { method: "POST" });
    if (!response.ok) throw new Error(`HTTP ${response.status}`);
  } catch (error) {
    console.warn(`Failed to focus canvas ${canvasId}:`, error);
  }
}

/**
 * Keeps the active session's server canvases in the canvases store: loads
 * them when the session opens and on reconnect, and applies canvas events
 * from the session topic. Canvas events aren't replayed after a disconnect,
 * so a reconnect reloads the list. It also passes `app.updated` to the
 * app-runs store, for the apps browser canvases show.
 */
export function useServerCanvases(sessionId: MaybeRefOrGetter<string | null | undefined>): void {
  const machine = useMachineTarget();
  const store = useCanvasesStore();
  const appRuns = useAppRunsStore();

  // Apps browser canvases show: the store keeps them current, and a page Fleet reloaded pulses its tabs.
  function applyAppEvent(event: AppUpdated): void {
    appRuns.applyEvent(event);
    if (event.payload.reason !== "reloaded") return;
    for (const canvas of store.sessionCanvases(event.payload.sessionId).canvases) {
      if (canvas.browser?.appId === event.payload.appId) store.markUpdated(canvas.id);
    }
  }
  const { subscribeV2 } = useWeaveSocket(machine);
  const preferences = usePreferencesStore();
  preferences.ensureLoaded();

  // Events that arrive while a list is loading are replayed on top of it,
  // because the list may have been read before them.
  let loading: { sessionId: string; buffered: CanvasEvent[] } | null = null;
  let loadId = 0;

  async function load(id: string): Promise<void> {
    const current = ++loadId;
    const pending = { sessionId: id, buffered: [] as CanvasEvent[] };
    loading = pending;

    try {
      const list = await fetchServerCanvases(machine, id);
      if (current !== loadId) return;
      store.setServerCanvases(id, list);
      for (const event of pending.buffered) store.applyCanvasEvent(event);
    } catch (error) {
      console.warn(`Failed to load canvases for session ${id}:`, error);
    } finally {
      if (loading === pending) loading = null;
    }
  }

  // Labs → Canvas kinds: the kinds the server declares join the registry while it's on, and the session's canvases load again to
  // show their tabs. Off, nothing is asked, and the tabs go before their kinds do.
  let declaredOn = false;
  watch(
    () => preferences.get(CANVAS_KINDS_PREFERENCE_KEY, "false") === "true",
    async (on) => {
      const id = toValue(sessionId);
      if (on) {
        declaredOn = true;
        contributeDeclaredKinds(await loadDeclaredKinds(id ?? ""));
        if (id) void load(id);
        return;
      }

      // Never on, nothing to take away: no request.
      if (!declaredOn) return;
      declaredOn = false;
      forgetDeclaredKinds();
      if (id) {
        try {
          store.setServerCanvases(id, (await fetchServerCanvases(machine, id)).filter((canvas) => !isDeclaredKind(canvas.kind)));
        } catch {
          // The tabs stay until the next load; their kinds stay with them.
          return;
        }
      }
      contributeDeclaredKinds([]);
    },
    { immediate: true },
  );

  // A mod was turned on or off, or changed: its kinds come and go, and the canvases load again to show or hide their tabs.
  async function refreshKinds(id: string): Promise<void> {
    if (!declaredOn) return;
    forgetDeclaredKinds();
    contributeDeclaredKinds(await loadDeclaredKinds(id));
    await load(id);
  }

  // `mods.changed` says the switch moved; the host loads the mod a moment later and says so with a `mod.ui` that names nothing
  // (the same one every open session redraws on), which is when the mod's kinds are really there.
  const refresh = () => {
    const id = toValue(sessionId);
    if (id) void refreshKinds(id);
  };
  const stopModsChanged = [
    onDomainEvent(machine, "sessions", "mods.changed", refresh),
    onDomainEvent(machine, "sessions", "mod.ui", ({ payload }) => {
      if (!payload.sessionId && !payload.site && !payload.mod) refresh();
    }),
  ];

  watch(
    () => toValue(sessionId) ?? "",
    (id, previous, onCleanup) => {
      if (!id) return;
      // A draft mod's kinds are the session's own: a different session may declare different ones.
      if (declaredOn && previous !== undefined) void loadDeclaredKinds(id).then((kinds) => contributeDeclaredKinds(kinds));

      const unsubscribe = subscribeV2(
        `session:${id}`,
        () => {
          // Canvases load from the REST endpoint; snapshots don't carry them.
        },
        (event) => {
          if (isAppEvent(event) && event.payload.sessionId === id) {
            applyAppEvent(event);
            return;
          }
          if (!isCanvasEvent(event) || event.payload.sessionId !== id) return;
          store.applyCanvasEvent(event);
          if (loading?.sessionId === id) loading.buffered.push(event);
        },
      );
      void load(id);

      onCleanup(() => {
        unsubscribe();
        loadId += 1;
        loading = null;
      });
    },
    { immediate: true },
  );

  const stopReconnect = onReconnect(machine, () => {
    const id = toValue(sessionId);
    if (id) void load(id);
  });

  onBeforeUnmount(() => {
    stopReconnect();
    for (const stop of stopModsChanged) stop();
  });
}
