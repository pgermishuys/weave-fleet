import { defineStore } from "pinia";
import { shallowRef, watch } from "vue";
import type { SessionListItem } from "@/api/client";
import { useMachinesStore } from "@/stores/machines";
import { useSessionsStore } from "@/stores/sessions";

const KEY = "weave:session-unread";
const MAX_ENTRIES = 200;

/** Statuses where the session is at work or needs someone: a session that leaves "active" for anything else is finished. */
const STILL_GOING = new Set(["active", "waiting_input", "error", "running"]);

function load(): string[] {
  try {
    const parsed: unknown = JSON.parse(localStorage.getItem(KEY) ?? "[]");
    return Array.isArray(parsed) ? parsed.filter((id): id is string => typeof id === "string") : [];
  } catch {
    return [];
  }
}

/**
 * Which sessions finished a turn while they weren't the open session, so their row shows the blue dot until they're
 * opened. Fleet keeps no "last viewed" for a session, so the page works it out itself: it sees a session go from working
 * to finished (live, in the list it already holds for every machine) and the id stays in this browser's localStorage.
 * A session that already looked finished when the page loaded isn't marked: only a turn this page watched end is.
 */
export const useSessionUnreadStore = defineStore("session-unread", () => {
  const sessionsStore = useSessionsStore();
  const machines = useMachinesStore();

  const unread = shallowRef<ReadonlySet<string>>(new Set(load()));
  /** What the page saw each session's status as last. Not kept: a reload starts from what the list says. */
  const lastStatus = new Map<string, string>();

  function save(): void {
    try {
      localStorage.setItem(KEY, JSON.stringify([...unread.value].slice(-MAX_ENTRIES)));
    } catch {
      // Without storage the dots don't survive a reload; nothing else breaks.
    }
  }

  function isUnread(sessionId: string): boolean {
    return unread.value.has(sessionId);
  }

  function markRead(sessionId: string): void {
    if (!unread.value.has(sessionId)) return;
    const next = new Set(unread.value);
    next.delete(sessionId);
    unread.value = next;
    save();
  }

  function markUnread(sessionId: string): void {
    if (unread.value.has(sessionId)) return;
    unread.value = new Set([...unread.value, sessionId]);
    save();
  }

  /** Takes a list of one machine: a session that stopped working while another one is open is unread. */
  function observe(items: readonly SessionListItem[]): void {
    for (const item of items) {
      const id = item.session.id;
      const was = lastStatus.get(id);
      lastStatus.set(id, item.sessionStatus);
      if (was === undefined || was === item.sessionStatus) continue;
      if (was === "active" && !STILL_GOING.has(item.sessionStatus) && sessionsStore.activeSessionId !== id) markUnread(id);
    }
  }

  // A session's row is patched in place as well as replaced, so the watch reads every status itself.
  const statuses = (items: readonly SessionListItem[]) => items.map((item) => `${item.session.id}:${item.sessionStatus}`).join(",");
  watch(() => statuses(sessionsStore.sessions), () => observe(sessionsStore.sessions), { immediate: true });
  watch(
    () => Object.values(machines.others).map((machine) => statuses(machine.sessions)).join("|"),
    () => {
      for (const machine of Object.values(machines.others)) observe(machine.sessions);
    },
    { immediate: true },
  );
  // Opening a session reads it, and a turn that ends while it's open never marks it.
  watch(() => sessionsStore.activeSessionId, (id) => {
    if (id) markRead(id);
  }, { immediate: true });

  return { unread, isUnread, markRead, markUnread };
});
