import { enableAutoUnmount, flushPromises, mount } from "@vue/test-utils";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ref, shallowRef, type Ref } from "vue";
import MachineSessionsGroup from "@/components/sessions/MachineSessionsGroup.vue";
import NewProjectDialog from "@/components/sessions/NewProjectDialog.vue";
import SessionsPanel from "@/components/sessions/SessionsPanel.vue";
import type { ProjectResponse, SessionListItem } from "@/api/client";
import { HOME_MACHINE_KEY, saveMachines, setActiveMachine, type MachineConnection } from "@/lib/machines";
import { useSettingsNav } from "@/composables/use-settings-nav";
import { useArchiveQueueStore } from "@/stores/archive-queue";
import { useMachinesStore } from "@/stores/machines";
import { useSessionSelectionStore } from "@/stores/session-selection";
import { useSessionsStore } from "@/stores/sessions";
import { machineGroupKey, useSidebarStore } from "@/stores/sidebar";
import { useWorkspaceUiStore } from "@/stores/workspace-ui";

const { navigate, route } = vi.hoisted(() => ({ navigate: vi.fn(), route: { path: undefined as unknown as Ref<string> } }));

vi.mock("@tanstack/vue-router", async () => {
  const vue = await import("vue");
  route.path = vue.ref("/");
  return { useRouter: () => ({ navigate }), useLocation: () => route.path };
});

const { liveProjects } = vi.hoisted(() => ({ liveProjects: { value: [] as ProjectResponse[] } }));

vi.mock("@/composables/use-sessions", () => ({
  useSessions: () => ({ isLoading: shallowRef(false), error: shallowRef(undefined), refetch: vi.fn() }),
}));
vi.mock("@/composables/use-projects", () => ({
  useProjects: () => ({ projects: ref(liveProjects.value), isLoading: shallowRef(false), error: shallowRef(undefined), refetch: vi.fn() }),
}));
// The tree reads Fleet through apiFetch: answer from the sessions the test put in the store, every one a root of its
// project, and from the live projects.
vi.mock("@/lib/api-client", async (importOriginal) => {
  const actual = await importOriginal<typeof import("@/lib/api-client")>();
  const answer = (body: unknown) => new Response(JSON.stringify(body), { status: 200, headers: { "Content-Type": "application/json" } });
  return {
    ...actual,
    apiFetch: vi.fn(async (path: string) => {
      const { useSessionsStore: sessionsStore } = await import("@/stores/sessions");
      const url = new URL(path, "http://fleet.test");
      const listed = sessionsStore().sessions.filter((row) => !row.parentSessionId);
      const asItem = (row: SessionListItem) => ({
        ...row, treeParentId: null, childCount: 0, descendantCount: 0, liveCount: 0, waitingCount: 0, treeActivityAt: null,
      });
      if (url.pathname === "/api/projects") {
        return answer(liveProjects.value.map((p) => ({ ...p, rootCount: listed.filter((row) => row.projectId === p.id).length })));
      }
      if (url.pathname === "/api/sessions/tree") {
        const ids = url.searchParams.get("ids")?.split(",");
        const projectId = url.searchParams.get("projectId");
        const items = ids ? listed.filter((row) => ids.includes(row.session.id))
          : url.searchParams.has("parentId") ? []
            : listed.filter((row) => (row.projectId ?? "__scratch__") === projectId);
        return answer({ items: items.map(asItem), nextBefore: null });
      }
      return new Response("", { status: 404 });
    }),
  };
});
vi.mock("@/composables/use-running-work", () => ({
  useRunningWorkAcrossSessions: () => ({ running: ref([]), groups: ref([]) }),
}));

const aurora: MachineConnection = {
  id: "aurora-id",
  name: "aurora",
  baseUrl: "http://aurora.test:2113",
  token: "aurora-token-0123456789",
  addedAt: "2026-10-01T00:00:00.000Z",
};
const hangar: MachineConnection = { ...aurora, id: "hangar-id", name: "hangar", baseUrl: "http://hangar.test:2113" };

function project(id: string, name: string, position: number): ProjectResponse {
  return { id, name, type: "user", position, description: null, sessionCount: 0, createdAt: "", updatedAt: "" };
}

function item(id: string, title: string, projectId: string): SessionListItem {
  return {
    harnessType: "opencode",
    instanceId: `inst-${id}`, workspaceId: "w", workspaceDirectory: "/repo", workspaceDisplayName: null, isolationStrategy: "existing",
    sessionStatus: "idle", activityStatus: "idle", session: { id, title, time: { created: 1, updated: 1 }, tags: [] } as never,
    instanceStatus: "running", lifecycleStatus: "running", retentionStatus: "active", typedInstanceStatus: "running",
    isHidden: false, tags: [], projectId,
  };
}

/** `menus`: the right-click menus really open (they teleport to the body); unmount such a panel before the body is cleared. */
function mountPanel({ menus = false } = {}) {
  return mount(SessionsPanel, {
    attachTo: document.body,
    global: { stubs: { NewProjectDialog: true, ...(menus ? { teleport: false } : {}) } },
  });
}

function headers(view: ReturnType<typeof mountPanel>): string[] {
  return view.findAll("[data-testid='machine-header']").map((header) =>
    `${header.get(".machine-header__name").text()}${header.attributes("data-machine-live") ? " (live)" : ""}`);
}

// A panel left mounted keeps running, and its stores make its own Pinia the active one for the next test.
enableAutoUnmount(afterEach);

/** The rows marked open, as `machine/session`: `live/` for the live machine's tree. */
function openRows(view: ReturnType<typeof mountPanel>): string[] {
  // The picked project in the list is aria-current too: only session rows count here.
  return view.findAll("[aria-current='true']").filter((row) => row.element.closest("[data-session-id]")).map((row) => {
    const machine = row.element.closest("[data-testid='machine-group']")?.getAttribute("data-machine") ?? "live";
    return `${machine}/${row.element.closest("[data-session-id]")?.getAttribute("data-session-id")}`;
  });
}

/** hangar's last list: two sessions in one project, and another project to move them to. */
function hangarListed() {
  return {
    sessions: [item("hangar-1", "Index for slow search", "p-lumen"), item("hangar-2", "Tidy the footer", "p-lumen"), item("hangar-3", "Draft the guide", "p-docs")],
    projects: [project("p-lumen", "lumen-site", 1), project("p-docs", "lumen-docs", 2)],
    error: null,
    loadedAt: 1,
    loading: false,
  };
}

/** Opens the right-click menu of the first match for `selector`, reads its rows, and closes it. */
async function menuOf(view: ReturnType<typeof mountPanel>, selector: string): Promise<string[]> {
  await view.get(selector).trigger("contextmenu", { clientX: 40, clientY: 40 });
  await flushPromises();
  const labels = [...document.querySelectorAll("[role='menuitem']")].map((row) => row.textContent!.replace(/\s+/g, " ").trim());
  document.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true }));
  await flushPromises();
  return labels;
}

/** The hover button on a row: ⋯, which opens the row's menu (pin and archive are in it). */
function rowButtons(view: ReturnType<typeof mountPanel>, selector: string): string[] {
  return view.get(selector).findAll(".session-more").map((button) => button.attributes("data-testid")!);
}

/** Opens a row's context menu and picks the item with that data-testid. */
async function pickFromMenu(view: ReturnType<typeof mountPanel>, rowSelector: string, testId: string): Promise<void> {
  await view.get(rowSelector).trigger("contextmenu", { clientX: 40, clientY: 40 });
  await flushPromises();
  const item = document.querySelector<HTMLElement>(`[role='menuitem'][data-testid='${testId}']`);
  if (!item) throw new Error(`No menu item ${testId}`);
  item.dispatchEvent(new PointerEvent("pointerdown", { bubbles: true }));
  item.click();
  await flushPromises();
}

/** Keeps the requests that change something, and answers them; reads get a 404, as in the other tests. */
function recordRequests(): Request[] {
  const requests: Request[] = [];
  vi.stubGlobal("fetch", vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const request = input instanceof Request ? input : new Request(String(input), init);
    // Reads, and calls that aren't about a session (usage events), aren't kept.
    if (request.method === "GET" || !new URL(request.url).pathname.startsWith("/api/sessions/")) return new Response("{}", { status: 404 });
    requests.push(request);
    const body = request.method === "PUT" && request.url.endsWith("/pin") ? { pinOrder: 1 } : {};
    return new Response(JSON.stringify(body), { status: 200, headers: { "Content-Type": "application/json" } });
  }));
  return requests;
}

function fakeDataTransfer(): DataTransfer {
  return { effectAllowed: "none", dropEffect: "none", setData: () => undefined, types: [] } as unknown as DataTransfer;
}

/** jsdom has no layout: scrollTop keeps whatever it's set to. */
const scrollTops = new WeakMap<Element, number>();

describe("SessionsPanel across machines", () => {
  beforeEach(() => {
    localStorage.clear();
    sessionStorage.clear();
    setActiveMachine(null);
    saveMachines([aurora, hangar]);
    vi.stubGlobal("fetch", vi.fn(async () => new Response("{}", { status: 404 })));
    Object.defineProperty(HTMLElement.prototype, "scrollTop", {
      configurable: true,
      get(this: Element) {
        return scrollTops.get(this) ?? 0;
      },
      set(this: Element, value: number) {
        scrollTops.set(this, value);
      },
    });
    liveProjects.value = [project("p-fleet", "weave-fleet", 1)];
    route.path.value = "/";
  });

  afterEach(() => {
    setActiveMachine(null);
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("lists a session whose title has terminal codes without them", async () => {
    const esc = String.fromCharCode(27);
    useSessionsStore().setSessions([item("home-1", `${esc}[31mFix${esc}[0m the build`, "p-fleet")]);
    const view = mountPanel();
    await flushPromises();

    expect(view.text()).toContain("Fix the build");
    expect(view.text()).not.toContain("[31m");
    view.unmount();
  });

  it("lists home first and the other machines in the order they were added, with the live one tagged", async () => {
    useSessionsStore().setSessions([item("home-1", "Local work", "p-fleet")]);
    const view = mountPanel();
    await flushPromises();

    expect(headers(view)).toEqual(["This machine (live)", "aurora", "hangar"]);
  });

  it("ends the machine groups with an Add a machine row that opens Settings → Machines with the form asked for", async () => {
    const view = mountPanel();
    await flushPromises();

    await view.get("[data-testid='sessions-add-machine']").trigger("click");

    expect(useSettingsNav().activeSection.value).toBe("machines");
    expect(useSettingsNav().addMachineRequested.value).toBe(true);
    useSettingsNav().addMachineRequested.value = false;
  });

  it("keeps that order when another machine is live: only the live tree moves", async () => {
    setActiveMachine(aurora);
    useSessionsStore().setSessions([item("aurora-1", "Paint the fence", "p-fleet")]);
    const view = mountPanel();
    await flushPromises();

    expect(headers(view)).toEqual(["This machine", "aurora (live)", "hangar"]);
    // Home, not live, shows its tree from its last list; aurora's live tree sits in aurora's slot.
    const groups = view.findAll("[data-testid='machine-group']").map((group) => group.attributes("data-machine"));
    expect(groups).toEqual([HOME_MACHINE_KEY, hangar.id]);
  });

  it("opens another machine's session in place, without a reload", async () => {
    navigate.mockClear();
    const machines = useMachinesStore();
    machines.others = {
      ...machines.others,
      [hangar.id]: { sessions: [item("hangar-1", "Index for slow search", "p-lumen")], projects: [project("p-lumen", "lumen-site", 1)], error: null, loadedAt: 1, loading: false },
    };
    useSessionsStore().setSessions([item("home-1", "Local work", "p-fleet")]);
    const view = mountPanel();
    await flushPromises();

    await view.get("[data-machine='hangar-id'] [data-testid='machine-session-row']").trigger("click");

    expect(navigate).toHaveBeenCalledWith({
      to: "/sessions/$id",
      params: { id: "hangar-1" },
      search: { instanceId: "inst-hangar-1", parentSessionId: undefined },
    });
    expect(machines.sessionTarget("hangar-1")).toMatchObject({ key: hangar.id, isLive: false });
    view.unmount();
  });

  it("starts a new session on another machine from its heading, without switching to it", async () => {
    useSessionsStore().setSessions([item("home-1", "Local work", "p-fleet")]);
    const view = mountPanel();
    await flushPromises();

    const group = view.findAllComponents(MachineSessionsGroup).find((candidate) => candidate.props("machine").key === hangar.id)!;
    group.vm.$emit("newSession");

    expect(useWorkspaceUiStore().newSessionMachine).toBe(hangar.id);
    view.unmount();
  });

  it("opens New Project on another machine from its heading, and shows the new project there at once", async () => {
    useSessionsStore().setSessions([item("home-1", "Local work", "p-fleet")]);
    const machines = useMachinesStore();
    const refresh = vi.spyOn(machines, "refreshMachine").mockResolvedValue();
    const sidebar = useSidebarStore();
    sidebar.setGroupCollapsed(machineGroupKey(hangar.id), true);
    const view = mountPanel();
    await flushPromises();

    const group = view.findAllComponents(MachineSessionsGroup).find((candidate) => candidate.props("machine").key === hangar.id)!;
    group.vm.$emit("newProject");
    await flushPromises();

    const dialog = view.findComponent(NewProjectDialog);
    expect(dialog.props("open")).toBe(true);
    expect(dialog.props("machineKey")).toBe(hangar.id);

    dialog.vm.$emit("created", project("p-new", "Release pipeline", 3), hangar.id);
    await flushPromises();
    expect(refresh).toHaveBeenCalledWith(hangar.id);
    expect(sidebar.isGroupCollapsed(machineGroupKey(hangar.id))).toBe(false);

    // The panel's own New Project button starts on the machine you're on again.
    await view.get("[aria-label='New project']").trigger("click");
    expect(view.findComponent(NewProjectDialog).props("machineKey")).toBeNull();
    view.unmount();
  });

  // Regression (0.69.0): once machines switched in place, nothing made another machine live, and its projects lost
  // their + and menu for good.
  it("gives another machine's projects their + and menu, and the + starts a session there, in that project", async () => {
    navigate.mockClear();
    const machines = useMachinesStore();
    machines.others = {
      ...machines.others,
      [hangar.id]: { sessions: [item("hangar-1", "Index for slow search", "p-lumen")], projects: [project("p-lumen", "lumen-site", 1)], error: null, loadedAt: 1, loading: false },
    };
    useSessionsStore().setSessions([item("home-1", "Local work", "p-fleet")]);
    const view = mountPanel();
    await flushPromises();

    // Open hangar's session in place: hangar is the machine you're on, home stays live.
    await view.get("[data-machine='hangar-id'] [data-testid='machine-session-row']").trigger("click");
    machines.setCurrent(hangar.id);
    navigate.mockClear();

    // The right-click menu is on the project, as on home's (its trigger carries the menu's state).
    expect(view.get("[data-machine='hangar-id'] .project-shell").attributes("data-state")).toBe("closed");

    await view.get("[data-machine='hangar-id'] [data-testid='project-new-session']").trigger("click");

    expect(useWorkspaceUiStore().newSessionMachine).toBeNull(); // null is the machine you're on: hangar
    expect(machines.currentKey).toBe(hangar.id);
    expect(navigate).toHaveBeenCalledWith({ to: "/sessions/new", search: { projectId: "p-lumen", source: undefined } });
    view.unmount();
  });

  it("starts a session in another machine's project from its +, on that machine, while you're on home", async () => {
    navigate.mockClear();
    const machines = useMachinesStore();
    machines.others = {
      ...machines.others,
      [hangar.id]: { sessions: [], projects: [project("p-lumen", "lumen-site", 1)], error: null, loadedAt: 1, loading: false },
    };
    const view = mountPanel();
    await flushPromises();

    await view.get("[data-machine='hangar-id'] [data-testid='project-new-session']").trigger("click");

    expect(useWorkspaceUiStore().newSessionMachine).toBe(hangar.id);
    expect(navigate).toHaveBeenCalledWith({ to: "/sessions/new", search: { projectId: "p-lumen", source: undefined } });
    view.unmount();
  });

  it("renames another machine's project on that machine, and lists that machine again", async () => {
    const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
      const url = input instanceof Request ? input.url : String(input);
      return url.includes("/api/projects/p-lumen")
        ? new Response(JSON.stringify(project("p-lumen", "lumen-docs", 1)), { status: 200, headers: { "Content-Type": "application/json" } })
        : new Response("{}", { status: 404 });
    });
    vi.stubGlobal("fetch", fetchMock);
    const machines = useMachinesStore();
    machines.others = {
      ...machines.others,
      [hangar.id]: { sessions: [], projects: [project("p-lumen", "lumen-site", 1)], error: null, loadedAt: 1, loading: false },
    };
    const refresh = vi.spyOn(machines, "refreshMachine").mockResolvedValue();
    const view = mountPanel();
    await flushPromises();

    await view.get("[data-machine='hangar-id'] .project-header").trigger("keydown", { key: "F2" });
    const input = view.get("[data-machine='hangar-id'] input");
    await input.setValue("lumen-docs");
    await input.trigger("keydown", { key: "Enter" });
    await flushPromises();

    const renames = fetchMock.mock.calls
      .map(([input]) => (input instanceof Request ? input : null))
      .filter((request): request is Request => request !== null && request.url.includes("/api/projects/p-lumen"));
    expect(renames.map((request) => `${request.method} ${request.url}`)).toEqual(["PATCH http://hangar.test:2113/api/projects/p-lumen"]);
    expect(refresh).toHaveBeenCalledWith(hangar.id);
    view.unmount();
  });

  // Regression: once sessions on other machines opened in place, their rows were still drawn links-only.
  it("offers every row and project action this machine's tree offers on another machine's tree", async () => {
    const machines = useMachinesStore();
    machines.others = { ...machines.others, [hangar.id]: hangarListed() };
    // Its list stays as given, and it answers: its feed and reads can't get through in a test.
    vi.spyOn(machines, "refreshMachine").mockResolvedValue();
    vi.spyOn(machines, "isAnswering").mockReturnValue(true);
    // Two projects here too, as on hangar: a project's menu offers moving it among them.
    liveProjects.value = [project("p-fleet", "weave-fleet", 1), project("p-kestrel", "kestrel-app", 2)];
    useSessionsStore().setSessions([item("home-1", "Local work", "p-fleet"), item("home-2", "Fix the build", "p-kestrel")]);

    let view = mountPanel({ menus: true });
    await flushPromises();
    const liveRow = await menuOf(view, "[data-testid='session-row']");
    // This machine is listed first: the first project is its own.
    const liveProject = await menuOf(view, ".project-shell");
    const liveButtons = rowButtons(view, "[data-session-id='home-1']");
    view.unmount();
    document.body.innerHTML = "";

    view = mountPanel({ menus: true });
    await flushPromises();
    const otherRow = await menuOf(view, "[data-machine='hangar-id'] [data-session-id='hangar-1'] [data-testid='machine-session-row']");
    const otherProject = await menuOf(view, "[data-machine='hangar-id'] .project-shell");
    const otherButtons = rowButtons(view, "[data-machine='hangar-id'] [data-session-id='hangar-1']");

    // The same, except what needs this machine: its folder opens here ("Open in", so Copy path instead), and
    // Automations is this machine's page.
    expect(otherRow).toEqual(liveRow
      .filter((label) => !label.startsWith("Repeat on a schedule"))
      .map((label) => (label.startsWith("Open in") ? "Copy path" : label)));
    expect(otherProject).toEqual(liveProject);
    expect(otherButtons).toEqual(liveButtons);
    expect(view.get("[data-machine='hangar-id'] [data-session-id='hangar-1']").attributes("draggable")).toBe("true");
    view.unmount();
  });

  it("sends another machine's row actions to that machine, and lists that machine again", async () => {
    const requests = recordRequests();
    const machines = useMachinesStore();
    machines.others = { ...machines.others, [hangar.id]: hangarListed() };
    machines.rememberSessions(hangar.id, ["hangar-1", "hangar-2"]);
    const refresh = vi.spyOn(machines, "refreshMachine").mockResolvedValue();
    vi.spyOn(machines, "isAnswering").mockReturnValue(true);
    useSessionsStore().setSessions([item("home-1", "Local work", "p-fleet")]);
    const view = mountPanel({ menus: true });
    await flushPromises();
    const row = () => view.get("[data-machine='hangar-id'] [data-session-id='hangar-1']");

    // Rename (F2, as on this machine's rows).
    await row().get("[data-testid='machine-session-row']").trigger("keydown", { key: "F2" });
    const input = row().get("input[aria-label='Session name']");
    await input.setValue("Index for faster search");
    await input.trigger("keydown", { key: "Enter" });
    await flushPromises();
    expect(machines.others[hangar.id].sessions[0].session.title).toBe("Index for faster search");

    // Pin, then unpin: it moves to hangar's Pinned and back.
    await pickFromMenu(view, "[data-machine='hangar-id'] [data-session-id='hangar-1'] [data-testid='machine-session-row']", "session-context-pin");
    await flushPromises();
    expect(view.find("[data-machine='hangar-id'] [data-testid='pinned-group'] [data-session-id='hangar-1']").exists()).toBe(true);
    await pickFromMenu(view, "[data-machine='hangar-id'] [data-session-id='hangar-1'] [data-testid='machine-session-row']", "session-context-pin");
    await flushPromises();
    expect(view.find("[data-machine='hangar-id'] [data-testid='pinned-group']").exists()).toBe(false);

    // Drag it onto hangar's other project.
    await row().trigger("dragstart", { dataTransfer: fakeDataTransfer() });
    await view.get("[data-machine='hangar-id'] [data-project-id='p-docs']").trigger("drop");
    await flushPromises();
    expect(machines.others[hangar.id].sessions[0].projectId).toBe("p-docs");

    // Archive: gone from hangar's tree at once, archived there when Undo runs out.
    await pickFromMenu(view, "[data-machine='hangar-id'] [data-session-id='hangar-1'] [data-testid='machine-session-row']", "session-context-archive");
    expect(view.find("[data-machine='hangar-id'] [data-session-id='hangar-1']").exists()).toBe(false);
    await useArchiveQueueStore().flush();
    await flushPromises();

    expect(requests.map((request) => `${request.method} ${request.url}`)).toEqual([
      "PATCH http://hangar.test:2113/api/sessions/hangar-1",
      "PUT http://hangar.test:2113/api/sessions/hangar-1/pin",
      "DELETE http://hangar.test:2113/api/sessions/hangar-1/pin",
      "PATCH http://hangar.test:2113/api/sessions/hangar-1/project",
      "PATCH http://hangar.test:2113/api/sessions/hangar-1/retention",
    ]);
    expect(refresh).toHaveBeenCalledWith(hangar.id);
    expect(refresh.mock.calls.every(([key]) => key === hangar.id)).toBe(true);
    view.unmount();
  });

  it("keeps a pick on one machine, and a bulk archive goes to that machine only", async () => {
    const requests = recordRequests();
    const machines = useMachinesStore();
    machines.others = { ...machines.others, [hangar.id]: hangarListed() };
    vi.spyOn(machines, "refreshMachine").mockResolvedValue();
    vi.spyOn(machines, "isAnswering").mockReturnValue(true);
    useSessionsStore().setSessions([item("home-1", "Local work", "p-fleet")]);
    const view = mountPanel();
    await flushPromises();
    const selection = useSessionSelectionStore();

    await view.get("[data-session-id='home-1'] [data-testid='session-row']").trigger("click", { ctrlKey: true });
    expect([...selection.selectedIds]).toEqual(["home-1"]);

    // Picking on hangar starts again there: this machine's row is let go.
    await view.get("[data-session-id='hangar-1'] [data-testid='machine-session-row']").trigger("click", { ctrlKey: true });
    await view.get("[data-session-id='hangar-2'] [data-testid='machine-session-row']").trigger("click", { shiftKey: true });
    expect([...selection.selectedIds].sort()).toEqual(["hangar-1", "hangar-2"]);
    expect(view.find("[data-session-id='home-1'] .session-check").exists()).toBe(false);

    await view.get("[data-testid='session-selection-archive']").trigger("click");
    await useArchiveQueueStore().flush();
    await flushPromises();

    expect(requests.map((request) => `${request.method} ${request.url}`).sort()).toEqual([
      "PATCH http://hangar.test:2113/api/sessions/hangar-1/retention",
      "PATCH http://hangar.test:2113/api/sessions/hangar-2/retention",
    ]);
    view.unmount();
  });

  it("offers no actions on a machine that isn't answering", async () => {
    const machines = useMachinesStore();
    machines.others = { ...machines.others, [hangar.id]: { ...hangarListed(), error: "Can't reach hangar." } };
    const view = mountPanel();
    await flushPromises();

    const row = view.get("[data-machine='hangar-id'] [data-session-id='hangar-1']");
    expect(row.attributes("draggable")).toBe("false");
    expect(row.find("[data-testid='session-row-more']").exists()).toBe(true);
    expect(row.find("[data-testid='session-row-pin']").exists()).toBe(false);
    view.unmount();
  });

  it("Work here makes that machine the one you're on and goes to its first page in place", async () => {
    navigate.mockClear();
    const machines = useMachinesStore();
    const view = mountPanel();
    await flushPromises();

    const group = view.findAllComponents(MachineSessionsGroup).find((candidate) => candidate.props("machine").key === hangar.id)!;
    group.vm.$emit("workHere");

    expect(machines.currentKey).toBe(hangar.id);
    expect(navigate).toHaveBeenCalledWith({ to: "/" });
    view.unmount();
  });

  it("marks the open session's row on the machine it's on, and only that row, with no Live badge on any heading", async () => {
    const machines = useMachinesStore();
    machines.others = {
      ...machines.others,
      [hangar.id]: { sessions: [item("hangar-1", "Index for slow search", "p-lumen")], projects: [project("p-lumen", "lumen-site", 1)], error: null, loadedAt: 1, loading: false },
    };
    useSessionsStore().setSessions([item("home-1", "Local work", "p-fleet"), item("home-2", "Tidy the docs", "p-fleet")]);
    route.path.value = "/sessions/home-1";
    const view = mountPanel();
    await flushPromises();
    expect(openRows(view)).toEqual(["live/home-1"]);

    // Open hangar's session in place: its row is marked, and home's isn't left marked.
    await view.get("[data-machine='hangar-id'] [data-testid='machine-session-row']").trigger("click");
    route.path.value = "/sessions/hangar-1";
    await flushPromises();
    expect(openRows(view)).toEqual(["hangar-id/hangar-1"]);
    expect(view.find(".machine-header__live").exists()).toBe(false);
    expect(view.findAll("[data-testid='machine-header']").every((header) => !header.text().includes("Live"))).toBe(true);

    // And back to one of home's.
    route.path.value = "/sessions/home-2";
    await flushPromises();
    expect(openRows(view)).toEqual(["live/home-2"]);
    view.unmount();
  });

  it("marks another machine's session open after a reload with it open", async () => {
    useMachinesStore().rememberSessions(hangar.id, ["hangar-1"]);
    const machines = useMachinesStore();
    machines.others = {
      ...machines.others,
      [hangar.id]: { sessions: [item("hangar-1", "Index for slow search", "p-lumen")], projects: [project("p-lumen", "lumen-site", 1)], error: null, loadedAt: 1, loading: false },
    };
    useSessionsStore().setSessions([item("home-1", "Local work", "p-fleet")]);
    route.path.value = "/sessions/hangar-1";
    const view = mountPanel();
    await flushPromises();

    expect(openRows(view)).toEqual(["hangar-id/hangar-1"]);
    view.unmount();
  });
});

describe("SessionsPanel with no other machines", () => {
  beforeEach(() => {
    localStorage.clear();
    sessionStorage.clear();
    setActiveMachine(null);
    saveMachines([]);
    vi.stubGlobal("fetch", vi.fn(async () => new Response("{}", { status: 404 })));
    liveProjects.value = [project("p-fleet", "weave-fleet", 1)];
    route.path.value = "/";
  });

  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("shows no machine headings and marks the open session's row, as it always has", async () => {
    useSessionsStore().setSessions([item("home-1", "Local work", "p-fleet"), item("home-2", "Tidy the docs", "p-fleet")]);
    route.path.value = "/sessions/home-2";
    const view = mountPanel();
    await flushPromises();

    expect(view.findAll("[data-testid='machine-header']")).toHaveLength(0);
    expect(view.findAll("[data-testid='machine-group']")).toHaveLength(0);
    expect(openRows(view)).toEqual(["live/home-2"]);

    route.path.value = "/sessions/home-1";
    await flushPromises();
    expect(openRows(view)).toEqual(["live/home-1"]);
    view.unmount();
  });
});

// The desktop app alone, a browser on one Fleet: no other machines listed, and the list is what it always was.
describe("SessionsPanel with no other machines", () => {
  beforeEach(() => {
    localStorage.clear();
    sessionStorage.clear();
    setActiveMachine(null);
    saveMachines([]);
    liveProjects.value = [project("p-fleet", "weave-fleet", 1), project("p-kestrel", "kestrel-app", 2)];
  });

  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("shows no machine headings, and its rows act on this machine as before", async () => {
    const requests = recordRequests();
    useSessionsStore().setSessions([item("home-1", "Local work", "p-fleet"), item("home-2", "Fix the build", "p-fleet")]);
    const view = mountPanel({ menus: true });
    await flushPromises();

    expect(view.findAll("[data-testid='machine-header']")).toHaveLength(0);
    expect(view.findAll("[data-testid='machine-group']")).toHaveLength(0);
    expect(view.findAll("[data-testid='machine-session-row']")).toHaveLength(0);
    expect(rowButtons(view, "[data-session-id='home-1']")).toEqual(["session-row-more"]);

    const menu = await menuOf(view, "[data-session-id='home-1'] [data-testid='session-row']");
    expect(menu).toContain("Open in");
    expect(menu).not.toContain("Copy path");

    await pickFromMenu(view, "[data-session-id='home-1'] [data-testid='session-row']", "session-context-pin");
    await flushPromises();
    // A pinned session leaves its project's tree for Pinned, at the top of the list.
    expect(view.find("[data-testid='tree-project'] [data-session-id='home-1']").exists()).toBe(false);
    expect(view.find("[data-testid='pinned-group'] [data-session-id='home-1']").exists()).toBe(true);

    const selection = useSessionSelectionStore();
    await view.get("[data-session-id='home-2'] [data-testid='session-row']").trigger("click", { ctrlKey: true });
    expect(selection.isSelectingOn(null)).toBe(true);
    await view.get("[data-testid='session-selection-archive']").trigger("click");
    await useArchiveQueueStore().flush();
    await flushPromises();

    const origin = window.location.origin;
    expect(requests.map((request) => `${request.method} ${request.url.replace(origin, "")}`)).toEqual([
      "PUT /api/sessions/home-1/pin",
      "PATCH /api/sessions/home-2/retention",
    ]);
    view.unmount();
  });
});

describe("SessionsPanel's session tree", () => {
  beforeEach(() => {
    localStorage.clear();
    sessionStorage.clear();
    setActiveMachine(null);
    saveMachines([]);
    vi.stubGlobal("fetch", vi.fn(async () => new Response("{}", { status: 404 })));
    liveProjects.value = [project("p-fleet", "weave-fleet", 1), project("p-kestrel", "kestrel-app", 2)];
    route.path.value = "/";
  });

  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  const listed = (view: ReturnType<typeof mountPanel>) =>
    view.findAll("[data-testid='tree-project'] [data-session-id]").map((row) => row.attributes("data-session-id"));

  it("lists every project in its fixed order, each followed by its own sessions, with no project picked", async () => {
    useSessionsStore().setSessions([item("home-1", "Local work", "p-fleet"), item("home-2", "Fix the build", "p-kestrel")]);
    const view = mountPanel();
    await flushPromises();

    expect(view.findAll("[data-testid='tree-project']").map((group) => group.get(".project-title").text()))
      .toEqual(["weave-fleet", "kestrel-app"]);
    expect(listed(view)).toEqual(["home-1", "home-2"]);
    expect(view.find("[data-testid='sessions-split']").exists()).toBe(false);
    expect(view.find(".sessions-label__text").text()).toBe("Sessions");
  });

  it("folds a project on click and remembers it, without opening it when something inside starts waiting", async () => {
    useSessionsStore().setSessions([item("home-1", "Local work", "p-fleet"), item("home-2", "Fix the build", "p-kestrel")]);
    const view = mountPanel();
    await flushPromises();

    await view.findAll("[data-testid='tree-project'] .project-header")[0]!.trigger("click");
    await flushPromises();
    expect(listed(view)).toEqual(["home-2"]);
    expect(view.findAll("[data-testid='tree-project'] .project-header")[0]!.attributes("aria-expanded")).toBe("false");

    useSessionsStore().patchSession("home-1", { sessionStatus: "waiting_input" });
    await flushPromises();
    expect(listed(view)).toEqual(["home-2"]);
  });

  it("lists as before while a search is typed, across every project", async () => {
    useSessionsStore().setSessions([item("home-1", "Local work", "p-fleet"), item("home-2", "Fix the build", "p-kestrel")]);
    const view = mountPanel();
    await flushPromises();

    await view.get("input[type='search']").setValue("build");
    await flushPromises();
    expect(view.find("[data-testid='sessions-tree']").exists()).toBe(false);
    expect(view.find("[data-session-id='home-2']").exists()).toBe(true);
    expect(view.find("[data-session-id='home-1']").exists()).toBe(false);
  });
});
