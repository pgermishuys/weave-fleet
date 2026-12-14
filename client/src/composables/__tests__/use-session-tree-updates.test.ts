import { enableAutoUnmount, mount } from "@vue/test-utils";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { defineComponent } from "vue";
import type { DomainEvent } from "@/lib/domain-events";
import { TREE_ACTIVITY_SETTLE_MS, useSessionTreeUpdates } from "@/composables/use-session-tree-updates";
import { useSessionTreeStore } from "@/stores/session-tree";

const { handlers, reconnects, answers, asked } = vi.hoisted(() => ({
  handlers: [] as Array<(event: DomainEvent) => void>,
  reconnects: [] as Array<() => void>,
  answers: new Map<string, unknown>(),
  asked: [] as string[],
}));

vi.mock("@/composables/use-signalr-socket", () => ({
  onGlobalEvent: (_machine: unknown, _topic: string, handler: (event: DomainEvent) => void) => {
    handlers.push(handler);
    return () => handlers.splice(handlers.indexOf(handler), 1);
  },
  onReconnect: (_machine: unknown, callback: () => void) => {
    reconnects.push(callback);
    return () => reconnects.splice(reconnects.indexOf(callback), 1);
  },
}));

vi.mock("@/lib/api-client", () => ({
  apiFetch: vi.fn(async (path: string) => {
    asked.push(path);
    const body = answers.get(path);
    return body === undefined ? new Response("", { status: 404 }) : new Response(JSON.stringify(body), { status: 200 });
  }),
}));

// Each test's component unmounts after it, taking its subscriptions with it.
enableAutoUnmount(afterEach);

function mountUpdates() {
  return mount(defineComponent({ setup() { useSessionTreeUpdates(); return () => null; } }));
}

const send = (type: string, sessionId: string) => handlers[0]!({ type, payload: { sessionId } } as unknown as DomainEvent);

const root = (id: string) => ({
  session: { id, title: id, time: { created: 1, updated: 1 } },
  projectId: "p-skate",
  treeParentId: null,
  childCount: 0,
  descendantCount: 0,
  liveCount: 0,
  waitingCount: 0,
  treeActivityAt: "2026-12-10T00:00:00.000Z",
});

describe("useSessionTreeUpdates", () => {
  // The test setup gives each test a fresh Pinia, shared with what it mounts.
  beforeEach(() => {
    answers.clear();
    asked.length = 0;
    answers.set("/api/projects", []);
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it("fetches a created session and files it in its loaded project, with the projects' counts", async () => {
    answers.set("/api/sessions/tree?projectId=p-skate&limit=10", { items: [root("r1")], nextBefore: null });
    answers.set("/api/sessions/tree?ids=s-new", { items: [{ ...root("s-new"), treeActivityAt: "2026-12-11T00:00:00.000Z" }], nextBefore: null });
    const tree = useSessionTreeStore();
    await tree.loadRoots("p-skate");
    mountUpdates();

    send("session_created", "s-new");
    await vi.waitFor(() => expect(tree.roots.get("p-skate")?.ids).toEqual(["s-new", "r1"]));
    expect(asked).toContain("/api/projects");
  });

  it("takes an archived or deleted session out of the tree", async () => {
    answers.set("/api/sessions/tree?projectId=p-skate&limit=10", { items: [root("r1"), root("r2")], nextBefore: null });
    const tree = useSessionTreeStore();
    await tree.loadRoots("p-skate");
    mountUpdates();

    send("session_archived", "r1");
    send("session_deleted", "r2");
    expect(tree.roots.get("p-skate")?.ids).toEqual([]);
  });

  it("gathers activity and reads the counts once it settles", async () => {
    vi.useFakeTimers();
    mountUpdates();

    send("activity_status", "s-1");
    send("activity_status", "s-2");
    send("session_activity", "s-1");
    expect(asked).toEqual([]);
    vi.advanceTimersByTime(TREE_ACTIVITY_SETTLE_MS);
    vi.useRealTimers();
    // The first read of the projects also looks once for sessions without a project.
    await vi.waitFor(() => expect(asked).toEqual([
      "/api/projects",
      "/api/sessions/tree?projectId=__scratch__&limit=200",
    ]));
  });

  it("refreshes the counts when running work starts or ends, not only on turn changes", async () => {
    vi.useFakeTimers();
    mountUpdates();

    send("work.started", "s-1");
    send("work.ended", "s-1");
    expect(asked).toEqual([]);
    vi.advanceTimersByTime(TREE_ACTIVITY_SETTLE_MS);
    vi.useRealTimers();
    await vi.waitFor(() => expect(asked).toContain("/api/projects"));
  });

  it("reads everything on screen again after a reconnect", async () => {
    mountUpdates();
    reconnects[0]!();
    await vi.waitFor(() => expect(asked).toContain("/api/projects"));
  });
});
