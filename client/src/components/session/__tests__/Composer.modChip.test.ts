import { mount } from "@vue/test-utils";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import ModStatusChip from "@/components/mods/ModStatusChip.vue";
import { statusChips } from "@/lib/mods/points";

const tree = { type: "Text", props: {}, children: ["build ok"] } as never;
const author = (draft = false) => [{ name: "ci-mod", draft }] as never;

// The chip's own behaviour (it moved from the status bar to the composer's under-row, same contribution point).
describe("ModStatusChip", () => {
  beforeEach(() => statusChips.clear());
  afterEach(() => statusChips.clear());

  it("draws nothing for another session, a null tree or an invalid one", () => {
    statusChips.contribute("t", [{ sessionId: "other", tree, mods: author() }]);
    expect(mount(ModStatusChip, { props: { sessionId: "s1" } }).find("[data-testid=mod-status-chip]").exists()).toBe(false);
    statusChips.contribute("t", [{ sessionId: "s1", tree: null, mods: author() }]);
    expect(mount(ModStatusChip, { props: { sessionId: "s1" } }).find("[data-testid=mod-status-chip]").exists()).toBe(false);
    statusChips.contribute("t", [{ sessionId: "s1", tree: { type: "Nope" } as never, mods: author() }]);
    expect(mount(ModStatusChip, { props: { sessionId: "s1" } }).find("[data-testid=mod-status-chip]").exists()).toBe(false);
  });

  it("draws the mod's tree, marks a draft, and sends actions as desktop", async () => {
    const onAction = vi.fn();
    statusChips.contribute("t", [{
      sessionId: "s1",
      tree: { type: "Button", props: { key: "go", label: "Go" }, handles: { onPress: "h1" } } as never,
      mods: author(true),
      onAction,
    }]);
    const wrapper = mount(ModStatusChip, { props: { sessionId: "s1" } });
    expect(wrapper.find("[data-testid=mod-draft-mark]").exists()).toBe(true);
    await wrapper.get("[data-testid=mod-status-chip] button").trigger("click");
    expect(onAction.mock.calls[0]).toEqual([{ handle: "h1", kind: "press" }, "desktop"]);
  });
});
