import { flushPromises, mount } from "@vue/test-utils";
import { createPinia, setActivePinia } from "pinia";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { shallowRef } from "vue";
import HarnessUpdatesGroup from "@/components/settings/HarnessUpdatesGroup.vue";

const { harnesses, refresh, refreshAll, putMock } = vi.hoisted(() => ({
  putMock: vi.fn(),
  harnesses: { value: [] as unknown[] },
  refresh: vi.fn(),
  refreshAll: vi.fn(),
}));

vi.mock("@/api/client", () => ({
  api: {
    GET: vi.fn(() => Promise.resolve({ data: {}, error: undefined })),
    PUT: putMock.mockImplementation(() => Promise.resolve({ data: {}, error: undefined })),
  },
}));
vi.mock("@/composables/use-harnesses", () => ({
  refreshAllHarnesses: refreshAll,
  useHarnesses: () => ({ harnesses: shallowRef(harnesses.value), isLoading: shallowRef(false), refresh }),
}));
vi.mock("@/components/settings/HarnessUpdateStrip.vue", () => ({
  default: { props: ["harness"], template: "<div data-testid='strip-stub'>{{ harness.type }}</div>" },
}));

describe("Updates & about › Harnesses", () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    vi.clearAllMocks();
    harnesses.value = [
      { type: "opencode", displayName: "OpenCode", available: true, userEnabled: true, version: "1.18.20" },
      { type: "pi", displayName: "Pi", available: false, userEnabled: true, version: null },
      { type: "claude-code", displayName: "Claude Code", available: true, userEnabled: false, version: "2.1.0" },
    ];
  });

  it("lists each harness with its version, and the update only for one that is turned on", async () => {
    const wrapper = mount(HarnessUpdatesGroup);
    await flushPromises();

    expect(wrapper.get("[data-setting-row='harness-version-opencode']").text()).toContain("1.18.20");
    expect(wrapper.get("[data-setting-row='harness-version-pi']").text()).toContain("Not installed");
    const stripped = wrapper.findAll("[data-testid='strip-stub']").map((strip) => strip.text());
    expect(stripped).toEqual(["opencode", "pi"]);
  });

  it("keeps the Check for updates switch and Check again", async () => {
    const wrapper = mount(HarnessUpdatesGroup);
    await flushPromises();

    const toggle = wrapper.get("[data-testid='harnesses-update-checks']");
    expect(toggle.attributes("aria-label")).toBe("Check for updates");
    await toggle.trigger("click");
    await flushPromises();
    expect(putMock).toHaveBeenCalledWith("/api/preferences/{key}", { params: { path: { key: "harnessUpdates.check" } }, body: { value: "false" } });

    await wrapper.get("[data-testid='harnesses-check-again']").trigger("click");
    expect(refresh).toHaveBeenCalled();
  });

  it("offers Update harnesses too, off, and saves the choice on this machine", async () => {
    const wrapper = mount(HarnessUpdatesGroup);
    await flushPromises();

    const row = wrapper.get("[data-setting-row='harness-self-update']");
    expect(row.text()).toContain("Follows this machine's rule");
    const toggle = wrapper.get("[data-testid='harness-self-update-switch']");
    expect(toggle.attributes("aria-checked")).toBe("false");

    await toggle.trigger("click");
    await flushPromises();
    expect(putMock).toHaveBeenCalledWith("/api/preferences/{key}", { params: { path: { key: "harnessUpdates.auto" } }, body: { value: "true" } });
    expect(toggle.attributes("aria-checked")).toBe("true");
  });

  it("can't be turned on while Check for updates is off", async () => {
    const wrapper = mount(HarnessUpdatesGroup);
    await flushPromises();
    await wrapper.get("[data-testid='harnesses-update-checks']").trigger("click");
    await flushPromises();

    expect(wrapper.get("[data-setting-row='harness-self-update']").text()).toContain("Needs Check for updates on.");
    expect(wrapper.get("[data-testid='harness-self-update-switch']").attributes("disabled")).toBeDefined();
  });

  it("says in the harness's row that it updated by itself, and when", async () => {
    harnesses.value = [
      {
        type: "claude-code", displayName: "Claude Code", available: true, userEnabled: true, version: "2.1.354",
        update: { updateAvailable: false, lastUpdate: { from: "2.1.353", to: "2.1.354", at: new Date(Date.now() - 3 * 3_600_000).toISOString() } },
      },
      { type: "opencode2", displayName: "OpenCode 2", available: true, userEnabled: true, version: "2.6.6", update: { updateAvailable: false } },
    ];
    const wrapper = mount(HarnessUpdatesGroup);
    await flushPromises();

    expect(wrapper.get("[data-testid='harness-last-update-claude-code']").text().replace(/\s+/g, " ")).toBe("Updated 2.1.353 → 2.1.354 · 3 hours ago");
    expect(wrapper.find("[data-testid='harness-last-update-opencode2']").exists()).toBe(false);
  });
});
