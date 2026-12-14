import { mount } from "@vue/test-utils";
import { describe, expect, it, vi } from "vitest";
import { useArchiveQueueStore } from "@/stores/archive-queue";
import { useLineageMovesStore } from "@/stores/lineage-moves";
import { useSessionPinsStore } from "@/stores/session-pins";
import { useSessionsStore } from "@/stores/sessions";
import { useSessionUnreadStore } from "@/stores/session-unread";
import { useSessionSelectionStore } from "@/stores/session-selection";
import SessionItem from "@/components/sessions/SessionItem.vue";
import type { SessionListItem } from "@/api/client";

function createCapabilities(overrides: Partial<NonNullable<SessionListItem["capabilities"]>> = {}): NonNullable<SessionListItem["capabilities"]> {
  return {
    canPrompt: true,
    canRestart: false,
    canAbort: false,
    canArchive: true,
    canUnarchive: false,
    canFork: true,
    canDelete: true,
    promptDisabledReason: null,
    restartDisabledReason: null,
    abortDisabledReason: null,
    archiveDisabledReason: null,
    unarchiveDisabledReason: null,
    forkDisabledReason: null,
    deleteDisabledReason: null,
    ...overrides,
  };
}

function createSession(overrides: Partial<SessionListItem> = {}): SessionListItem {
  return {
    harnessType: "opencode",
    instanceId: "instance-1",
    workspaceId: "workspace-1",
    workspaceDirectory: "/tmp/api",
    workspaceDisplayName: "api",
    isolationStrategy: "existing",
    sessionStatus: "active",
    session: {
      id: "session-1",
      title: "Fix auth bug",
      time: {
        created: 1,
        updated: 2,
      },
      tags: [],
    },
    instanceStatus: "running",
    parentSessionId: null,
    sourceDirectory: "/tmp/api",
    branch: "main",
    activityStatus: "busy",
    lifecycleStatus: "running",
    retentionStatus: "active",
    archivedAt: null,
    typedInstanceStatus: "running",
    isHidden: false,
    projectId: "project-1",
    projectName: "Api",
    capabilities: createCapabilities(),
    tags: [],
    ...overrides,
  };
}

const contextMenuStubs = {
  ContextMenu: {
    props: ["open"],
    emits: ["update:open"],
    template: "<div><slot /></div>",
  },
  ContextMenuContent: {
    template: "<div data-testid=\"context-menu-content\"><slot /></div>",
  },
  ContextMenuItem: {
    props: ["disabled", "variant", "hint"],
    emits: ["select"],
    template: "<button type=\"button\" :disabled=\"disabled\" :data-variant=\"variant\" :data-hint=\"hint\" @click=\"$emit('select', $event)\"><slot /></button>",
  },
  ContextMenuSeparator: {
    template: "<hr>",
  },
  ContextMenuSub: {
    template: "<div><slot /></div>",
  },
  ContextMenuSubContent: {
    template: "<div><slot /></div>",
  },
  ContextMenuSubTrigger: {
    props: ["disabled", "hint"],
    template: "<button type=\"button\" :disabled=\"disabled\" :data-hint=\"hint\"><slot /></button>",
  },
  ContextMenuTrigger: {
    template: "<div><slot /></div>",
  },
  OpenToolContextSubmenu: {
    template: "<div data-testid=\"open-tool-submenu\" />",
  },
};

function mountSessionItem(session: SessionListItem, active = false) {
  return mount(SessionItem, {
    props: {
      active,
      session,
    },
    global: {
      stubs: contextMenuStubs,
    },
  });
}

describe("SessionItem", () => {
  describe("a session from a terminal", () => {
    it("says in the tooltip, not on the row, that a terminal has it open", () => {
      const wrapper = mountSessionItem(createSession({ harnessType: "claude-code", spawnKind: "terminal", inTerminal: true }));

      expect(wrapper.get("button.session-item").attributes("title")).toContain("A terminal has this session open");
      expect(wrapper.find("[data-testid='session-terminal-chip']").exists()).toBe(false);
    });

    it("says in the tooltip that it started in a terminal once the terminal has closed", () => {
      const wrapper = mountSessionItem(createSession({
        harnessType: "claude-code", spawnKind: "terminal", inTerminal: false, activityStatus: "idle", sessionStatus: "stopped",
      }));

      expect(wrapper.get("button.session-item").attributes("title")).toContain("Started in a terminal");
      expect(wrapper.find("[data-testid='session-from-terminal']").exists()).toBe(false);
    });

    it("shows neither on a session started in Fleet", () => {
      const wrapper = mountSessionItem(createSession({ harnessType: "claude-code" }));

      expect(wrapper.find("[data-testid='session-terminal-chip']").exists()).toBe(false);
      expect(wrapper.find("[data-testid='session-from-terminal']").exists()).toBe(false);
    });
  });

  it("shows a progress ring and count in the one slot while working", () => {
    const wrapper = mountSessionItem(createSession({
      progress: { sessionId: "session-1", kind: "todos", done: 3, total: 7, current: "Drop the indexes" },
    }));

    expect(wrapper.find(".progress-ring").exists()).toBe(true);
    expect(wrapper.get(".session-progress__count").text()).toBe("3/7");
    expect(wrapper.get(".session-progress").attributes("title")).toBe("3 of 7 done. Now: Drop the indexes");
  });

  it("shows no ring while the session waits on you: the question mark says it", () => {
    const wrapper = mountSessionItem(createSession({
      sessionStatus: "waiting_input",
      progress: { sessionId: "session-1", kind: "todos", done: 5, total: 8, current: null },
    }));

    expect(wrapper.find(".progress-ring").exists()).toBe(false);
    expect(wrapper.get(".session-mark").attributes("data-mark")).toBe("waiting");
    expect(wrapper.get("button.session-item").attributes("title")).toContain("Needs input");
  });

  it("shows no ring for a session without progress or with an empty list", () => {
    const withoutProgress = mountSessionItem(createSession());
    const emptyList = mountSessionItem(createSession({
      progress: { sessionId: "session-1", kind: "todos", done: 0, total: 0, current: null },
    }));

    // A working session without progress shows no word either: its glyph says it's working.
    for (const wrapper of [withoutProgress, emptyList]) {
      expect(wrapper.find(".progress-ring").exists()).toBe(false);
      expect(wrapper.find(".session-progress__count").exists()).toBe(false);
    }
  });

  it("shows no ring and no age on a quiet row: both are in the tooltip", () => {
    const wrapper = mountSessionItem(createSession({
      sessionStatus: "idle",
      activityStatus: "idle",
      progress: { sessionId: "session-1", kind: "plan", done: 11, total: 17, current: "Add migration" },
    }));

    expect(wrapper.find(".progress-ring").exists()).toBe(false);
    expect(wrapper.find(".session-slot").text()).toBe("");
    expect(wrapper.get("button.session-item").attributes("title")).toContain("11 of 17 done. Now: Add migration");
  });

  it("puts the idle age in the tooltip, never on the row", () => {
    const wrapper = mountSessionItem(createSession({ sessionStatus: "idle", activityStatus: null }));

    expect(wrapper.get(".session-slot").text()).toBe("");
    expect(wrapper.get("button.session-item").attributes("title")).toContain("Last active");
  });

  it("still shows the count while a session works through its last item", () => {
    const wrapper = mountSessionItem(createSession({
      progress: { sessionId: "session-1", kind: "todos", done: 2, total: 2, current: null },
    }));

    expect(wrapper.find(".progress-ring").exists()).toBe(true);
    expect(wrapper.get(".session-progress__count").text()).toBe("2/2");
  });

  it("renders the session title and current status", () => {
    const wrapper = mountSessionItem(createSession(), true);

    expect(wrapper.get(".session-title").text()).toBe("Fix auth bug");
    expect(wrapper.get("button").attributes("aria-current")).toBe("true");
    expect(wrapper.get("button").classes()).toContain("active");
    expect(wrapper.get(".status-glyph").attributes("aria-label")).toBe("Working");
  });

  it("names delegation and retries on the glyph, and shows the retry attempt", () => {
    const delegating = mountSessionItem(createSession({ activityStatus: "delegating" }));
    expect(delegating.get(".status-glyph").attributes("aria-label")).toBe("Delegating");

    const retrying = mountSessionItem(createSession({ activityStatus: "retry", retryAttempt: 2 }));
    expect(retrying.get(".status-glyph").classes()).toContain("status-glyph--retry");
    expect(retrying.get(".status-glyph").attributes("aria-label")).toBe("Retrying · attempt 2");
    expect(retrying.get("button.session-item").attributes("title")).toContain("Retry");
  });

  it("shows no mark on an idle row, and keeps its 16px slot so titles line up", () => {
    const wrapper = mountSessionItem(createSession({ sessionStatus: "idle", activityStatus: null }));

    expect(wrapper.find(".status-glyph").exists()).toBe(false);
    expect(wrapper.get(".session-mark").attributes("data-mark")).toBeUndefined();
  });

  it("marks sessions that are waiting (a question) or stopped by an error (the error glyph)", () => {
    const waiting = mountSessionItem(createSession({ sessionStatus: "waiting_input" }));
    expect(waiting.get(".session-mark").attributes("data-mark")).toBe("waiting");
    expect(waiting.find(".session-mark__ask").exists()).toBe(true);
    expect(mountSessionItem(createSession({ sessionStatus: "error" })).find(".status-glyph").exists()).toBe(true);
  });

  it("shows a blue dot on a session that finished while it wasn't open, until it is opened", async () => {
    const wrapper = mountSessionItem(createSession({ sessionStatus: "idle", activityStatus: null }));
    expect(wrapper.find("[data-testid='session-unread-dot']").exists()).toBe(false);

    useSessionUnreadStore().markUnread("session-1");
    await wrapper.vm.$nextTick();
    expect(wrapper.find("[data-testid='session-unread-dot']").exists()).toBe(true);

    await wrapper.setProps({ active: true });
    expect(wrapper.find("[data-testid='session-unread-dot']").exists()).toBe(false);
  });

  it("dims a quiet row by its last activity, but not a live or open one", () => {
    const DAY = 24 * 60 * 60_000;
    const quiet = (updated: number) => createSession({
      sessionStatus: "idle",
      activityStatus: null,
      session: { id: "session-1", title: "Fix auth bug", time: { created: updated, updated }, tags: [] },
    } as Partial<SessionListItem>);

    expect(mountSessionItem(quiet(Date.now() - 60_000)).get("button").classes()).not.toContain("session-item--dim-1");
    expect(mountSessionItem(quiet(Date.now() - 2 * DAY)).get("button").classes()).toContain("session-item--dim-1");
    expect(mountSessionItem(quiet(Date.now() - 4 * DAY)).get("button").classes()).toContain("session-item--dim-2");

    const open = mountSessionItem(quiet(Date.now() - 4 * DAY), true);
    expect(open.get("button").classes()).not.toContain("session-item--dim-2");

    // createSession's default is an active session with ancient timestamps.
    expect(mountSessionItem(createSession()).get("button").classes().some((c) => c.startsWith("session-item--dim"))).toBe(false);
  });

  it("emits the session when clicked", async () => {
    const session = createSession({
      sessionStatus: "completed",
      session: {
        id: "session-2",
        title: "Write tests",
        time: {
          created: 1,
          updated: 2,
        },
        tags: [],
      },
      projectName: null,
      lifecycleStatus: "completed",
      activityStatus: null,
    });
    const wrapper = mountSessionItem(session);

    await wrapper.get("button").trigger("click");

    expect(wrapper.emitted("select")).toEqual([[session]]);
  });

  it("sets draggable to true when not editing and no action is pending", () => {
    const wrapper = mountSessionItem(createSession());

    expect(wrapper.get(".session-item-shell").attributes("draggable")).toBe("true");
  });

  it("sets the correct dataTransfer values on dragstart", async () => {
    const session = createSession({ projectId: "project-1" });
    const wrapper = mountSessionItem(session);

    const dataMap = new Map<string, string>();
    const dataTransfer = {
      effectAllowed: "none",
      setData: (type: string, value: string) => {
        dataMap.set(type, value);
      },
      types: [],
    } as unknown as DataTransfer;

    await wrapper.get(".session-item-shell").trigger("dragstart", { dataTransfer });

    expect(dataMap.get("text/plain")).toBe("session-1");
    expect(dataMap.get("application/weave-session-id")).toBe("session-1");
    expect(dataMap.get("application/weave-source-project-id")).toBe("project-1");
  });

  it("adds the dragging class during drag and removes it on dragend", async () => {
    const wrapper = mountSessionItem(createSession());

    const shell = wrapper.get(".session-item-shell");
    const dataTransfer = {
      effectAllowed: "none",
      setData: () => {},
      types: [],
    } as unknown as DataTransfer;

    await shell.trigger("dragstart", { dataTransfer });
    expect(shell.classes()).toContain("session-item-shell--dragging");

    await shell.trigger("dragend");
    expect(shell.classes()).not.toContain("session-item-shell--dragging");
  });

  it("shows_context_actions_enabled_by_session_capabilities", () => {
    const wrapper = mountSessionItem(createSession({
      capabilities: createCapabilities({
        canArchive: true,
        canFork: true,
        canDelete: true,
      }),
    }));

    const text = wrapper.get("[data-testid='context-menu-content']").text();
    expect(text).toContain("Archive");
    expect(text).not.toContain("Restore");
    expect(text).toContain("Fork");
    expect(text).toContain("Delete permanently…");
  });

  it("hides_context_actions_disabled_by_session_capabilities", () => {
    const wrapper = mountSessionItem(createSession({
      capabilities: createCapabilities({
        canArchive: false,
        canFork: false,
        canDelete: false,
      }),
    }));

    const text = wrapper.get("[data-testid='context-menu-content']").text();
    expect(text).not.toContain("Archive");
    expect(text).not.toContain("Delete permanently");
  });

  it("says_what_fork_does", () => {
    const wrapper = mountSessionItem(createSession());

    const fork = wrapper.get("[data-testid='session-context-fork']");
    expect(fork.attributes("disabled")).toBeUndefined();
    expect(fork.attributes("data-hint")).toBe("A new session with a copy of this conversation.");
    // The footer says it while the row is highlighted; nothing extra on the row.
    expect(wrapper.find("[data-testid='session-context-fork-note']").exists()).toBe(false);
  });

  it("shows_fork_off_with_the_reason_on_a_harness_that_cant_fork", () => {
    const reason = "Claude Code can't copy a conversation, so its sessions can't be forked.";
    const wrapper = mountSessionItem(createSession({
      capabilities: createCapabilities({ canFork: false, forkDisabledReason: reason }),
    }));

    expect(wrapper.get("[data-testid='session-context-fork']").attributes("disabled")).toBeDefined();
    expect(wrapper.get("[data-testid='session-context-fork-note']").text()).toBe(reason);
  });

  it("offers_a_new_session_in_the_folder_even_where_fork_is_off", () => {
    const wrapper = mountSessionItem(createSession({
      capabilities: createCapabilities({ canFork: false, forkDisabledReason: "Claude Code can't copy a conversation, so its sessions can't be forked." }),
    }));

    const item = wrapper.get("[data-testid='session-context-new-in-folder']");
    expect(item.attributes("disabled")).toBeUndefined();
    expect(item.text()).toContain("New session in this folder");
  });

  it("has_no_fork_on_an_archived_session", () => {
    const wrapper = mountSessionItem(createSession({
      retentionStatus: "archived",
      capabilities: createCapabilities({ canFork: false, forkDisabledReason: "Archived sessions are read-only." }),
    }));

    expect(wrapper.find("[data-testid='session-context-fork']").exists()).toBe(false);
    expect(wrapper.find("[data-testid='session-context-new-in-folder']").exists()).toBe(false);
  });

  it.each(["running", "stopped"] as const)("never_offers_pause_or_resume_for_a_%s_session", (lifecycleStatus) => {
    const wrapper = mountSessionItem(createSession({
      sessionStatus: lifecycleStatus === "running" ? "active" : "stopped",
      lifecycleStatus,
    }));

    const text = wrapper.get("[data-testid='context-menu-content']").text();
    expect(text).not.toContain("Pause");
    expect(text).not.toContain("Resume");
  });

  it("archives_from_the_menu_through_the_undo_queue", async () => {
    const wrapper = mountSessionItem(createSession());
    const queue = useArchiveQueueStore();

    await wrapper.get("[data-testid='session-context-archive']").trigger("click");

    expect(queue.pending?.ids).toEqual(["session-1"]);
    expect(wrapper.emitted("select")).toBeUndefined();
    queue.undo();
  });

  // The quick action on a hovered row, as a project heading has its +: one click archives, through the undo queue.
  it("archives_from_the_row_button_without_opening_the_session", async () => {
    const wrapper = mountSessionItem(createSession());
    const queue = useArchiveQueueStore();

    const button = wrapper.get("[data-testid='session-row-archive']");
    expect(button.attributes("aria-label")).toBe("Archive Fix auth bug");
    await button.trigger("click");

    expect(queue.pending?.ids).toEqual(["session-1"]);
    expect(wrapper.emitted("select")).toBeUndefined();
    queue.undo();
  });

  it("has_no_archive_button_on_a_row_that_cant_be_archived", () => {
    const wrapper = mountSessionItem(createSession({
      retentionStatus: "archived",
      capabilities: createCapabilities({ canArchive: false, canUnarchive: true }),
    }));

    expect(wrapper.find("[data-testid='session-row-archive']").exists()).toBe(false);
  });

  it("offers_restore_instead_of_archive_for_an_archived_session", () => {
    const wrapper = mountSessionItem(createSession({
      retentionStatus: "archived",
      capabilities: createCapabilities({ canArchive: false, canUnarchive: true }),
    }));

    expect(wrapper.find("[data-testid='session-context-archive']").exists()).toBe(false);
    expect(wrapper.find("[data-testid='session-context-restore']").exists()).toBe(true);
    expect(wrapper.get("[data-testid='context-menu-content']").text()).toContain("Restore");
  });

  it("picks_the_row_on_ctrl_click_instead_of_opening_it", async () => {
    const wrapper = mountSessionItem(createSession());
    const selection = useSessionSelectionStore();

    await wrapper.get("[data-testid='session-row']").trigger("click", { ctrlKey: true });

    expect(selection.isSelected("session-1")).toBe(true);
    expect(wrapper.emitted("select")).toBeUndefined();
  });

  it("opens_the_session_on_a_plain_click", async () => {
    const wrapper = mountSessionItem(createSession());

    await wrapper.get("[data-testid='session-row']").trigger("click");

    expect(wrapper.emitted("select")).toHaveLength(1);
  });

  it("renames_in_place_on_double_click", async () => {
    const wrapper = mountSessionItem(createSession());

    await wrapper.get("[data-testid='session-row']").trigger("dblclick");

    expect(wrapper.find("input[aria-label='Session name']").exists()).toBe(true);
  });

  describe("lineage", () => {
    function mountWith(props: Record<string, unknown>) {
      return mount(SessionItem, {
        props: { active: false, session: createSession({ sessionStatus: "idle", activityStatus: "idle" }), ...props },
        global: { stubs: contextMenuStubs },
      });
    }

    it("shows in the slot, and the tooltip, how much work its agent has running", () => {
      const wrapper = mountWith({ runningCount: 3 });
      const chip = wrapper.get("[data-testid='session-running']");
      expect(chip.text()).toContain("3");
      expect(chip.text()).toContain("3 things running in the background");
      expect(wrapper.get(".session-slot").attributes("data-slot")).toBe("running");
      expect(mountWith({ runningCount: 1 }).get("[data-testid='session-running']").text()).toContain("1 thing running in the background");
      expect(mountWith({ runningCount: 0 }).find("[data-testid='session-running']").exists()).toBe(false);
    });

    it("keeps a row with running work at full contrast", () => {
      const old = createSession({ sessionStatus: "idle", activityStatus: "idle" });
      old.session.time = { created: "2020-01-01T00:00:00Z", updated: "2020-01-01T00:00:00Z" } as never;
      const dim = (n: number) => mountWith({ session: old, runningCount: n }).get("button.session-item").classes().join(" ");
      expect(dim(2)).not.toBe(dim(0));
    });

    it("also says in the tooltip how much work its agent has running", () => {
      const wrapper = mountWith({ runningCount: 3 });

      expect(wrapper.get("button.session-item").attributes("title")).toContain("3 things running in the background");
      expect(mountWith({ runningCount: 0 }).get("button.session-item").attributes("title")).not.toContain("running in the background");
    });

    it("under its parent, says how it came from it instead of its status", () => {
      const wrapper = mountWith({ kindLabel: "fork" });

      expect(wrapper.get("[data-testid='session-kind']").text()).toBe("fork");
    });

    describe("moving it out of its parent", () => {
      function menuText(session: SessionListItem): string {
        return mountWith({ session }).get("[data-testid='context-menu-content']").text();
      }

      it("names the session it really came from, which may not be the row it sits under", async () => {
        useSessionsStore().setSessions([createSession({ session: { id: "capture", title: "Capture subagents", time: { created: 1, updated: 1 }, tags: [] } })]);
        const fork = createSession({ forkedFromSessionId: "capture", spawnKind: "fork" });
        const wrapper = mountWith({ session: fork, kindLabel: "fork" });
        const moveOut = vi.spyOn(useLineageMovesStore(), "moveOut").mockResolvedValue();

        const item = wrapper.get("[data-testid='session-context-move-out']");
        expect(item.text()).toBe('Move out of "Capture subagents"');
        await item.trigger("click");

        expect(moveOut).toHaveBeenCalledWith("session-1", expect.objectContaining({ isLive: true }));
        expect(wrapper.find("[data-testid='session-context-move-back']").exists()).toBe(false);
      });

      it("is there for a session an agent started, not for a subagent's session or one the user started", () => {
        expect(menuText(createSession({ spawnedBySessionId: "elsewhere", spawnKind: "api" }))).toContain("Move out of its parent");
        expect(menuText(createSession({ parentSessionId: "parent" }))).not.toContain("Move out");
        expect(menuText(createSession())).not.toContain("Move out");
        expect(menuText(createSession({ retentionStatus: "archived", forkedFromSessionId: "a", spawnKind: "fork" }))).not.toContain("Move out");
      });

      it("offers to move a session that's out back under its parent", async () => {
        const out = createSession({ forkedFromSessionId: "elsewhere", spawnKind: "fork", lineageDetachedAt: "2026-10-04T12:00:00Z" });
        const wrapper = mountWith({ session: out });
        const moveBack = vi.spyOn(useLineageMovesStore(), "moveBack").mockResolvedValue();

        expect(wrapper.find("[data-testid='session-context-move-out']").exists()).toBe(false);
        await wrapper.get("[data-testid='session-context-move-back']").trigger("click");

        expect(moveBack).toHaveBeenCalledWith("session-1", expect.objectContaining({ isLive: true }));
      });
    });

    it("a parent opens and closes its children with the caret or the arrow keys, without opening the session", async () => {
      const wrapper = mountWith({ hasChildren: true, childrenExpanded: false });
      const row = wrapper.get("[data-testid='session-row']");

      expect(row.attributes("aria-expanded")).toBe("false");
      await wrapper.get("[data-testid='session-children-toggle']").trigger("click");
      expect(wrapper.emitted("toggleChildren")).toHaveLength(1);
      expect(wrapper.emitted("select")).toBeUndefined();

      await row.trigger("keydown", { key: "ArrowLeft" });
      expect(wrapper.emitted("toggleChildren")).toHaveLength(1);
      await row.trigger("keydown", { key: "ArrowRight" });
      expect(wrapper.emitted("toggleChildren")).toHaveLength(2);

      expect(mountWith({}).get("[data-testid='session-row']").attributes("aria-expanded")).toBeUndefined();
    });

    it("keeps the caret's place on a top-level row with nothing under it, so its title lines up with a parent's", () => {
      const lone = mountWith({ topLevel: true, hasChildren: false });
      expect(lone.find("[data-testid='session-children-toggle']").exists()).toBe(false);
      expect(lone.find(".session-caret-slot").exists()).toBe(true);

      expect(mountWith({ topLevel: true, hasChildren: true }).find(".session-caret-slot").exists()).toBe(false);
      expect(mountWith({ kindLabel: "fork" }).find(".session-caret-slot").exists()).toBe(false);
    });

    it("leads a top-level row with the caret, so the status dot sits beside the title", () => {
      const leading = (props: Record<string, unknown>) => [...mountWith(props).get("[data-testid='session-row']").element.children]
        .slice(0, 3).map((el) => el.className.split(" ")[0].replace(/^session-mark$/, "dot"));

      expect(leading({ topLevel: true, hasChildren: true })).toEqual(["session-caret", "dot", "session-copy"]);
      expect(leading({ topLevel: true })).toEqual(["session-caret-slot", "dot", "session-copy"]);
      expect(mountWith({ topLevel: true }).get("[data-testid='session-row']").classes()).toContain("session-item--top");
      expect(mountWith({ kindLabel: "fork" }).get("[data-testid='session-row']").classes()).not.toContain("session-item--top");
    });
  });

  describe("pinning", () => {
    function pinnedSession(id: string, pinOrder: number | null): SessionListItem {
      return createSession({ session: { id, title: id, time: { created: 1, updated: 2 }, tags: [] }, pinOrder });
    }

    it("pins from the menu", async () => {
      const wrapper = mountSessionItem(createSession());
      const pin = vi.spyOn(useSessionPinsStore(), "pin").mockResolvedValue();

      expect(wrapper.find("[data-testid='session-row-pin']").exists()).toBe(false);
      const item = wrapper.get("[data-testid='session-context-pin']");
      expect(item.text()).toBe("Pin to top");
      await item.trigger("click");
      expect(pin).toHaveBeenCalledWith("session-1", null, expect.objectContaining({ isLive: true }));
      expect(wrapper.emitted("select")).toBeUndefined();
    });

    it("opens the row's menu from the ⋯ button, under the button", async () => {
      const wrapper = mount(SessionItem, {
        props: { active: false, session: createSession() },
        global: { stubs: contextMenuStubs },
        attachTo: document.body,
      });
      const seen: MouseEvent[] = [];
      wrapper.get(".session-item-shell").element.addEventListener("contextmenu", (event) => seen.push(event as MouseEvent));

      await wrapper.get("[data-testid='session-row-more']").trigger("click");

      expect(seen).toHaveLength(1);
      expect(wrapper.emitted("select")).toBeUndefined();
      wrapper.unmount();
    });

    it("unpins a pinned session, and offers to move it up or down", async () => {
      useSessionsStore().setSessions([pinnedSession("a", 1), pinnedSession("b", 2)]);
      const wrapper = mountSessionItem(pinnedSession("a", 1));
      const pins = useSessionPinsStore();
      const unpin = vi.spyOn(pins, "unpin").mockResolvedValue();
      const move = vi.spyOn(pins, "move").mockResolvedValue();

      expect(wrapper.get("[data-testid='session-context-pin']").text()).toBe("Unpin");
      expect(wrapper.get("[data-testid='session-context-pin-up']").attributes("disabled")).toBeDefined();
      await wrapper.get("[data-testid='session-context-pin-down']").trigger("click");
      expect(move).toHaveBeenCalledWith("a", 1, expect.objectContaining({ isLive: true }));

      await wrapper.get("[data-testid='session-context-pin']").trigger("click");
      expect(unpin).toHaveBeenCalledWith("a", expect.objectContaining({ isLive: true }));
    });

    it("moves a pinned row with Alt+Up and Alt+Down, and leaves the arrows alone on other rows", async () => {
      const move = vi.spyOn(useSessionPinsStore(), "move").mockResolvedValue();

      const pinnedRow = mountSessionItem(pinnedSession("b", 2)).get("[data-testid='session-row']");
      await pinnedRow.trigger("keydown", { key: "ArrowUp", altKey: true });
      await pinnedRow.trigger("keydown", { key: "ArrowDown", altKey: true });
      expect(move.mock.calls.map(([id, delta]) => [id, delta])).toEqual([["b", -1], ["b", 1]]);

      await mountSessionItem(createSession()).get("[data-testid='session-row']").trigger("keydown", { key: "ArrowUp", altKey: true });
      expect(move).toHaveBeenCalledTimes(2);
    });

    it("can't pin an archived session", () => {
      const wrapper = mountSessionItem(createSession({
        retentionStatus: "archived",
        capabilities: createCapabilities({ canArchive: false, canUnarchive: true }),
      }));

      expect(wrapper.find("[data-testid='session-context-pin']").exists()).toBe(false);
    });
  });
});

describe("SessionItem, a parent folded away", () => {
  const idle = () => createSession({ sessionStatus: "idle", activityStatus: "idle" });
  const mountParent = (rollup: { childCount: number; liveCount: number; waitingCount: number }, childrenExpanded = false) => mount(SessionItem, {
    props: { active: false, session: idle(), hasChildren: true, childrenExpanded, rollup },
    global: { stubs: contextMenuStubs },
  });

  it("puts what waits on you in its slot first, with a spoken count", () => {
    const wrapper = mountParent({ childCount: 4, liveCount: 1, waitingCount: 2 });

    const slot = wrapper.get("[data-testid='session-rollup']");
    expect(slot.classes()).toContain("session-rollup--waiting");
    expect(slot.text()).toContain("2 waiting on you");
  });

  it("puts what runs there when nothing waits", () => {
    const wrapper = mountParent({ childCount: 4, liveCount: 3, waitingCount: 0 });

    expect(wrapper.get("[data-testid='session-rollup']").classes()).toContain("session-rollup--running");
    expect(wrapper.get("[data-testid='session-rollup']").text()).toContain("3 running");
  });

  it("shows only how many it started when everything below is quiet", () => {
    const wrapper = mountParent({ childCount: 2, liveCount: 0, waitingCount: 0 });

    expect(wrapper.get("[data-testid='session-rollup']").classes()).toContain("session-rollup--count");
  });

  it("says nothing while its children show", () => {
    const wrapper = mountParent({ childCount: 4, liveCount: 1, waitingCount: 2 }, true);

    expect(wrapper.find("[data-testid='session-rollup']").exists()).toBe(false);
  });
});
