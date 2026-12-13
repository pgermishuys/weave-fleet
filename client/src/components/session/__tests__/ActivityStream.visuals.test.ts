import { beforeAll, beforeEach, describe, expect, it, vi } from "vitest";
import { flushPromises, mount } from "@vue/test-utils";
import { createPinia, setActivePinia } from "pinia";
import { shallowRef } from "vue";
import type { AccumulatedMessage } from "@/lib/client-types";
import { useCanvasesStore, visualCanvasId } from "@/stores/canvases";

/**
 * visual-auto-open (canvas-engine piece S0-B): a visual the agent renders while the conversation is open opens as a
 * canvas tab; older ones are only listed (the launcher's "From this conversation"), history never opens tabs.
 */

const { stream } = vi.hoisted(() => ({ stream: { messages: null as unknown as import("vue").ShallowRef<readonly AccumulatedMessage[]> } }));

vi.mock("@/components/session/SessionInterruptedCard.vue", () => ({ default: { render: () => null } }));
vi.mock("@/api/client", () => ({ api: { GET: vi.fn() } }));
vi.mock("@/composables/use-session-stream", async () => {
  const { computed, shallowRef: ref } = await import("vue");
  return {
    useSessionStream: () => ({
      messages: computed(() => stream.messages.value),
      delegations: computed(() => []),
      runningWork: computed(() => []),
      sessionStatus: computed(() => "idle"),
      isLoading: ref(false),
      hasMore: ref(false),
      isLoadingOlder: ref(false),
      isPartial: ref(false),
      loadOlder: () => undefined,
    }),
  };
});
vi.mock("@tanstack/vue-router", () => ({ useRouter: () => ({ navigate: vi.fn() }) }));
vi.mock("@/composables/use-models", async () => {
  const { shallowRef: ref } = await import("vue");
  return { useModels: () => ({ models: ref([]) }) };
});
vi.mock("@/composables/use-send-prompt", async () => {
  const { shallowRef: ref } = await import("vue");
  return {
    useSentPrompts: () => ({ sentPrompts: ref([]) }),
    useSendPrompt: () => ({ canSend: ref(true), retryPrompt: vi.fn() }),
    reconcileSentPrompts: vi.fn(),
    clearSentPrompts: vi.fn(),
  };
});
vi.mock("@/composables/use-server-canvases", () => ({ focusServerCanvas: vi.fn() }));
vi.mock("@/composables/use-agent-browser", () => ({ useAgentBrowser: vi.fn() }));
vi.mock("@/composables/use-session-permissions", async () => {
  const { shallowRef: ref } = await import("vue");
  return { useSessionPermissions: () => ({ asks: ref([]), answer: vi.fn() }) };
});
vi.mock("@/stores/built-in-skills", () => ({ useBuiltInSkillsStore: () => ({ ensureLoaded: vi.fn(), skills: [] }) }));

function visualCall(id: string, title: string, createdAt: number): AccumulatedMessage {
  return {
    messageId: `m_${id}`,
    sessionId: "s1",
    role: "assistant",
    createdAt,
    agent: "build",
    parts: [{
      partId: `p_${id}`,
      type: "tool",
      tool: "render",
      callId: `call_${id}`,
      state: { status: "completed", input: {}, output: JSON.stringify({ $type: "markdown", title, content: `# ${title}` }) },
    }],
  } as unknown as AccumulatedMessage;
}

async function open() {
  const { default: ActivityStream } = await import("@/components/session/ActivityStream.vue");
  const wrapper = mount(ActivityStream, {
    props: { sessionId: "s1" },
    global: { stubs: { ReasoningBlock: true, WorkingIndicator: true, MessageBubble: true } },
  });
  await flushPromises();
  return wrapper;
}

const tabTitles = () => useCanvasesStore().sessionCanvases("s1").canvases.map((canvas) => canvas.payload?.title).filter(Boolean);
const known = () => useCanvasesStore().sessionCanvases("s1").knownVisuals.map((payload) => payload.title);

describe("ActivityStream opens live visuals (characterisation)", () => {
  beforeAll(async () => {
    await import("@/components/session/ActivityStream.vue");
  }, 30_000);

  beforeEach(() => {
    setActivePinia(createPinia());
    localStorage.clear();
    stream.messages = shallowRef([]);
  });

  it("visual-auto-open: a visual that arrives while the conversation is open opens as a tab and takes focus", async () => {
    const messages = shallowRef<readonly AccumulatedMessage[]>([]);
    stream.messages = messages;
    const again = await open();
    const store = useCanvasesStore();
    expect(tabTitles()).toEqual([]);

    messages.value = [visualCall("1", "Live plan", Date.now())];
    await flushPromises();

    expect(tabTitles()).toEqual(["Live plan"]);
    expect(store.sessionCanvases("s1").activeId).toBe(visualCanvasId({ $type: "markdown", title: "Live plan", content: "# Live plan" }));
    expect(known()).toEqual(["Live plan"]);
    again.unmount();
  });

  it("visual-auto-open: a visual from long before the conversation opened is only listed, not opened", async () => {
    stream.messages = shallowRef([visualCall("1", "Old plan", Date.now() - 60 * 60_000)]);
    const wrapper = await open();

    expect(tabTitles()).toEqual([]);
    expect(known()).toEqual(["Old plan"]);
    expect(useCanvasesStore().sessionCanvases("s1").activeId).toBe("changes");
    wrapper.unmount();
  });

  it("visual-auto-open: with an old and a live visual, only the live one opens, and both are listed", async () => {
    stream.messages = shallowRef([
      visualCall("1", "Old plan", Date.now() - 60 * 60_000),
      visualCall("2", "Live plan", Date.now()),
    ]);
    const wrapper = await open();

    expect(tabTitles()).toEqual(["Live plan"]);
    expect(known()).toEqual(["Old plan", "Live plan"]);
    wrapper.unmount();
  });

  it("visual-auto-open: a visual the user closed doesn't open again when the conversation re-renders", async () => {
    stream.messages = shallowRef([visualCall("1", "Live plan", Date.now())]);
    const wrapper = await open();
    const store = useCanvasesStore();
    const id = store.sessionCanvases("s1").canvases.find((canvas) => canvas.payload?.title === "Live plan")!.id;
    store.close("s1", id);

    await wrapper.setProps({ sessionId: "s1" });
    await flushPromises();

    expect(tabTitles()).toEqual([]);
    wrapper.unmount();
  });
});
