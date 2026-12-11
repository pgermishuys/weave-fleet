import { flushPromises, mount } from "@vue/test-utils";
import { beforeEach, describe, expect, it, vi } from "vitest";
import type { DefineComponent } from "vue";
import SessionDetailHeaderComponent from "@/components/session/SessionDetailHeader.vue";
import { useSidebarStore } from "@/stores/sidebar";
import { useSessionsStore } from "@/stores/sessions";
import type { SessionListItem } from "@/api/client";
import { MACHINE_TARGET, targetFor } from "@/lib/machine-target";
import { saveMachines, type MachineConnection } from "@/lib/machines";
import { useMachinesStore } from "@/stores/machines";
import { requestAddTag, useTagRequest } from "@/composables/use-tag-request";

const clearRequest = () => useTagRequest().clear();

interface HeaderProps {
  id: string;
  title?: string;
  activityStatus?: string | null;
  lifecycleStatus?: string | null;
  retryAttempt?: number | null;
  retentionStatus?: string | null;
  tags?: string[];
  directory?: string | null;
  editingTitle?: boolean;
  canRestore?: boolean;
  lineageParentId?: string | null;
  lineageKind?: "fork" | "started" | "subagent" | null;
}

// The named "actions" slot trips the mount() typings in @vue/test-utils 2.2.7.
const SessionDetailHeader = SessionDetailHeaderComponent as unknown as DefineComponent<HeaderProps>;

const { navigate, apiFetch } = vi.hoisted(() => ({ navigate: vi.fn(), apiFetch: vi.fn() }));
vi.mock("@tanstack/vue-router", () => ({ useRouter: () => ({ navigate }) }));
vi.mock("@/lib/api-client", () => ({ apiFetchOn: (_machine: unknown, ...args: unknown[]) => apiFetch(...args) }));

function mountHeader(props: Partial<HeaderProps> = {}) {
  return mount(SessionDetailHeader, {
    props: {
      id: "session-1",
      title: "Consolidate status indicators",
      activityStatus: "busy",
      lifecycleStatus: "running",
      ...props,
    },
    global: {
      stubs: {
        SessionContextChips: true,
        SessionBranchMenu: true,
      },
    },
  });
}

describe("SessionDetailHeader status", () => {
  it("shows no visible status while a sessions list is on screen", () => {
    useSidebarStore().registerSessionList();
    const wrapper = mountHeader();

    expect(wrapper.find("[data-testid='session-header-glyph']").exists()).toBe(false);
    expect(wrapper.find("[data-testid='session-retry-note']").exists()).toBe(false);
  });

  it("keeps a screen-reader status with the activity for tests and assistive tech", () => {
    const wrapper = mountHeader({ activityStatus: "idle" });
    const status = wrapper.get("[data-testid='session-status-indicator']");

    expect(status.attributes("role")).toBe("status");
    expect(status.classes()).toContain("sr-only");
    expect(status.attributes("data-status")).toBe("idle");
    expect(status.text()).toBe("Idle");
  });

  it("shows the row's glyph before the title when no sessions list is on screen", async () => {
    const release = useSidebarStore().registerSessionList();
    const wrapper = mountHeader();
    expect(wrapper.find("[data-testid='session-header-glyph']").exists()).toBe(false);

    release();
    await wrapper.vm.$nextTick();

    const glyph = wrapper.get("[data-testid='session-header-glyph']");
    expect(glyph.classes()).toContain("status-glyph--working");
    expect(glyph.attributes("aria-label")).toBe("Working");
  });

  it("names a retry and its attempt next to the title", () => {
    useSidebarStore().registerSessionList();
    const wrapper = mountHeader({ activityStatus: "retry", retryAttempt: 3 });

    expect(wrapper.get("[data-testid='session-retry-note']").text()).toBe("Retrying · attempt 3");
    expect(wrapper.get("[data-testid='session-status-indicator']").attributes("data-status")).toBe("retry");
  });

  it("says a session stopped on a question needs input, with the row's diamond", () => {
    const wrapper = mountHeader({ activityStatus: "waiting_input" });
    const status = wrapper.get("[data-testid='session-status-indicator']");

    expect(status.attributes("data-status")).toBe("waiting");
    expect(status.text()).toBe("Needs input");
    expect(wrapper.get("[data-testid='session-header-glyph']").attributes("aria-label")).toBe("Needs input");
  });
});

describe("SessionDetailHeader rename and restore", () => {
  it("asks to edit the title on double-click", async () => {
    const wrapper = mountHeader();

    await wrapper.get("[data-testid='session-title']").trigger("dblclick");

    expect(wrapper.emitted("update:editingTitle")).toEqual([[true]]);
  });

  it("does not offer rename for an archived session", async () => {
    const wrapper = mountHeader({ retentionStatus: "archived" });

    await wrapper.get("[data-testid='session-title']").trigger("dblclick");

    expect(wrapper.emitted("update:editingTitle")).toBeUndefined();
  });

  it("saves a changed title on Enter", async () => {
    const wrapper = mountHeader({ editingTitle: true });
    const input = wrapper.get<HTMLInputElement>("[data-testid='session-title-input']");

    await input.setValue("Unify status");
    await input.trigger("keydown", { key: "Enter" });

    expect(wrapper.emitted("rename")).toEqual([["Unify status"]]);
    expect(wrapper.emitted("update:editingTitle")).toEqual([[false]]);
  });

  it("keeps the old title on Escape", async () => {
    const wrapper = mountHeader({ editingTitle: true });
    const input = wrapper.get<HTMLInputElement>("[data-testid='session-title-input']");

    await input.setValue("Something else");
    await input.trigger("keydown", { key: "Escape" });

    expect(wrapper.emitted("rename")).toBeUndefined();
    expect(wrapper.emitted("update:editingTitle")).toEqual([[false]]);
  });

  it("offers Restore on the archived banner", async () => {
    const wrapper = mountHeader({ retentionStatus: "archived", canRestore: true });

    await wrapper.get("[data-testid='session-restore-button']").trigger("click");

    expect(wrapper.emitted("restore")).toHaveLength(1);
  });
});

describe("SessionDetailHeader lineage", () => {
  beforeEach(() => {
    navigate.mockReset();
    apiFetch.mockReset();
  });

  it("links a session another session started back to it, by its title", async () => {
    useSessionsStore().setSessions([{
      harnessType: "opencode",
      instanceId: "i-parent", workspaceId: "w", workspaceDirectory: "/repo", workspaceDisplayName: null, isolationStrategy: "existing",
      sessionStatus: "idle", session: { id: "parent", title: "What can we learn from t3code?" } as SessionListItem["session"],
      instanceStatus: "running", lifecycleStatus: "running", retentionStatus: "active", typedInstanceStatus: "running",
      isHidden: false, tags: [],
    }]);
    const wrapper = mountHeader({ lineageParentId: "parent", lineageKind: "started" });
    const link = wrapper.get("[data-testid='session-lineage-link']");

    expect(link.text()).toBe("Started by What can we learn from t3code?");
    // On a phone the pill shows only its icon; its label still names the parent.
    expect(link.attributes("aria-label")).toBe("This session was started by What can we learn from t3code?");
    expect(link.attributes("href")).toBe("/sessions/parent?instanceId=i-parent");
    await link.trigger("click", { button: 0 });
    expect(navigate).toHaveBeenCalledWith({
      to: "/sessions/$id", params: { id: "parent" }, search: { instanceId: "i-parent", parentSessionId: undefined },
    });
    expect(apiFetch).not.toHaveBeenCalled();
  });

  it("says Forked from, fetching the title of a parent the list doesn't hold", async () => {
    apiFetch.mockResolvedValue({ ok: true, json: async () => ({ title: "An archived session" }) });
    const wrapper = mountHeader({ lineageParentId: "archived-parent", lineageKind: "fork" });
    await flushPromises();

    expect(apiFetch).toHaveBeenCalledWith("/api/sessions/archived-parent");
    expect(wrapper.get("[data-testid='session-lineage-link']").text()).toBe("Forked from An archived session");
  });

  it("has no link for a session the user started", () => {
    expect(mountHeader().find("[data-testid='session-lineage-link']").exists()).toBe(false);
  });
});

describe("SessionDetailHeader for a session on a machine that isn't answering", () => {
  const mini: MachineConnection = {
    id: "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
    name: "mini",
    baseUrl: "http://mini.example.test:2113",
    token: "mini-token-0123456789",
    addedAt: "2026-10-08T00:00:00.000Z",
  };

  function mountOnMini() {
    saveMachines([mini]);
    useMachinesStore().others = { [mini.id]: { sessions: [], projects: [], error: "Can't reach mini.", loadedAt: 1, loading: false } };
    return mount(SessionDetailHeader, {
      props: { id: "session-1", title: "Hero image sizes", activityStatus: "busy", lifecycleStatus: "running" },
      global: {
        stubs: { SessionContextChips: true, SessionBranchMenu: true },
        provide: { [MACHINE_TARGET]: () => targetFor(mini) },
      },
    });
  }

  it("says the machine isn't answering, instead of Working", () => {
    const wrapper = mountOnMini();

    expect(wrapper.get("[data-testid='session-status-indicator']").attributes("data-status")).toBe("not-answering");
    expect(wrapper.get("[data-testid='session-status-indicator']").text()).toBe("Not answering");
  });
});

describe("SessionDetailHeader removed checkout", () => {
  it("offers Restore now while the checkout is removed, and puts it back", async () => {
    const sessions = useSessionsStore();
    sessions.setSessions([{ workspaceId: "ws-1", session: { id: "session-1", title: "t", time: { created: 1, updated: 1 }, tags: [] }, checkoutRemovedAt: "2026-10-01T10:00:00Z" } as unknown as SessionListItem]);
    apiFetch.mockResolvedValue(new Response(null, { status: 204 }));
    const wrapper = mountHeader({ checkoutRemovedAt: "2026-10-01T10:00:00Z" } as Partial<HeaderProps>);

    expect(wrapper.get("[data-testid='session-checkout-chip']").text()).toContain("Checkout removed");
    await wrapper.get("[data-testid='session-checkout-restore']").trigger("click");
    await flushPromises();

    expect(apiFetch).toHaveBeenCalledWith("/api/storage/worktrees/ws-1/restore", { method: "POST" });
    expect(sessions.sessionById("session-1")?.checkoutRemovedAt).toBeNull();
  });

  it("shows the server's sentence when the restore fails, and no chip when nothing was removed", async () => {
    useSessionsStore().setSessions([{ workspaceId: "ws-1", session: { id: "session-1", title: "t", time: { created: 1, updated: 1 }, tags: [] } } as unknown as SessionListItem]);
    apiFetch.mockResolvedValue(new Response(JSON.stringify({ error: "The branch fleet/x isn't there any more." }), { status: 409 }));
    const wrapper = mountHeader({ checkoutRemovedAt: "2026-10-01T10:00:00Z" } as Partial<HeaderProps>);
    await wrapper.get("[data-testid='session-checkout-restore']").trigger("click");
    await flushPromises();
    expect(wrapper.get("[data-testid='session-checkout-chip']").text()).toContain("isn't there any more");

    await wrapper.setProps({ checkoutRemovedAt: null } as Partial<HeaderProps>);
    expect(wrapper.find("[data-testid='session-checkout-chip']").exists()).toBe(false);
  });
});

describe("SessionDetailHeader one line", () => {
  const directory = "/home/sam/code/orbit-api-worktrees/fleet-session-7f3a9c21";

  it("has no second line: machine, harness, folder and model moved out of the header", () => {
    const wrapper = mountHeader({ directory, tags: ["frontend"] } as Partial<HeaderProps>);

    for (const testid of ["session-machine", "session-harness-label", "session-profile-label", "session-model-label", "session-directory", "session-copy-directory"]) {
      expect(wrapper.find(`[data-testid='${testid}']`).exists()).toBe(false);
    }
    expect(wrapper.find(".session-detail-header__meta-row").exists()).toBe(false);
  });

  it("puts the folder path in the title's tooltip", () => {
    const wrapper = mountHeader({ directory } as Partial<HeaderProps>);

    expect(wrapper.get("[data-testid='session-title']").attributes("title")).toBe(`${directory}\nDouble-click to rename`);
  });

  it("shows no tag pills and no + when a session has no tags", () => {
    const wrapper = mountHeader();

    expect(wrapper.find(".session-detail-header__tags-row").exists()).toBe(false);
    expect(wrapper.find("[aria-label='Add tag']").exists()).toBe(false);
  });

  it("shows tags as pills after the title, and removes one with its ×", async () => {
    apiFetch.mockResolvedValue(new Response(null, { status: 204 }));
    useSessionsStore().setSessions([{ workspaceId: "ws-1", session: { id: "session-1", title: "t", time: { created: 1, updated: 1 }, tags: ["frontend", "mock-api"] } } as unknown as SessionListItem]);
    const wrapper = mountHeader({ tags: ["frontend", "mock-api"] } as Partial<HeaderProps>);

    expect(wrapper.get(".session-detail-header__tags-row").text()).toContain("frontend");
    await wrapper.get("[aria-label='Remove tag frontend']").trigger("click");
    await flushPromises();

    expect(apiFetch).toHaveBeenCalledWith("/api/sessions/session-1/tags", expect.objectContaining({ body: JSON.stringify({ tags: ["mock-api"] }) }));
  });

  it("opens the tag input when 'Add tag…' is asked for this session, and for one opened later", async () => {
    // Headers from earlier tests are still mounted; this id is nobody else's.
    const other = mountHeader({ id: "session-other" });
    requestAddTag("session-tag");
    await flushPromises();
    expect(other.find("[data-testid='tag-input']").exists()).toBe(false);

    const wrapper = mountHeader({ id: "session-tag" });
    await flushPromises();
    expect(wrapper.find("[data-testid='tag-input']").exists()).toBe(true);
    expect(useTagRequest().requested.value).toBeNull();
    clearRequest();
  });

  it("keeps the tag input open when a closing menu blurs it right after it opens", async () => {
    const wrapper = mount(SessionDetailHeader, {
      props: { id: "session-blur", title: "t", activityStatus: "idle", lifecycleStatus: "running" },
      global: { stubs: { SessionContextChips: true, SessionBranchMenu: true } },
      attachTo: document.body,
    });
    requestAddTag("session-blur");
    await flushPromises();
    const input = wrapper.get("[data-testid='tag-input']");
    await input.trigger("blur");
    await flushPromises();
    expect(wrapper.find("[data-testid='tag-input']").exists()).toBe(true);
    wrapper.unmount();
  });

  it("drops the 'not running' banner but keeps the lost-connection one", () => {
    expect(mountHeader({ lifecycleStatus: "stopped" }).find("[data-testid='session-stopped-banner']").exists()).toBe(false);
    expect(mountHeader({ lifecycleStatus: "completed" }).find("[data-testid='session-stopped-banner']").exists()).toBe(false);
    expect(mountHeader({ lifecycleStatus: "disconnected" }).get("[data-testid='session-stopped-banner']").text()).toContain("Connection to this session was lost");
  });
});

describe("SessionDetailHeader composer state", () => {
  it("runs no timer or DOM polling while an archived session stays open", () => {
    const setIntervalSpy = vi.spyOn(globalThis, "setInterval");
    const querySpy = vi.spyOn(document, "querySelector");
    const wrapper = mountHeader({ retentionStatus: "archived", lifecycleStatus: "stopped" });

    expect(setIntervalSpy).not.toHaveBeenCalled();
    expect(querySpy).not.toHaveBeenCalledWith('[data-testid="prompt-input"]');
    wrapper.unmount();
    setIntervalSpy.mockRestore();
    querySpy.mockRestore();
  });
});

describe("SessionDetailHeader title", () => {
  it("shows a title made from coloured output without its terminal codes", () => {
    const esc = String.fromCharCode(27);
    const wrapper = mountHeader({ title: `${esc}[31mFix${esc}[0m the build` });

    expect(wrapper.text()).toContain("Fix the build");
    expect(wrapper.text()).not.toContain("[31m");
    expect(wrapper.text()).not.toContain(esc);
  });
});
