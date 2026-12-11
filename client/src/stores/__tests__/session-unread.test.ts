import { createPinia, setActivePinia } from "pinia";
import { nextTick } from "vue";
import { beforeEach, describe, expect, it } from "vitest";
import type { SessionListItem } from "@/api/client";
import { useSessionsStore } from "@/stores/sessions";
import { useSessionUnreadStore } from "@/stores/session-unread";

function item(id: string, sessionStatus: string): SessionListItem {
  return { session: { id, title: id, time: { created: 1, updated: 2 }, tags: [] }, sessionStatus } as unknown as SessionListItem;
}

describe("session unread", () => {
  beforeEach(() => {
    localStorage.clear();
    setActivePinia(createPinia());
  });

  it("marks a session whose turn ended while another was open, and clears it when opened", async () => {
    const sessions = useSessionsStore();
    sessions.setSessions([item("a", "active"), item("b", "idle")]);
    const unread = useSessionUnreadStore();
    sessions.setActiveSessionId("b");
    await nextTick();

    sessions.setSessions([item("a", "idle"), item("b", "idle")]);
    await nextTick();
    expect(unread.isUnread("a")).toBe(true);
    expect(unread.isUnread("b")).toBe(false);
    expect(JSON.parse(localStorage.getItem("weave:session-unread")!)).toEqual(["a"]);

    sessions.setActiveSessionId("a");
    await nextTick();
    expect(unread.isUnread("a")).toBe(false);
  });

  it("doesn't mark the open session, a session that was already finished on load, or one that stops on a question", async () => {
    const sessions = useSessionsStore();
    sessions.setSessions([item("a", "active"), item("b", "idle"), item("c", "active")]);
    const unread = useSessionUnreadStore();
    sessions.setActiveSessionId("a");
    await nextTick();

    sessions.setSessions([item("a", "idle"), item("b", "idle"), item("c", "waiting_input")]);
    await nextTick();
    expect(unread.unread.size).toBe(0);
  });
});
