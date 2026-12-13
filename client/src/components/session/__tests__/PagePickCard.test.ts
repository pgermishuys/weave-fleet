import { mount } from "@vue/test-utils";
import { createPinia, setActivePinia } from "pinia";
import { beforeEach, describe, expect, it } from "vitest";
import PagePickCard from "@/components/session/PagePickCard.vue";
import { useCanvasesStore } from "@/stores/canvases";
import { useSessionsStore } from "@/stores/sessions";

/** choice-dock (canvas-engine piece S0-B): the desktop card shown while the agent waits for a pick on a page. */

function setUp(status: string, choice: "waiting" | "answered" | null) {
  useSessionsStore().setSessions([{ session: { id: "s1" }, activityStatus: status }] as never);
  useCanvasesStore().setServerCanvases("s1", [{
    canvasId: "cv_page",
    kind: "page",
    title: "Layouts",
    version: 1,
    state: { pageId: "p1", entry: "index.html", title: "Settings layouts", choice: choice && { callId: "k1", status: choice, at: "2026-10-16T12:00:00Z" } },
  }]);
}

describe("PagePickCard (characterisation)", () => {
  beforeEach(() => setActivePinia(createPinia()));

  it("choice-dock: while the session waits on a page's pick the card names the page and offers Open page", async () => {
    const wrapper = mount(PagePickCard, { props: { sessionId: "s1" } });
    setUp("waiting_input", "waiting");
    await wrapper.vm.$nextTick();

    const card = wrapper.get("[data-testid='page-pick-card']");
    expect(card.text()).toContain("Pick on the page");
    expect(card.text()).toContain("or type a message to answer instead");
    await wrapper.get("[data-testid='page-pick-open']").trigger("click");
    expect(wrapper.emitted("open")).toEqual([["cv_page"]]);
  });

  it("choice-dock: no card when the session is busy, the pick was answered, or the page asks nothing", async () => {
    const wrapper = mount(PagePickCard, { props: { sessionId: "s1" } });
    for (const [status, choice] of [["busy", "waiting"], ["waiting_input", "answered"], ["waiting_input", null]] as const) {
      setUp(status, choice);
      await wrapper.vm.$nextTick();
      expect(wrapper.find("[data-testid='page-pick-card']").exists()).toBe(false);
    }
  });
});
