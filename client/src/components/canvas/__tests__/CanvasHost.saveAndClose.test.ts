import { flushPromises, mount } from "@vue/test-utils";
import { createPinia, setActivePinia } from "pinia";
import { computed, ref, type DefineComponent } from "vue";
import { beforeEach, describe, expect, it, vi } from "vitest";
import CanvasHostComponent from "@/components/canvas/CanvasHost.vue";
import type { FileDiffItem } from "@/api/client";
import { useCanvasesStore } from "@/stores/canvases";
import { useFileBuffersStore } from "@/stores/file-buffers";

const CanvasHost = CanvasHostComponent as unknown as DefineComponent<{ sessionId: string }>;

const stub = vi.hoisted(() => async (name: string) => {
  const { defineComponent, h } = await import("vue");
  return { default: defineComponent({ name, setup: () => () => h("div", name) }) };
});
vi.mock("@/components/canvas/ChangesCanvas.vue", () => stub("ChangesCanvas"));
vi.mock("@/components/canvas/BrowserCanvas.vue", () => stub("BrowserCanvas"));
vi.mock("@/components/canvas/FilesCanvas.vue", () => stub("FilesCanvas"));
vi.mock("@/components/canvas/VisualCanvas.vue", () => stub("VisualCanvas"));
vi.mock("@/components/session-context/SessionContextCanvas.vue", () => stub("SessionContextCanvas"));
vi.mock("@/components/canvas/FileCanvas.vue", () => stub("FileCanvas"));

const { saveBufferMock } = vi.hoisted(() => ({ saveBufferMock: vi.fn() }));
vi.mock("@/lib/code-editor/buffers", () => ({ saveBuffer: saveBufferMock }));

const sharedDiffs = {
  diffs: ref<FileDiffItem[]>([]),
  byFile: computed((): ReadonlyMap<string, FileDiffItem> => new Map()),
};

// Unlike CanvasHost.test.ts, this uses the real UnsavedFileDialog: the click on its
// "Save and close" button also closes the dialog, and the save must still happen.
describe("CanvasHost: Save and close in the real dialog", () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    localStorage.clear();
    saveBufferMock.mockReset();
  });

  it("saves the file, then closes the tab", async () => {
    saveBufferMock.mockResolvedValue({ kind: "saved" });
    const wrapper = mount(CanvasHost, {
      props: { sessionId: "s1" },
      global: { provide: { sharedDiffs }, stubs: { teleport: false } },
      attachTo: document.body,
    });
    useCanvasesStore().openFile("s1", "src/app.ts", { keep: true });
    const buffers = useFileBuffersStore();
    buffers.ensure("s1", "src/app.ts");
    buffers.patch("s1", "src/app.ts", { dirty: true });
    await flushPromises();

    await wrapper.get('[data-testid="file-tab-src/app.ts"] .canvas-tab__close').trigger("click");
    await flushPromises();
    const find = () => document.body.querySelector<HTMLButtonElement>('[data-testid="unsaved-save"]');
    await vi.waitFor(() => expect(find()).not.toBeNull());
    const save = find();
    save!.click();
    await flushPromises();

    expect(saveBufferMock).toHaveBeenCalledTimes(1);
    expect(wrapper.find('[data-testid="file-tab-src/app.ts"]').exists()).toBe(false);
    wrapper.unmount();
  });
});
