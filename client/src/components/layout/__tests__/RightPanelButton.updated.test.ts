import { mount } from "@vue/test-utils";
import { createPinia, setActivePinia } from "pinia";
import { nextTick } from "vue";
import { beforeEach, describe, expect, it } from "vitest";
import RightPanelButton from "@/components/layout/RightPanelButton.vue";
import { useCanvasesStore } from "@/stores/canvases";
import { useSidebarStore } from "@/stores/sidebar";

/** panel-dot, updated-pulse path (canvas-engine piece S0-B): a tab that updates itself while the panel is closed. */

let pinia: ReturnType<typeof createPinia>;
const mountButton = (sessionId = "s1") => mount(RightPanelButton, { props: { sessionId }, global: { plugins: [pinia] } });
const dot = (wrapper: ReturnType<typeof mountButton>) => wrapper.find("[data-testid=right-panel-dot]").exists();

describe("RightPanelButton dot for an updated tab (characterisation)", () => {
  beforeEach(() => {
    pinia = createPinia();
    setActivePinia(pinia);
    globalThis.localStorage?.clear();
  });

  it("panel-dot: a tab of this session that updates itself while the panel is closed puts the dot on", async () => {
    useSidebarStore().setRightPanelCollapsed(true);
    const wrapper = mountButton();

    useCanvasesStore().markUpdated("files");
    await nextTick();

    expect(dot(wrapper)).toBe(true);
  });

  it("panel-dot: an update of a tab this session doesn't have doesn't", async () => {
    useSidebarStore().setRightPanelCollapsed(true);
    const wrapper = mountButton();

    useCanvasesStore().markUpdated("server:someone-elses");
    await nextTick();

    expect(dot(wrapper)).toBe(false);
  });

  it("panel-dot: no dot for an update while the panel is open", async () => {
    useSidebarStore().setRightPanelCollapsed(false);
    const wrapper = mountButton();

    useCanvasesStore().markUpdated("files");
    await nextTick();

    expect(dot(wrapper)).toBe(false);
  });

  it("panel-dot: opening the panel clears it, and so does another session", async () => {
    const sidebar = useSidebarStore();
    sidebar.setRightPanelCollapsed(true);
    const wrapper = mountButton();
    useCanvasesStore().markUpdated("files");
    await nextTick();
    expect(dot(wrapper)).toBe(true);

    await wrapper.setProps({ sessionId: "s2" });
    expect(dot(wrapper)).toBe(false);

    useCanvasesStore().markUpdated("files");
    await nextTick();
    expect(dot(wrapper)).toBe(true);
    sidebar.setRightPanelCollapsed(false);
    await nextTick();
    expect(dot(wrapper)).toBe(false);
  });
});
