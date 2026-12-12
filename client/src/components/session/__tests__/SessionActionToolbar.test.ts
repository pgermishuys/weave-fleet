import { mount } from "@vue/test-utils";
import { describe, expect, it, vi } from "vitest";
import { shallowRef } from "vue";
import { useTagRequest } from "@/composables/use-tag-request";
import SessionActionToolbar from "@/components/session/SessionActionToolbar.vue";

// The ⋯ menu's items render in a portal once it opens; the stubs render them inline.
const menuStubs = {
  DropdownMenu: { template: "<div><slot /></div>" },
  DropdownMenuTrigger: { template: "<div><slot /></div>" },
  DropdownMenuContent: { template: "<div data-testid=\"more-menu\"><slot /></div>" },
  DropdownMenuItem: {
    props: ["disabled", "variant"],
    emits: ["select"],
    template: "<button type=\"button\" :disabled=\"disabled\" @click=\"$emit('select', $event)\"><slot /></button>",
  },
  DropdownMenuSeparator: { template: "<hr>" },
  DropdownMenuShortcut: { template: "<span><slot /></span>" },
  DropdownMenuSub: { template: "<div><slot /></div>" },
  DropdownMenuSubTrigger: { template: "<button type=\"button\"><slot /></button>" },
  DropdownMenuSubContent: { template: "<div><slot /></div>" },
};

const phone = shallowRef(false);
vi.mock("@/composables/use-media-query", () => ({ useIsMobileNav: () => phone }));

function mountToolbar(props: Record<string, unknown>) {
  return mount(SessionActionToolbar, {
    props: { hasSession: true, hasInstance: true, ...props },
    global: { stubs: menuStubs },
  });
}

describe("SessionActionToolbar", () => {
  it("shows_actions_enabled_by_session_capabilities", () => {
    const wrapper = mountToolbar({
      canAbort: true,
      canArchive: true,
      canFork: true,
      canDelete: true,
    });

    expect(wrapper.get("[data-testid='more-menu']").find("[data-testid='abort-button']").text()).toContain("Stop turn");
    expect(wrapper.find("[data-testid='session-fork-action']").exists()).toBe(true);
    expect(wrapper.find("[data-testid='session-archive-banner-button']").exists()).toBe(true);
    expect(wrapper.find("[data-testid='session-delete-button']").exists()).toBe(true);
    expect(wrapper.find("[data-testid='session-restore-action']").exists()).toBe(false);
  });

  it("hides_actions_disabled_by_session_capabilities", () => {
    const wrapper = mountToolbar({
      canAbort: false,
      canArchive: false,
      canFork: false,
      canDelete: false,
    });

    expect(wrapper.find("[data-testid='abort-button']").exists()).toBe(false);
    expect(wrapper.find("[data-testid='session-fork-action']").exists()).toBe(false);
    expect(wrapper.find("[data-testid='session-archive-banner-button']").exists()).toBe(false);
    expect(wrapper.find("[data-testid='session-delete-button']").exists()).toBe(false);
  });

  it("shows_fork_off_with_its_reason_when_the_harness_cant_fork", () => {
    const reason = "Claude Code can't copy a conversation, so its sessions can't be forked.";
    const wrapper = mountToolbar({ canFork: false, forkDisabledReason: reason });

    const button = wrapper.get("[data-testid='session-fork-action']");
    expect(button.attributes("disabled")).toBeDefined();
    expect(button.attributes("title")).toBe(reason);

    void button.trigger("click");
    expect(wrapper.emitted("fork")).toBeUndefined();
  });

  it("says_what_fork_does_when_it_is_on", () => {
    const wrapper = mountToolbar({ canFork: true });

    const fork = wrapper.get("[data-testid='session-fork-action']");
    expect(fork.attributes("title")).toBe("Fork: a new session with a copy of this conversation");
    expect(fork.attributes("disabled")).toBeUndefined();
  });

  it("keeps_archive_and_delete_inside_the_more_menu", () => {
    const wrapper = mountToolbar({ canArchive: true, canDelete: true });
    const menu = wrapper.get("[data-testid='more-menu']");

    expect(menu.find("[data-testid='session-archive-banner-button']").exists()).toBe(true);
    expect(menu.find("[data-testid='session-delete-button']").exists()).toBe(true);
    expect(menu.find("[data-testid='session-rename-action']").exists()).toBe(true);
  });

  it("offers_restore_for_an_archived_session", async () => {
    const wrapper = mountToolbar({ canArchive: false, canRestore: true });

    await wrapper.get("[data-testid='session-restore-action']").trigger("click");

    expect(wrapper.emitted("restore")).toHaveLength(1);
  });

  it("copies_the_folder_path_from_the_first_row_after_the_session_actions", async () => {
    const writeText = vi.fn().mockResolvedValue(undefined);
    vi.stubGlobal("navigator", { ...navigator, clipboard: { writeText } });
    try {
      const directory = "/home/sam/code/orbit-api-worktrees/fleet-session-7f3a9c21";
      const wrapper = mountToolbar({ canArchive: true, directory });
      const rows = wrapper.get("[data-testid='more-menu']").findAll("button");
      const fork = rows.findIndex((row) => row.attributes("data-testid") === "session-fork-action");

      // Fork, then the folder path, are the first rows of the menu.
      expect(rows[fork + 1].attributes("data-testid")).toBe("session-copy-directory-action");
      rows.splice(0, fork + 1);
      expect(rows[0].text()).toBe("Copy folder path");
      await rows[0].trigger("click");

      expect(writeText).toHaveBeenCalledWith(directory);
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it("has_no_copy_row_without_a_folder", () => {
    const wrapper = mountToolbar({ directory: null });

    expect(wrapper.find("[data-testid='session-copy-directory-action']").exists()).toBe(false);
  });

  it("asks_to_export_from_the_more_menu", async () => {
    const wrapper = mountToolbar({});

    await wrapper.get("[data-testid='session-export-markdown-action']").trigger("click");

    expect(wrapper.text()).toContain("Export as Markdown…");
    expect(wrapper.emitted("export")).toHaveLength(1);
  });

  it("keeps_fork_and_the_token_count_in_the_more_menu_on_a_phone", () => {
    phone.value = true;
    try {
      const wrapper = mountToolbar({ canAbort: true, canFork: true, totalTokens: 52180, totalCost: 0.5 });

      // The composer's Stop covers a phone; ⋯ has no Stop turn there.
      expect(wrapper.find("[data-testid='abort-button']").exists()).toBe(false);
      expect(wrapper.find("[data-testid='session-fork-action']").exists()).toBe(true);
      expect(wrapper.find("[data-testid='session-usage-item']").text()).toContain("52,180 tokens");
    } finally {
      phone.value = false;
    }
  });

  it("keeps_the_usage_row_phone_only_and_fork_in_the_menu_on_a_desktop", () => {
    const wrapper = mountToolbar({ canFork: true, totalTokens: 52180 });

    expect(wrapper.find("[data-testid='session-fork-action']").exists()).toBe(true);
    expect(wrapper.find("[data-testid='session-usage-item']").exists()).toBe(false);
  });

  it("stops_the_turn_from_the_first_row_of_the_more_menu", async () => {
    const wrapper = mountToolbar({ canAbort: true });
    const first = wrapper.get("[data-testid='more-menu']").findAll("button")[0];

    expect(first.attributes("data-testid")).toBe("abort-button");
    expect(first.text()).toContain("Esc");
    await first.trigger("click");
    expect(wrapper.emitted("abort")).toHaveLength(1);
  });

  it("offers Add tag… and Usage and cost in the more menu", async () => {
    const wrapper = mountToolbar({ sessionId: "session-1", totalTokens: 12500, totalCost: 0.42 });

    expect(wrapper.get("[data-testid='session-usage-action']").text()).toContain("Usage and cost");
    expect(wrapper.text()).toContain("12,500");
    await wrapper.get("[data-testid='session-add-tag-action']").trigger("click");
    expect(useTagRequest().requested.value).toBe("session-1");
    useTagRequest().clear();
  });
});
