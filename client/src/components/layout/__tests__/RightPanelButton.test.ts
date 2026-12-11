import { mount } from "@vue/test-utils";
import { createPinia, setActivePinia } from "pinia";
import { nextTick } from "vue";
import { beforeEach, describe, expect, it } from "vitest";
import RightPanelButton from "@/components/layout/RightPanelButton.vue";
import { useCanvasesStore } from "@/stores/canvases";
import { useSidebarStore } from "@/stores/sidebar";

const mountButton = () => mount(RightPanelButton, { props: { sessionId: "s1" }, global: { plugins: [pinia] } });
let pinia: ReturnType<typeof createPinia>;

describe("RightPanelButton", () => {
  beforeEach(() => {
    pinia = createPinia();
    setActivePinia(pinia);
    globalThis.localStorage?.clear();
  });

  it("shows the panel when it is closed and hides it when it is open", async () => {
    const sidebar = useSidebarStore();
    sidebar.setRightPanelCollapsed(true);
    const wrapper = mountButton();
    expect(wrapper.attributes("aria-label")).toMatch(/^Show panel/);
    await wrapper.trigger("click");
    expect(sidebar.rightPanelCollapsed).toBe(false);
    await nextTick();
    expect(wrapper.attributes("aria-label")).toMatch(/^Hide panel/);
    await wrapper.trigger("click");
    expect(sidebar.rightPanelCollapsed).toBe(true);
  });

  it("opens the sheet where the panel is a sheet", async () => {
    const sidebar = useSidebarStore();
    sidebar.setRightPanelAsSheet(true);
    const wrapper = mountButton();
    expect(wrapper.attributes("aria-haspopup")).toBe("dialog");
    await wrapper.trigger("click");
    expect(sidebar.rightPanelSheetOpen).toBe(true);
  });

  it("wears a dot when the agent opens a tab while the panel is closed, and drops it when the panel opens", async () => {
    const sidebar = useSidebarStore();
    sidebar.setRightPanelCollapsed(true);
    const wrapper = mountButton();
    expect(wrapper.find("[data-testid=right-panel-dot]").exists()).toBe(false);
    useCanvasesStore().open("s1", "turns");
    await nextTick();
    expect(wrapper.find("[data-testid=right-panel-dot]").exists()).toBe(true);
    await wrapper.trigger("click");
    expect(wrapper.find("[data-testid=right-panel-dot]").exists()).toBe(false);
  });

  it("wears no dot for a tab opened while the panel is open", async () => {
    useSidebarStore().setRightPanelCollapsed(false);
    const wrapper = mountButton();
    useCanvasesStore().open("s1", "turns");
    await nextTick();
    expect(wrapper.find("[data-testid=right-panel-dot]").exists()).toBe(false);
  });
});
