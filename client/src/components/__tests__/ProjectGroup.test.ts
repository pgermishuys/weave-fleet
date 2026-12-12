import { flushPromises, mount } from "@vue/test-utils";
import { describe, expect, it, vi } from "vitest";
import ProjectGroup from "@/components/sessions/ProjectGroup.vue";
import { toRunningWorkItem, type RunningWorkItem } from "@/lib/running-work";

const { navigate } = vi.hoisted(() => ({ navigate: vi.fn() }));
vi.mock("@tanstack/vue-router", () => ({ useRouter: () => ({ navigate }) }));

function createProjectGroup() {
  return {
    id: "project-2",
    projectId: "project-2",
    name: "Project B",
    color: "#22c55e",
    isUngrouped: false,
    canMoveUp: false,
    canMoveDown: false,
    moveUpTargets: [],
    moveDownTargets: [],
    sessionCount: 0,
    sessions: [],
  };
}

describe("ProjectGroup", () => {
  function mountProjectGroup(props: Record<string, unknown> = {}) {
    return mount(ProjectGroup, {
      props: {
        project: createProjectGroup(),
        expanded: true,
        activeSessionId: null,
        activeDragSessionId: null,
        activeDragProjectId: null,
        ...props,
      },
      global: {
        stubs: {
          ContextMenu: { template: "<div><slot /></div>" },
          ContextMenuContent: { template: "<div><slot /></div>" },
          ContextMenuItem: { template: "<button><slot /></button>" },
          ContextMenuSeparator: { template: "<div />" },
          ContextMenuShortcut: { template: "<span><slot /></span>" },
          ContextMenuTrigger: { template: "<div><slot /></div>" },
          ConfirmDeleteProjectDialog: { template: "<div />" },
          InlineEdit: { template: "<div />" },
          SessionItem: {
            props: {
              session: Object, kindLabel: String, runningCount: Number, topLevel: Boolean, hasChildren: Boolean,
              childrenExpanded: Boolean, active: Boolean,
            },
            emits: ["toggleChildren"],
            template: `<div class='session-stub' :data-id='session.session.id' :data-kind='kindLabel' :data-running='runningCount'
              :data-top-level='topLevel ? "true" : undefined'
              :data-expanded='hasChildren ? String(childrenExpanded) : undefined' @click="$emit('toggleChildren')">{{ session.session.title }}</div>`,
          },
        },
      },
    });
  }

  it("shows a New session + button that emits newSession without toggling", async () => {
    const wrapper = mountProjectGroup();
    const button = wrapper.get('[data-testid="project-new-session"]');
    expect(button.attributes("aria-label")).toBe("New session in Project B");
    expect(button.attributes("title")).toBe("New session in Project B");
    expect(button.element.tagName).toBe("BUTTON");
    await button.trigger("click");
    expect(wrapper.emitted("newSession")).toEqual([["project-2"]]);
    expect(wrapper.emitted("toggle")).toBeUndefined();
  });

  it("shows no rename input for the ungrouped group", () => {
    const wrapper = mountProjectGroup({ project: { ...createProjectGroup(), projectId: null, isUngrouped: true } });
    expect(wrapper.find(".project-header--editing").exists()).toBe(false);
    expect(wrapper.find("button.project-header").exists()).toBe(true);
  });

  it("has no + button for the ungrouped group", () => {
    const wrapper = mountProjectGroup({ project: { ...createProjectGroup(), projectId: null, isUngrouped: true } });
    expect(wrapper.find('[data-testid="project-new-session"]').exists()).toBe(false);
  });

  it("ignores drops without app-local active drag state", async () => {
    const wrapper = mountProjectGroup();

    await wrapper.get("section").trigger("drop", {
      preventDefault: () => {},
      dataTransfer: {
        getData: (type: string) => type === "application/weave-session-id" ? "session-1" : "project-1",
      },
    });

    expect(wrapper.emitted("moveSession")).toBeUndefined();
  });

  it("emits moveSession for trusted active drag state", async () => {
    const wrapper = mountProjectGroup({
      activeDragSessionId: "session-1",
      activeDragProjectId: "project-1",
    });

    await wrapper.get("section").trigger("drop", {
      preventDefault: () => {},
    });

    expect(wrapper.emitted("moveSession")).toEqual([["session-1", "project-2"]]);
  });

  it("treats same-project drop as a no-op", async () => {
    const wrapper = mountProjectGroup({
      project: {
        ...createProjectGroup(),
        projectId: "project-1",
      },
      activeDragSessionId: "session-1",
      activeDragProjectId: "project-1",
    });

    await wrapper.get("section").trigger("drop", {
      preventDefault: () => {},
    });

    expect(wrapper.emitted("moveSession")).toBeUndefined();
  });

  describe("draft row", () => {
    const draft = { key: "new-session-draft-1", title: "Fix the login redirect", projectId: "project-2", isStarting: false };
    const session = {
      instanceId: "instance-1",
      workspaceId: "workspace-1",
      harnessType: "opencode",
      workspaceDirectory: "/repo",
      workspaceDisplayName: null,
      isolationStrategy: "worktree",
      sessionStatus: "active",
      session: { id: "session-1", title: "Fix the login redirect", time: { created: 1, updated: 1 }, tags: [] },
      instanceStatus: "running",
      lifecycleStatus: "running",
      retentionStatus: "active",
      typedInstanceStatus: "running",
      isHidden: false,
      tags: [],
    };

    it("sits above the group's sessions and opens the draft", async () => {
      const wrapper = mountProjectGroup({
        draft,
        draftActive: true,
        project: { ...createProjectGroup(), sessions: [{ ...session, session: { ...session.session, id: "older", title: "Older" } }] },
      });

      const rows = wrapper.findAll(".project-row");
      expect(rows[0].get("[data-testid='new-session-draft-row']").text()).toContain("Fix the login redirect");
      expect(rows[0].text()).toContain("Draft");
      expect(rows[0].get("button").attributes("aria-current")).toBe("true");
      expect(rows[1].text()).toContain("Older");

      await rows[0].get("button").trigger("click");
      expect(wrapper.emitted("openDraft")).toHaveLength(1);
    });

    it("says New session until something is typed, and Starting… once sent", () => {
      expect(mountProjectGroup({ draft: { ...draft, title: "" } }).text()).toContain("New session");
      expect(mountProjectGroup({ draft: { ...draft, isStarting: true } }).text()).toContain("Starting…");
    });

    it("becomes the session's row in place: the same row, not one leaving and one arriving", async () => {
      const wrapper = mountProjectGroup({ draft });
      const draftRow = wrapper.get(".project-row").element;

      await wrapper.setProps({
        draft: null,
        project: { ...createProjectGroup(), sessionCount: 1, sessions: [session] },
        rowKeys: { "session-1": draft.key },
      });
      await flushPromises();

      const rows = wrapper.findAll(".project-row");
      expect(rows).toHaveLength(1);
      expect(rows[0].element).toBe(draftRow);
      expect(rows[0].text()).toContain("Fix the login redirect");
      expect(rows[0].find("[data-testid='new-session-draft-row']").exists()).toBe(false);
    });
  });

  describe("lineage", () => {
    function listItem(id: string, title: string, extra: Record<string, unknown> = {}) {
      return {
        instanceId: `i-${id}`, workspaceId: "w", workspaceDirectory: "/repo", workspaceDisplayName: null, isolationStrategy: "existing",
        sessionStatus: "idle", session: { id, title, time: { created: 1, updated: 1 }, tags: [] }, instanceStatus: "running",
        lifecycleStatus: "running", retentionStatus: "active", typedInstanceStatus: "running", isHidden: false, tags: [], ...extra,
      };
    }

    const subagent = toRunningWorkItem({
      id: "w-1", sessionId: "parent", workId: "call_1", kind: "subagent", title: "code-reviewer", label: "Review the diff",
      status: "running", childSessionId: "child-1", canStop: true, startedAt: "2026-10-04T10:00:00Z",
    }) as RunningWorkItem;

    function mountWithLineage(props: Record<string, unknown> = {}) {
      const sessions = [
        listItem("parent", "Capture Claude Code subagents"),
        listItem("fork", "Fork: emit jobs over SignalR", { forkedFromSessionId: "parent", spawnKind: "fork", sessionStatus: "waiting_input" }),
        listItem("started", "Fix Pi model switch", { spawnedBySessionId: "parent", spawnKind: "api" }),
        listItem("quiet", "Fleet MCP server spike"),
        listItem("quiet-fork", "Try the other approach", { forkedFromSessionId: "quiet", spawnKind: "fork" }),
      ];
      return mountProjectGroup({
        project: { ...createProjectGroup(), sessions, sessionCount: sessions.length },
        runningCounts: new Map([["parent", 3]]),
        runningSubagents: new Map([["parent", [subagent]]]),
        ...props,
      });
    }

    it("nests running subagents, forks and started sessions under their parent with a kind label and a running chip", () => {
      const wrapper = mountWithLineage();

      const topLevel = wrapper.findAll(".project-row > .session-stub").map((row) => row.attributes("data-id"));
      expect(topLevel).toEqual(["parent", "quiet"]);

      const parent = wrapper.get(".session-stub[data-id='parent']");
      expect(parent.attributes("data-running")).toBe("3");
      // Something under it works or waits on you, so its children show.
      expect(parent.attributes("data-expanded")).toBe("true");

      const children = wrapper.findAll("[data-testid='session-children']")[0]!;
      const subagentRow = children.get("[data-testid='subagent-session-row']");
      expect(subagentRow.text()).toContain("Review the diff");
      expect(subagentRow.text()).toContain("subagent");
      expect(children.findAll(".session-stub").map((row) => [row.attributes("data-id"), row.attributes("data-kind")])).toEqual([
        ["fork", "fork"],
        ["started", "started"],
      ]);
    });

    it("marks the rows at the top of the project, with or without children, so their titles line up", () => {
      const sessions = [
        listItem("parent", "Capture Claude Code subagents"),
        listItem("fork", "Fork: emit jobs over SignalR", { forkedFromSessionId: "parent", spawnKind: "fork", sessionStatus: "waiting_input" }),
        listItem("lone", "Fix Pi model switch"),
      ];
      const wrapper = mountWithLineage({ project: { ...createProjectGroup(), sessions, sessionCount: sessions.length } });

      const topLevel = wrapper.findAll(".session-stub[data-top-level='true']").map((row) => row.attributes("data-id"));
      expect(topLevel).toEqual(["parent", "lone"]);
      expect(wrapper.get("[data-testid='session-children'] .session-stub").attributes("data-top-level")).toBeUndefined();
    });

    it("folds the children of a quiet parent until it's opened", async () => {
      const wrapper = mountWithLineage();
      const quiet = wrapper.get(".session-stub[data-id='quiet']");

      expect(quiet.attributes("data-expanded")).toBe("false");
      expect(wrapper.find(".session-stub[data-id='quiet-fork']").exists()).toBe(false);

      await quiet.trigger("click");
      expect(wrapper.get(".session-stub[data-id='quiet']").attributes("data-expanded")).toBe("true");
      expect(wrapper.get(".session-stub[data-id='quiet-fork']").attributes("data-kind")).toBe("fork");
    });

    it("opens a quiet parent's children while one of them is the open session", () => {
      const wrapper = mountWithLineage({ activeSessionId: "quiet-fork" });

      expect(wrapper.get(".session-stub[data-id='quiet']").attributes("data-expanded")).toBe("true");
    });

    it("shows a nested session's own running subagents right after it", () => {
      const forkSubagent = { ...subagent, id: "w-2", sessionId: "quiet-fork", childSessionId: "child-2", label: "Check the fork" };
      const wrapper = mountWithLineage({ runningSubagents: new Map([["quiet-fork", [forkSubagent]]]) });

      // A subagent under it works, so the quiet parent opens by itself.
      expect(wrapper.get(".session-stub[data-id='quiet']").attributes("data-expanded")).toBe("true");
      const children = wrapper.findAll("[data-testid='session-children']").at(-1)!;
      const order = children.findAll(".session-stub, [data-testid='subagent-session-row']")
        .map((row) => row.attributes("data-id") ?? row.attributes("data-child-session-id"));
      expect(order).toEqual(["quiet-fork", "child-2"]);
    });

    it("draws everything under the top-level session on one tree, in tree order, each level indented", () => {
      const wrapper = mountWithLineage({
        project: {
          ...createProjectGroup(),
          sessions: [
            listItem("parent", "What can we learn from t3code?"),
            listItem("capture", "Capture Claude Code subagents", { spawnedBySessionId: "parent", spawnKind: "api", sessionStatus: "active" }),
            listItem("fork", "Fork: emit jobs over SignalR", { forkedFromSessionId: "capture", spawnKind: "fork" }),
          ],
        },
        runningSubagents: new Map([["capture", [{ ...subagent, sessionId: "capture" }]]]),
      });

      const children = wrapper.get("[data-testid='session-children']");
      const rows = children.findAll(".session-child").map((row) => {
        const stub = row.find(".session-stub");
        return [stub.exists() ? stub.attributes("data-id") : "subagent", stub.exists() ? stub.attributes("data-kind") : null];
      });
      expect(rows).toEqual([["capture", "started"], ["subagent", null], ["fork", "fork"]]);
      // The subagent and the fork hang off `capture`, one level in; the fork is the last, with no line left running.
      const indents = children.findAll(".session-child").map((row) => row.attributes("style"));
      expect(indents).toEqual(["--lineage-indent: 25px;", "--lineage-indent: 41px;", "--lineage-indent: 41px;"]);
      expect(children.findAll(".session-child")[2]!.findAll(".lineage-line").map((line) => line.classes("lineage-line--last")))
        .toEqual([true]);
      expect(wrapper.findAll("[data-testid='session-children']")).toHaveLength(1);
    });

    it("nests a subagent's own running subagents (Claude Code nesting) under the same top-level session", () => {
      const nested = { ...subagent, id: "w-3", sessionId: "child-1", childSessionId: "child-3", label: "Read the mapper" };
      const wrapper = mountWithLineage({ runningSubagents: new Map([["parent", [subagent]], ["child-1", [nested]]]) });

      const children = wrapper.findAll("[data-testid='session-children']")[0]!;
      expect(children.findAll("[data-testid='subagent-session-row']").map((row) => row.attributes("data-child-session-id")))
        .toEqual(["child-1", "child-3"]);
    });

    it("never lights a family: not the open session's, not the one under the pointer", async () => {
      const wrapper = mountWithLineage({ activeSessionId: "quiet-fork" });
      const lit = () => wrapper.findAll(".project-row--lit");

      expect(lit()).toHaveLength(0);
      await wrapper.get(".project-row[data-family='parent']").trigger("mouseenter");
      await wrapper.get(".project-row[data-family='parent']").trigger("focusin");
      expect(lit()).toHaveLength(0);
    });

    describe("dragging a session out of its parent", () => {
      function mountDragging(sessionId: string, projectId = "project-2") {
        return mountWithLineage({ activeDragSessionId: sessionId, activeDragProjectId: projectId });
      }

      /** Whether the browser would let the session drop here: the handler cancels dragover. */
      async function dragOver(target: { element: Element }): Promise<boolean> {
        const event = new Event("dragover", { bubbles: true, cancelable: true });
        target.element.dispatchEvent(event);
        await flushPromises();
        return event.defaultPrevented;
      }

      it("moves a nested fork out when it's dropped on its project, and shows the project as the place to drop", async () => {
        const wrapper = mountDragging("fork");

        await wrapper.get("section").trigger("dragenter");
        expect(await dragOver(wrapper.get("section"))).toBe(true);
        expect(wrapper.get(".project-header").classes()).toContain("project-header--drop-target");

        await wrapper.get("section").trigger("drop", { preventDefault: () => {} });
        expect(wrapper.emitted("moveOutOfParent")).toEqual([["fork"]]);
        expect(wrapper.emitted("moveSession")).toBeUndefined();
      });

      it("does nothing over its own family", async () => {
        const wrapper = mountDragging("fork");

        await wrapper.get("section").trigger("dragenter");

        expect(await dragOver(wrapper.get(".session-stub[data-id='parent']"))).toBe(false);
        expect(wrapper.get(".project-header").classes()).not.toContain("project-header--drop-target");
      });

      it("doesn't offer a drop for a top-level session in its own project", async () => {
        const wrapper = mountDragging("quiet");

        await wrapper.get("section").trigger("dragenter");
        expect(await dragOver(wrapper.get("section"))).toBe(false);
        await wrapper.get("section").trigger("drop", { preventDefault: () => {} });

        expect(wrapper.get(".project-header").classes()).not.toContain("project-header--drop-target");
        expect(wrapper.emitted("moveOutOfParent")).toBeUndefined();
      });

      it("moves a nested session to another project as before, without moving it out", async () => {
        const wrapper = mountDragging("fork", "project-1");

        await wrapper.get("section").trigger("drop", { preventDefault: () => {} });

        expect(wrapper.emitted("moveSession")).toEqual([["fork", "project-2"]]);
        expect(wrapper.emitted("moveOutOfParent")).toBeUndefined();
      });
    });

    it("a running subagent's row opens its session under its parent", async () => {
      const wrapper = mountWithLineage();
      await wrapper.get("[data-testid='subagent-session-row']").trigger("click");

      expect(navigate).toHaveBeenCalledWith({
        to: "/sessions/$id", params: { id: "child-1" }, search: { instanceId: "child-1", parentSessionId: "parent" },
      });
    });
  });

  describe("the Pinned group", () => {
    function pinnedItem(id: string, pinOrder: number | null) {
      return {
        instanceId: `i-${id}`, workspaceId: "w", workspaceDirectory: "/repo", workspaceDisplayName: null, isolationStrategy: "existing",
        sessionStatus: "idle", session: { id, title: id, time: { created: 1, updated: 1 }, tags: [] }, instanceStatus: "running",
        lifecycleStatus: "running", retentionStatus: "active", typedInstanceStatus: "running", isHidden: false, tags: [], pinOrder,
      };
    }

    function mountPinned(sessions: unknown[], dragging: string) {
      const wrapper = mountProjectGroup({
        pinned: true,
        project: { ...createProjectGroup(), id: "pinned", projectId: null, name: "Pinned", sessions, sessionCount: sessions.length },
        activeDragSessionId: dragging,
        activeDragProjectId: "project-1",
      });
      // Each pinned row is 32px tall, one under the other.
      wrapper.findAll(".project-row[data-family]").forEach((row, index) => {
        row.element.getBoundingClientRect = () => ({ top: index * 32, height: 32, bottom: index * 32 + 32 }) as DOMRect;
      });
      return wrapper;
    }

    async function dragOverAt(target: { element: Element }, clientY: number): Promise<boolean> {
      const event = new MouseEvent("dragover", { bubbles: true, cancelable: true, clientY });
      target.element.dispatchEvent(event);
      await flushPromises();
      return event.defaultPrevented;
    }

    it("has a pin in its header", () => {
      const wrapper = mountPinned([pinnedItem("a", 1)], "");

      expect(wrapper.get("[data-testid='pinned-header']").text()).toContain("Pinned");
      expect(wrapper.find(".project-lead__icon").exists()).toBe(true);
    });

    it("shows a line where a dragged session will go, and pins it there", async () => {
      const wrapper = mountPinned([pinnedItem("a", 1), pinnedItem("b", 2)], "c");

      await wrapper.get("section").trigger("dragenter");
      expect(await dragOverAt(wrapper.get("section"), 40)).toBe(true);
      expect(wrapper.get(".project-row[data-family='b']").classes()).toContain("project-row--drop-before");

      await wrapper.get("section").trigger("drop", { clientY: 40 });
      expect(wrapper.emitted("pinSession")).toEqual([["c", "b"]]);
    });

    it("pins at the end when it's dropped below the last pinned session", async () => {
      const wrapper = mountPinned([pinnedItem("a", 1), pinnedItem("b", 2)], "c");

      await wrapper.get("section").trigger("dragenter");
      await dragOverAt(wrapper.get("section"), 100);
      expect(wrapper.get(".project-content").classes()).toContain("project-content--drop-end");

      await wrapper.get("section").trigger("drop", { clientY: 100 });
      expect(wrapper.emitted("pinSession")).toEqual([["c", null]]);
    });

    it("does nothing when a pinned session is dropped where it already is", async () => {
      const wrapper = mountPinned([pinnedItem("a", 1), pinnedItem("b", 2)], "a");

      await wrapper.get("section").trigger("dragenter");
      expect(await dragOverAt(wrapper.get("section"), 40)).toBe(false);

      await wrapper.get("section").trigger("drop", { clientY: 40 });
      expect(wrapper.emitted("pinSession")).toBeUndefined();
    });

    it("offers somewhere to drop while it's empty", async () => {
      const wrapper = mountPinned([], "c");

      expect(wrapper.get("[data-testid='pinned-empty']").text()).toBe("Drop here to pin");
      await wrapper.get("section").trigger("drop", { clientY: 10 });
      expect(wrapper.emitted("pinSession")).toEqual([["c", null]]);
    });

    it("unpins a pinned session dropped on its own project", async () => {
      const wrapper = mountProjectGroup({ activeDragSessionId: "a", activeDragProjectId: "project-2", activeDragPinned: true });

      await wrapper.get("section").trigger("dragenter");
      expect(wrapper.get(".project-header").classes()).toContain("project-header--drop-target");
      await wrapper.get("section").trigger("drop", { preventDefault: () => {} });

      expect(wrapper.emitted("unpinSession")).toEqual([["a"]]);
      expect(wrapper.emitted("moveSession")).toBeUndefined();
    });
  });

  describe("the session tree", () => {
    const base = {
      instanceId: "instance-1", workspaceId: "workspace-1", harnessType: "opencode", workspaceDirectory: "/repo",
      workspaceDisplayName: null, isolationStrategy: "worktree", sessionStatus: "idle", instanceStatus: "running",
      lifecycleStatus: "running", retentionStatus: "active", typedInstanceStatus: "running", isHidden: false, tags: [],
    };
    const tracks = { ...base, session: { id: "tracks", title: "Lay the tracks", time: { created: 1, updated: 1 }, tags: [] } };
    const signals = {
      ...base,
      spawnedBySessionId: "tracks",
      spawnKind: "started",
      session: { id: "signals", title: "Wire the signals", time: { created: 1, updated: 1 }, tags: [] },
    };
    const project = (sessions: unknown[]) => ({ ...createProjectGroup(), sessionCount: 12, sessions });

    it("folds and opens from its heading, which shows a chevron", async () => {
      const wrapper = mountProjectGroup({ list: true, project: project([tracks]) });
      expect(wrapper.find(".project-chevron").exists()).toBe(true);
      expect(wrapper.get("button.project-header").attributes("aria-expanded")).toBe("true");
      await wrapper.get("button.project-header").trigger("click");
      expect(wrapper.emitted("toggle")).toEqual([["project-2"]]);
    });

    it("says what waits on you on a folded heading, else what runs, and nothing while it's open", async () => {
      const wrapper = mountProjectGroup({ list: true, expanded: false, project: project([]), rollup: { waiting: 1, running: 2 } });
      const slot = wrapper.get("[data-testid='project-summary']");
      expect(slot.attributes("data-slot")).toBe("waiting");
      expect(slot.get(".sr-only").text()).toBe("1 waiting on you");

      await wrapper.setProps({ rollup: { waiting: 0, running: 2 } });
      expect(wrapper.get("[data-testid='project-summary']").attributes("data-slot")).toBe("running");
      expect(wrapper.get("[data-testid='project-summary'] .sr-only").text()).toBe("2 running");

      await wrapper.setProps({ rollup: { waiting: 0, running: 0 } });
      expect(wrapper.find("[data-testid='project-summary']").exists()).toBe(false);

      await wrapper.setProps({ rollup: { waiting: 1, running: 0 }, expanded: true });
      expect(wrapper.find("[data-testid='project-summary']").exists()).toBe(false);
    });

    it("gives a session with children that aren't loaded its disclosure, and asks for them when it's opened", async () => {
      const wrapper = mountProjectGroup({
        project: project([tracks]),
        treeCounts: new Map([["tracks", { childCount: 2, liveCount: 0, waitingCount: 0 }]]),
      });
      const row = wrapper.get("[data-id='tracks']");
      expect(row.attributes("data-expanded")).toBe("false");
      expect(wrapper.emitted("needChildren")).toBeUndefined();

      await row.trigger("click");
      expect(wrapper.emitted("needChildren")).toEqual([["tracks"]]);
      expect(wrapper.find("[data-testid='session-children-loading']").exists()).toBe(true);
    });

    it("opens by itself, and asks for its children, when something under it is working", () => {
      const wrapper = mountProjectGroup({
        project: project([tracks]),
        treeCounts: new Map([["tracks", { childCount: 2, liveCount: 1, waitingCount: 0 }]]),
      });
      expect(wrapper.get("[data-id='tracks']").attributes("data-expanded")).toBe("true");
      expect(wrapper.emitted("needChildren")).toEqual([["tracks"]]);
    });

    it("shows the loaded children once they're all here, without asking again", () => {
      const wrapper = mountProjectGroup({
        project: project([tracks, signals]),
        treeCounts: new Map([["tracks", { childCount: 1, liveCount: 1, waitingCount: 0 }]]),
        childrenLoaded: new Set(["tracks"]),
      });
      expect(wrapper.get("[data-testid='session-children'] [data-id='signals']").text()).toBe("Wire the signals");
      expect(wrapper.find("[data-testid='session-children-loading']").exists()).toBe(false);
      expect(wrapper.emitted("needChildren")).toBeUndefined();
    });

    it("offers Show older while the project has older sessions", async () => {
      const probe = mountProjectGroup({ project: project([tracks]), hasMore: true });
      expect(probe.get("[data-testid='project-load-more']").text()).toBe("Show older");
      probe.unmount();
      const wrapper = mountProjectGroup({ project: project([tracks]), hasMore: true });
      await wrapper.get("[data-testid='project-load-more']").trigger("click");
      expect(wrapper.emitted("loadMore")).toHaveLength(1);
      await wrapper.setProps({ hasMore: false });
      expect(wrapper.find("[data-testid='project-load-more']").exists()).toBe(false);
    });
  });
});
