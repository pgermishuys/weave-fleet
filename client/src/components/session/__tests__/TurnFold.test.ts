import { describe, expect, it } from "vitest";
import { mount } from "@vue/test-utils";
import TurnFoldRow from "@/components/session/TurnFoldRow.vue";
import type { FoldedTurn } from "@/lib/turn-fold";

const turn: FoldedTurn = {
  id: "u1",
  summary: { durationMs: 34_000, reads: 4, edits: 2, commands: 2, other: 0, failed: 0, outcome: "done" },
};

describe("TurnFoldRow", () => {
  it("says what the turn did on one line and toggles on click", async () => {
    const w = mount(TurnFoldRow, { props: { turn, open: false } });
    expect(w.text()).toContain("Worked for 34 s");
    expect(w.text()).toContain("read 4 files · edited 2 · ran 2 commands");
    expect(w.attributes("aria-expanded")).toBe("false");
    await w.trigger("click");
    expect(w.emitted("toggle")).toHaveLength(1);
  });

  it("shows the turn's +/− counts after the summary, only when files changed", () => {
    const withDiff = mount(TurnFoldRow, { props: { turn: { ...turn, summary: { ...turn.summary, additions: 38, deletions: 2 } }, open: false } });
    expect(withDiff.get("[data-testid='turn-fold-diff']").text()).toBe("+38−2");
    const without = mount(TurnFoldRow, { props: { turn, open: false } });
    expect(without.find("[data-testid='turn-fold-diff']").exists()).toBe(false);
  });

  it("leaves out a side that is zero", () => {
    const only = (additions: number, deletions: number) =>
      mount(TurnFoldRow, { props: { turn: { ...turn, summary: { ...turn.summary, additions, deletions } }, open: false } }).get("[data-testid='turn-fold-diff']").text();
    expect(only(2, 0)).toBe("+2");
    expect(only(0, 3)).toBe("−3");
    expect(only(38, 2)).toBe("+38−2");
  });
});
