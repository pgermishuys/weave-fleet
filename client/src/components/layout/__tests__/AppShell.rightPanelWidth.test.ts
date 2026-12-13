import { flushPromises, mount } from "@vue/test-utils";
import { createPinia, setActivePinia } from "pinia";
import { computed, defineComponent, h, ref } from "vue";
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest";
import { useCanvasesStore } from "@/stores/canvases";
import { useSidebarStore } from "@/stores/sidebar";

/**
 * layout-gutter and changes-review-mode (canvas-engine piece S0-B): how AppShell sizes the right panel beside the
 * conversation. AppShell is mounted with everything around it stubbed; the panel stub shows the width it was given.
 */

const { sheetWidth, pathname } = vi.hoisted(() => ({ sheetWidth: { value: 0 } as { value: number }, pathname: { value: "/sessions/s1" } }));

vi.mock("@tanstack/vue-router", async () => {
  const { computed: c } = await import("vue");
  return {
    useLocation: ({ select }: { select: (l: { pathname: string }) => unknown }) => c(() => select({ pathname: pathname.value })),
    useParams: ({ select }: { select: (p: Record<string, string>) => unknown }) => c(() => select({ id: "s1" })),
  };
});
vi.mock("@vueuse/core", async (original) => {
  const { ref: r } = await import("vue");
  return { ...(await original<Record<string, unknown>>()), useElementSize: () => ({ width: r(sheetWidth.value), height: r(0) }) };
});

const passthrough = (name: string) => ({ default: defineComponent({ name, setup: (_, { slots }) => () => h("div", { class: `stub-${name}` }, slots.default?.()) }) });
vi.mock("@/components/CommandPalette.vue", () => passthrough("CommandPalette"));
vi.mock("@/components/canvas/GoToFileDialog.vue", () => passthrough("GoToFileDialog"));
vi.mock("@/components/report/ProblemReportDialog.vue", () => passthrough("ProblemReportDialog"));
vi.mock("@/components/onboarding/FirstRunFleet.vue", () => passthrough("FirstRunFleet"));
vi.mock("@/components/board/BoardRightPanel.vue", () => passthrough("BoardRightPanel"));
vi.mock("@/components/layout/CenterContent.vue", () => passthrough("CenterContent"));
vi.mock("@/components/layout/ContextPanel.vue", () => passthrough("ContextPanel"));
vi.mock("@/components/layout/IconRail.vue", () => passthrough("IconRail"));
vi.mock("@/components/sessions/ArchiveUndoToast.vue", () => passthrough("ArchiveUndoToast"));
vi.mock("@/components/notices/NoticeCard.vue", () => passthrough("NoticeCard"));
vi.mock("@/components/mods/ModsSafeModeBanner.vue", () => passthrough("ModsSafeModeBanner"));
vi.mock("@/components/layout/MachineScope.vue", () => passthrough("MachineScope"));
vi.mock("@/components/ui/sheet", () => ({ Sheet: passthrough("Sheet").default, SheetContent: passthrough("SheetContent").default, SheetTitle: passthrough("SheetTitle").default }));
vi.mock("@/components/sessions/SessionsV2RightPanel.vue", () => ({
  default: defineComponent({
    name: "SessionsV2RightPanel",
    props: { width: Number, sessionId: String, inSheet: Boolean },
    setup: (props) => () => h("aside", { class: "stub-panel", "data-width": String(props.width) }),
  }),
}));

vi.mock("@/composables/use-context-panel", () => ({ useContextPanel: () => ({ panel: ref(null) }), useStaleRailRedirect: vi.fn() }));
vi.mock("@/composables/use-sidebar-mobile", () => ({
  useSidebarMobile: () => ({ isMobileNav: ref(false), mobileDrawerOpen: ref(false), openDrawer: vi.fn(), closeDrawer: vi.fn() }),
}));
vi.mock("@/composables/use-board-feature", () => ({ useBoardFeature: () => ({ isBoardFeatureEnabled: ref(false) }) }));
vi.mock("@/composables/use-foldable-screen", () => ({ useFoldableScreen: () => computed(() => ({ foldWidth: 0, isFolded: false })) }));
vi.mock("@/composables/use-close-drawer-on-pick", () => ({ useCloseDrawerOnPick: vi.fn() }));
vi.mock("@/stores/mods-runtime", () => ({ useModsRuntimeStore: () => ({ listen: vi.fn() }) }));
vi.mock("@/stores/machines", () => ({
  useMachinesStore: () => ({ sessionTarget: () => ({ key: "home", isLive: true, connection: null }), setCurrent: vi.fn() }),
}));
vi.mock("@/lib/machine-target", () => ({ liveTarget: () => ({ key: "home", isLive: true, connection: null }) }));
// Everything AppShell starts for the whole app is beside the point here.
vi.mock("@/composables/use-commands", () => ({ useCommands: vi.fn() }));
vi.mock("@/composables/use-weave-socket", () => ({ useWeaveSocket: vi.fn() }));
vi.mock("@/composables/use-session-activity-updates", () => ({ useSessionActivityUpdates: vi.fn() }));
vi.mock("@/composables/use-session-notifications", () => ({ useSessionNotifications: vi.fn() }));
vi.mock("@/composables/use-desk-presence", () => ({ useDeskPresence: vi.fn() }));
vi.mock("@/composables/use-session-progress-updates", () => ({ useSessionProgressUpdates: vi.fn() }));
vi.mock("@/composables/use-session-branch-updates", () => ({ useSessionBranchUpdates: vi.fn() }));
vi.mock("@/composables/use-session-terminal-updates", () => ({ useSessionTerminalUpdates: vi.fn() }));
vi.mock("@/composables/use-session-checkout-updates", () => ({ useSessionCheckoutUpdates: vi.fn() }));
vi.mock("@/composables/use-session-token-updates", () => ({ useSessionTokenUpdates: vi.fn() }));
vi.mock("@/composables/use-smart-link-updates", () => ({ useSmartLinkUpdates: vi.fn() }));
vi.mock("@/composables/use-memory-notices", () => ({ useMemoryNotices: vi.fn() }));
vi.mock("@/composables/use-dream-notices", () => ({ useDreamNotices: vi.fn() }));
vi.mock("@/composables/use-update-notices", () => ({ useUpdateNotices: vi.fn() }));
vi.mock("@/composables/use-restart-notice", () => ({ useRestartNotice: vi.fn() }));
vi.mock("@/composables/use-fleet-update-notices", () => ({ useFleetUpdateNotices: vi.fn() }));
vi.mock("@/composables/use-join-prompt", () => ({ useJoinPrompt: vi.fn() }));
vi.mock("@/composables/use-stale-window-notice", () => ({ useStaleWindowNotice: vi.fn() }));
vi.mock("@/composables/use-visual-viewport", () => ({ useVisualViewport: vi.fn() }));
vi.mock("@/composables/use-keyboard-scroll", () => ({ useKeyboardScroll: vi.fn() }));

const SHEET = 1400;
const MAIN = 1600;

async function mountShell() {
  const { default: AppShell } = await import("@/components/layout/AppShell.vue");
  const wrapper = mount(AppShell, { attachTo: document.body });
  await flushPromises();
  return wrapper;
}

const width = (wrapper: Awaited<ReturnType<typeof mountShell>>) => Number(wrapper.get(".stub-panel").attributes("data-width"));

function drag(wrapper: Awaited<ReturnType<typeof mountShell>>, from: number, to: number) {
  return (async () => {
    wrapper.get(".workspace-sheet .resize-gutter").element.dispatchEvent(new MouseEvent("pointerdown", { clientX: from, bubbles: true, cancelable: true }));
    await flushPromises();
    document.dispatchEvent(new MouseEvent("pointermove", { clientX: to }));
    await flushPromises();
    document.dispatchEvent(new MouseEvent("pointerup", { clientX: to }));
    await flushPromises();
  })();
}

describe("AppShell's right panel width (characterisation)", () => {
  // AppShell's whole module graph is imported once, here, with its own generous timeout. Importing it inside the first
  // test's 5 s body timed out on a busy machine; resetting modules before every test re-paid that cost each time.
  beforeAll(async () => {
    await import("@/components/layout/AppShell.vue");
  }, 120_000);
  beforeEach(() => {
    setActivePinia(createPinia());
    localStorage.clear();
    sheetWidth.value = SHEET;
    pathname.value = "/sessions/s1";
    vi.spyOn(Element.prototype, "getBoundingClientRect").mockImplementation(function (this: Element) {
      return { width: this.classList.contains("main") ? MAIN : 0, height: 0, top: 0, left: 0, right: 0, bottom: 0, x: 0, y: 0, toJSON: () => ({}) };
    });
  });
  afterEach(() => {
    vi.restoreAllMocks();
    document.body.innerHTML = "";
  });

  it("layout-gutter: the panel starts 360 wide, beside a gutter between it and the conversation", async () => {
    const wrapper = await mountShell();
    expect(width(wrapper)).toBe(360);
    expect(wrapper.findAll(".workspace-sheet .resize-gutter")).toHaveLength(1);
    wrapper.unmount();
  });

  it("layout-gutter: dragging the gutter left widens the panel by the distance dragged", async () => {
    const wrapper = await mountShell();
    await drag(wrapper, 1000, 900);
    expect(width(wrapper)).toBe(460);
    wrapper.unmount();
  });

  it("layout-gutter: the panel can't be dragged narrower than 280", async () => {
    const wrapper = await mountShell();
    await drag(wrapper, 1000, 1400);
    expect(width(wrapper)).toBe(280);
    wrapper.unmount();
  });

  it("layout-gutter: the panel can't be dragged wider than half the window", async () => {
    const wrapper = await mountShell();
    await drag(wrapper, 1000, 0);
    expect(width(wrapper)).toBe(MAIN * 0.5);
    wrapper.unmount();
  });

  it("layout-gutter: no gutter while the panel is collapsed", async () => {
    const wrapper = await mountShell();
    useSidebarStore().setRightPanelCollapsed(true);
    await flushPromises();
    expect(wrapper.find(".workspace-sheet .resize-gutter").exists()).toBe(false);
    wrapper.unmount();
  });

  it("changes-review-mode: opening Changes for review gives the panel about 60% of the room beside the conversation", async () => {
    const wrapper = await mountShell();
    expect(width(wrapper)).toBe(360);

    useCanvasesStore().openChanges("s1", "src/a.ts");
    await flushPromises();

    expect(width(wrapper)).toBe(Math.round(SHEET * 0.6));
    wrapper.unmount();
  });

  it("changes-review-mode: the review width never leaves the conversation less than 480", async () => {
    sheetWidth.value = 900;
    const wrapper = await mountShell();

    useCanvasesStore().openChanges("s1");
    await flushPromises();

    expect(width(wrapper)).toBe(900 - 480);
    wrapper.unmount();
  });

  it("changes-review-mode: dragging the gutter once wins over the review width, starting from the width on screen", async () => {
    const wrapper = await mountShell();
    useCanvasesStore().openChanges("s1");
    await flushPromises();
    expect(width(wrapper)).toBe(840);

    await drag(wrapper, 1000, 1100);
    expect(width(wrapper)).toBe(740);

    // Reopening Changes for review doesn't take the width back.
    useCanvasesStore().openChanges("s1", "src/b.ts");
    await flushPromises();
    expect(width(wrapper)).toBe(740);
    wrapper.unmount();
  });
});
