import { flushPromises, mount } from "@vue/test-utils";
import { createPinia, setActivePinia } from "pinia";
import { computed, defineComponent, h, ref, type DefineComponent } from "vue";
import { beforeEach, describe, expect, it, vi } from "vitest";
import CanvasHostComponent from "@/components/canvas/CanvasHost.vue";
import type { FileDiffItem } from "@/api/client";
import type { VisualPayload } from "@/lib/visual-payload";
import { useCanvasesStore } from "@/stores/canvases";

/**
 * Characterises the panel host's tab strip as it is today (canvas-engine piece S0-B): Home / End / Delete, bodies
 * kept alive up to eight, the active tab scrolled into view, and the edge fades. Behaviour only.
 */

const CanvasHost = CanvasHostComponent as unknown as DefineComponent<{ sessionId: string }>;

const { setups } = vi.hoisted(() => ({ setups: new Map<string, number>() }));

function stub(name: string) {
  return {
    default: defineComponent({
      name,
      props: { sessionId: String, payload: { type: null, required: false, default: undefined } },
      setup(props) {
        const title = (props.payload as VisualPayload | undefined)?.title ?? name;
        setups.set(title, (setups.get(title) ?? 0) + 1);
        return () => h("div", { class: `stub-${name}` }, title);
      },
    }),
  };
}

vi.mock("@/components/canvas/ChangesCanvas.vue", () => stub("ChangesCanvas"));
vi.mock("@/components/canvas/FilesCanvas.vue", () => stub("FilesCanvas"));
vi.mock("@/components/canvas/VisualCanvas.vue", () => stub("VisualCanvas"));
vi.mock("@/components/session-context/SessionContextCanvas.vue", () => stub("SessionContextCanvas"));
vi.mock("@/composables/use-server-canvases", () => ({ closeServerCanvas: vi.fn() }));

const sharedDiffs = {
  diffs: ref<FileDiffItem[]>([]),
  byFile: computed((): ReadonlyMap<string, FileDiffItem> => new Map()),
};

function visual(n: number): VisualPayload {
  return { $type: "markdown", title: `Doc ${n}`, content: `# ${n}` };
}

function mountHost() {
  return mount(CanvasHost, { props: { sessionId: "s1" }, global: { provide: { sharedDiffs } }, attachTo: document.body });
}

function labels(wrapper: ReturnType<typeof mountHost>): string[] {
  return wrapper.findAll('[role="tab"]').map((tab) => tab.find(".canvas-tab__label").text());
}

function selected(wrapper: ReturnType<typeof mountHost>): string {
  return wrapper.get('[role="tab"][aria-selected="true"] .canvas-tab__label').text();
}

describe("CanvasHost tab strip (characterisation)", () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    localStorage.clear();
    setups.clear();
    sharedDiffs.diffs.value = [];
  });

  describe("host-keys: Home, End, Delete", () => {
    async function withDocs() {
      const wrapper = mountHost();
      const store = useCanvasesStore();
      await flushPromises();
      store.openVisual("s1", visual(1));
      store.openVisual("s1", visual(2));
      await flushPromises();
      return { wrapper, store };
    }

    it("host-keys: Home activates the first tab and moves focus to it", async () => {
      const { wrapper } = await withDocs();
      expect(selected(wrapper)).toBe("Doc 2");

      await wrapper.get('[role="tab"][aria-selected="true"]').trigger("keydown", { key: "Home" });
      await flushPromises();

      expect(selected(wrapper)).toBe("Changes");
      expect(document.activeElement?.id).toBe("tab-changes");
      wrapper.unmount();
    });

    it("host-keys: End activates the last tab and moves focus to it", async () => {
      const { wrapper } = await withDocs();
      await wrapper.get("#tab-changes").trigger("click");

      await wrapper.get("#tab-changes").trigger("keydown", { key: "End" });
      await flushPromises();

      expect(selected(wrapper)).toBe("Doc 2");
      expect((document.activeElement as HTMLElement).getAttribute("aria-selected")).toBe("true");
      wrapper.unmount();
    });

    it("host-keys: Delete closes the active tab, the left neighbour takes over and keeps focus", async () => {
      const { wrapper } = await withDocs();
      expect(labels(wrapper)).toEqual(["Changes", "Files", "Doc 1", "Doc 2"]);

      await wrapper.get('[role="tab"][aria-selected="true"]').trigger("keydown", { key: "Delete" });
      await flushPromises();

      expect(labels(wrapper)).toEqual(["Changes", "Files", "Doc 1"]);
      expect(selected(wrapper)).toBe("Doc 1");
      expect((document.activeElement as HTMLElement).getAttribute("aria-selected")).toBe("true");
      wrapper.unmount();
    });

    it("host-keys: Delete does nothing on Changes, which can't be closed", async () => {
      const { wrapper } = await withDocs();
      await wrapper.get("#tab-changes").trigger("click");

      await wrapper.get("#tab-changes").trigger("keydown", { key: "Delete" });
      await flushPromises();

      expect(labels(wrapper)).toEqual(["Changes", "Files", "Doc 1", "Doc 2"]);
      expect(selected(wrapper)).toBe("Changes");
      wrapper.unmount();
    });
  });

  describe("host-keepalive: bodies stay alive up to 8", () => {
    it("host-keepalive: going back to a tab among the last eight keeps its body, an older one is built again", async () => {
      const wrapper = mountHost();
      const store = useCanvasesStore();
      await flushPromises();
      for (let n = 1; n <= 9; n++) {
        store.openVisual("s1", visual(n));
        await flushPromises();
      }
      for (let n = 1; n <= 9; n++) expect(setups.get(`Doc ${n}`)).toBe(1);

      // Doc 5 is among the eight kept: switching to it builds nothing.
      store.activate("s1", store.sessionCanvases("s1").canvases.find((c) => c.payload?.title === "Doc 5")!.id);
      await flushPromises();
      expect(selected(wrapper)).toBe("Doc 5");
      expect(setups.get("Doc 5")).toBe(1);

      // Doc 1 fell out of the eight: showing it again builds its body again.
      store.activate("s1", store.sessionCanvases("s1").canvases.find((c) => c.payload?.title === "Doc 1")!.id);
      await flushPromises();
      expect(selected(wrapper)).toBe("Doc 1");
      expect(setups.get("Doc 1")).toBe(2);
      wrapper.unmount();
    });
  });

  describe("host-strip-ux", () => {
    it("host-strip-ux: the active tab is scrolled into view, also when the agent opens a new one", async () => {
      const scrolled: string[] = [];
      const original = Element.prototype.scrollIntoView;
      Element.prototype.scrollIntoView = function (this: Element, options?: boolean | ScrollIntoViewOptions) {
        scrolled.push(`${this.id}:${JSON.stringify(options)}`);
      };
      try {
        const wrapper = mountHost();
        const store = useCanvasesStore();
        await flushPromises();
        expect(scrolled.at(-1)).toBe(`tab-changes:${JSON.stringify({ block: "nearest", inline: "nearest" })}`);

        store.openVisual("s1", visual(1));
        await flushPromises();

        expect(scrolled.at(-1)).toContain("tab-visual");
        expect(scrolled.at(-1)).toContain('"inline":"nearest"');
        wrapper.unmount();
      } finally {
        Element.prototype.scrollIntoView = original;
      }
    });

    it("host-strip-ux: the fade classes follow the strip's scroll position", async () => {
      const wrapper = mountHost();
      await flushPromises();
      const strip = wrapper.get('[role="tablist"]');
      const geometry = { scrollLeft: 0, clientWidth: 200, scrollWidth: 500 };
      for (const key of Object.keys(geometry) as Array<keyof typeof geometry>) {
        Object.defineProperty(strip.element, key, { configurable: true, get: () => geometry[key] });
      }

      await strip.trigger("scroll");
      expect(strip.classes()).toContain("canvas-tabs--fade-end");
      expect(strip.classes()).not.toContain("canvas-tabs--fade-start");

      geometry.scrollLeft = 150;
      await strip.trigger("scroll");
      expect(strip.classes()).toContain("canvas-tabs--fade-start");
      expect(strip.classes()).toContain("canvas-tabs--fade-end");

      geometry.scrollLeft = 300;
      await strip.trigger("scroll");
      expect(strip.classes()).toContain("canvas-tabs--fade-start");
      expect(strip.classes()).not.toContain("canvas-tabs--fade-end");

      geometry.clientWidth = 600;
      geometry.scrollLeft = 0;
      await strip.trigger("scroll");
      expect(strip.classes()).not.toContain("canvas-tabs--fade-start");
      expect(strip.classes()).not.toContain("canvas-tabs--fade-end");
      wrapper.unmount();
    });

    it("host-strip-ux: a new tab enters with a class that comes off again", async () => {
      vi.useFakeTimers();
      try {
        const wrapper = mountHost();
        const store = useCanvasesStore();
        await flushPromises();
        store.openVisual("s1", visual(1));
        await flushPromises();
        const tab = () => wrapper.findAll('[role="tab"]').at(-1)!;
        expect(tab().classes()).toContain("canvas-tab--entering");

        vi.advanceTimersByTime(400);
        await flushPromises();
        expect(tab().classes()).not.toContain("canvas-tab--entering");
        wrapper.unmount();
      } finally {
        vi.useRealTimers();
      }
    });
  });
});
