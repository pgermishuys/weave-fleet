import { mount } from "@vue/test-utils";
import { createPinia, setActivePinia } from "pinia";
import { beforeEach, describe, expect, it } from "vitest";
import { defineComponent, h } from "vue";
import CanvasLauncher from "@/components/canvas/CanvasLauncher.vue";
import { useCanvasLauncher } from "@/composables/use-canvas-launcher";
import { useAppShellStore } from "@/stores/app-shell";
import { useCanvasesStore } from "@/stores/canvases";
import { useTerminalsStore } from "@/stores/terminals";

let pinia: ReturnType<typeof createPinia>;

function mountLauncher() {
  let launcher!: ReturnType<typeof useCanvasLauncher>;
  const host = defineComponent({
    setup() {
      launcher = useCanvasLauncher(() => "s1");
      return () => h(CanvasLauncher, { sessionId: "s1", launcher });
    },
  });
  return { wrapper: mount(host, { global: { plugins: [pinia] } }), launcher: () => launcher };
}

describe("CanvasLauncher", () => {
  beforeEach(() => {
    pinia = createPinia();
    setActivePinia(pinia);
    globalThis.localStorage?.clear();
  });

  it("lists the same rows as the + menu's list, in the same order", () => {
    const { wrapper, launcher } = mountLauncher();
    const labels = launcher().groups.value.flatMap((group) => group.items.map((item) => item.label));
    expect(labels).toEqual(["Context", "Progress", "Changes", "Files", "Turns", "Agents", "Browser…"]);
    for (const label of labels) expect(wrapper.text()).toContain(label);
  });

  it("lists the pages from the conversation under their own heading, and opens one", async () => {
    const store = useCanvasesStore();
    store.setKnownVisuals("s1", [{ $type: "markdown", title: "Plan page", markdown: "# hi" } as never]);
    const { wrapper } = mountLauncher();
    expect(wrapper.text()).toContain("From this conversation");
    await wrapper.findAll("button").find((b) => b.text().includes("Plan page"))!.trigger("click");
    expect(store.sessionCanvases("s1").canvases.some((c) => c.id === "visual:Plan page")).toBe(true);
  });

  it("has a Terminal row only where terminals are on, and it opens the drawer", async () => {
    const shell = useAppShellStore();
    const { wrapper } = mountLauncher();
    expect(wrapper.find("[data-testid=canvas-launcher-terminal]").exists()).toBe(false);
    shell.setConfig({ terminalEnabled: true } as never);
    await wrapper.vm.$nextTick();
    await wrapper.get("[data-testid=canvas-launcher-terminal]").trigger("click");
    expect(useTerminalsStore().isOpen("s1")).toBe(true);
  });

  it("opens Browser… through the launcher's dialog flag", async () => {
    const { wrapper, launcher } = mountLauncher();
    await wrapper.get("[data-testid=canvas-launcher-browser]").trigger("click");
    expect(launcher().browserDialogOpen.value).toBe(true);
  });
});
