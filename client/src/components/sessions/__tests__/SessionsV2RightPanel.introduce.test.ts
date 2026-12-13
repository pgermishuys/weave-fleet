import { flushPromises, mount } from "@vue/test-utils";
import { createPinia, setActivePinia } from "pinia";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { defineComponent, h, ref } from "vue";
import SessionsV2RightPanel from "@/components/sessions/SessionsV2RightPanel.vue";
import { provideSessionDiffsContext } from "@/composables/use-session-diffs-context";
import type { UseDiffsResult } from "@/composables/use-diffs";
import { useCanvasesStore } from "@/stores/canvases";

/**
 * host-introduce (canvas-engine piece S0-B): the panel adds Progress the first time the session has a todo list or a
 * plan, and Agents the first time something is running or waiting; each goes first in the strip, without taking focus,
 * and stays closed once the user closed it.
 */

const progress = ref<{ total: number; done: number } | null>(null);
const activeCount = ref(0);

vi.mock("@/composables/use-diffs", () => ({ useDiffs: () => ({}) }));
vi.mock("@/composables/use-session-progress", () => ({ useSessionProgress: () => ({ progress }) }));
vi.mock("@/composables/use-session-lineage", () => ({ useSessionLineage: () => ({ activeCount }) }));
vi.mock("@/composables/use-server-canvases", () => ({ useServerCanvases: vi.fn() }));
vi.mock("@/composables/use-file-live-updates", () => ({ useFileLiveUpdates: vi.fn() }));
vi.mock("@/composables/use-send-prompt", () => ({ useSendPrompt: () => ({ sendPrompt: vi.fn() }) }));
vi.mock("@/composables/use-draft-state", () => ({ useDraftState: () => ({ draft: {}, setText: vi.fn() }) }));
vi.mock("@/stores/smart-links", () => ({ useSmartLinksStore: () => ({ ensureLoaded: vi.fn(), visibleLinks: () => [] }) }));

function fakeDiffs(): UseDiffsResult {
  return {
    diffs: ref([]), byFile: ref(new Map()), available: ref(true), base: ref(null), isLoading: ref(false), hasLoaded: ref(true),
    isStale: ref(false), error: ref(undefined), fetchDiffs: vi.fn(async () => {}), markStale: vi.fn(),
  } as unknown as UseDiffsResult;
}

function mountPanel() {
  const Parent = defineComponent({
    setup() {
      provideSessionDiffsContext(fakeDiffs());
      return () => h(SessionsV2RightPanel, { sessionId: "s1" });
    },
  });
  return mount(Parent, { global: { stubs: { CanvasHost: true, SessionMetadataHeader: true, AnnotationPopover: true } } });
}

const ids = () => useCanvasesStore().sessionCanvases("s1").canvases.map((canvas) => canvas.id);

describe("SessionsV2RightPanel introduces Progress and Agents (characterisation)", () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    localStorage.clear();
    progress.value = null;
    activeCount.value = 0;
  });

  it("host-introduce: a session with no todos and no running agents has just Changes and Files", async () => {
    const wrapper = mountPanel();
    await flushPromises();
    expect(ids()).toEqual(["changes", "files"]);
    wrapper.unmount();
  });

  it("host-introduce: Progress is added as the first tab, without focus, when the session gets a todo list", async () => {
    const wrapper = mountPanel();
    await flushPromises();

    progress.value = { total: 3, done: 1 };
    await flushPromises();

    expect(ids()).toEqual(["progress", "changes", "files"]);
    expect(useCanvasesStore().sessionCanvases("s1").activeId).toBe("changes");
    wrapper.unmount();
  });

  it("host-introduce: Agents is added as the first tab, without focus, when an agent is running or waiting", async () => {
    const wrapper = mountPanel();
    await flushPromises();

    activeCount.value = 2;
    await flushPromises();

    expect(ids()).toEqual(["agents", "changes", "files"]);
    expect(useCanvasesStore().sessionCanvases("s1").activeId).toBe("changes");
    wrapper.unmount();
  });

  it("host-introduce: a session that already has todos when the panel opens gets Progress at once", async () => {
    progress.value = { total: 2, done: 0 };
    const wrapper = mountPanel();
    await flushPromises();
    expect(ids()).toEqual(["progress", "changes", "files"]);
    wrapper.unmount();
  });

  it("host-introduce: a Progress tab the user closed stays closed when the todo list changes", async () => {
    const wrapper = mountPanel();
    await flushPromises();
    progress.value = { total: 3, done: 1 };
    await flushPromises();
    useCanvasesStore().close("s1", "progress");

    progress.value = { total: 0, done: 0 };
    await flushPromises();
    progress.value = { total: 4, done: 2 };
    await flushPromises();

    expect(ids()).toEqual(["changes", "files"]);
    wrapper.unmount();
  });

  it("host-introduce: an Agents tab the user closed stays closed when agents run again", async () => {
    const wrapper = mountPanel();
    await flushPromises();
    activeCount.value = 1;
    await flushPromises();
    useCanvasesStore().close("s1", "agents");

    activeCount.value = 0;
    await flushPromises();
    activeCount.value = 3;
    await flushPromises();

    expect(ids()).toEqual(["changes", "files"]);
    wrapper.unmount();
  });
});
