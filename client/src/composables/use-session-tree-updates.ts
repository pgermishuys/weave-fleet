import { onMounted, onUnmounted } from "vue";
import { onGlobalEvent, onReconnect } from "@/composables/use-signalr-socket";
import { liveTarget } from "@/lib/machine-target";
import type { DomainEvent } from "@/lib/domain-events";
import { useSessionTreeStore } from "@/stores/session-tree";

/** How long activity changes gather before the counts they move are fetched once. */
export const TREE_ACTIVITY_SETTLE_MS = 1000;

/** The sessions whose rows an event describes, created or changed. */
const ROW_EVENTS = new Set(["session_created", "session_changed", "session_unarchived"]);
/** The sessions an event takes out of the list. */
const GONE_EVENTS = new Set(["session_archived", "session_deleted"]);
/** Events that move a session's state or activity (a turn, or work it left running), and so the counts above it. */
const ACTIVITY_EVENTS = new Set(["activity_status", "session_activity", "work.started", "work.ended"]);

function sessionIdOf(event: DomainEvent): string | null {
  const payload = event.payload as { sessionId?: unknown } | null | undefined;
  return typeof payload?.sessionId === "string" ? payload.sessionId : null;
}

/**
 * Keeps the sidebar's session tree current from the live machine's "sessions" topic: a created or changed session is
 * fetched and filed, an archived or deleted one leaves, and activity refreshes the counts above it (gathered, then
 * fetched once). After a reconnect, everything on screen is fetched again: events sent meanwhile are gone.
 */
export function useSessionTreeUpdates(): void {
  const tree = useSessionTreeStore();
  const stops: Array<() => void> = [];
  const pending = new Set<string>();
  let timer: ReturnType<typeof setTimeout> | null = null;

  function settle(): void {
    timer = null;
    const ids = [...pending];
    pending.clear();
    void tree.loadProjects();
    // A loaded row and the loaded rows above it; one that isn't loaded yet is fetched, and lands in its project's list
    // if that project is loaded (it's the newest activity there now).
    const loaded = ids.filter((id) => tree.rowOf(id));
    const unknown = ids.filter((id) => !tree.rowOf(id));
    for (const id of loaded) void tree.refreshWithAncestors(id);
    if (unknown.length > 0 && [...tree.roots.values()].some((state) => state.loaded)) void tree.refreshRows(unknown);
  }

  function handle(event: DomainEvent): void {
    const id = sessionIdOf(event);
    if (ROW_EVENTS.has(event.type)) {
      void tree.loadProjects();
      if (id) {
        void tree.refreshRows([id]).then(() => {
          if (tree.rowOf(id)) void tree.refreshWithAncestors(id);
        });
      }
      return;
    }
    if (GONE_EVENTS.has(event.type)) {
      void tree.loadProjects();
      if (!id) return;
      const parent = tree.rowOf(id)?.treeParentId ?? null;
      tree.removeRow(id);
      if (parent && tree.rowOf(parent)) void tree.refreshWithAncestors(parent);
      return;
    }
    if (ACTIVITY_EVENTS.has(event.type) && id) {
      pending.add(id);
      timer ??= setTimeout(settle, TREE_ACTIVITY_SETTLE_MS);
    }
  }

  onMounted(() => {
    stops.push(onGlobalEvent(liveTarget(), "sessions", handle));
    stops.push(onReconnect(liveTarget(), () => void tree.refreshLoaded()));
  });

  onUnmounted(() => {
    for (const stop of stops.splice(0)) stop();
    if (timer) clearTimeout(timer);
    timer = null;
  });
}
