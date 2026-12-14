import { describe, expect, test } from "bun:test";
import * as mod from "../../../samples/flaky-tests/mod";
import { checked } from "./render";

function hooks() {
  const found: any[] = [];
  mod.register(((event: string, matcher: unknown, fn: unknown) => found.push({ event, matcher, fn })) as never, {});
  return found;
}
const state = { name: "Flaky tests", tests: [{ name: "checkout > pays", failures: 3, quarantined: false }, { name: "cart > totals", failures: 1, quarantined: false }] };
const act = (input: unknown) => ({ sessionId: "s", canvasId: "cv_1", kind: "board", action: "quarantine", input, state, version: 2, actor: "agent" });

describe("the flaky-tests sample", () => {
  test("passes the static check, declares two canvas kinds and hooks the action and the pane", async () => {
    const report = await checked("flaky-tests");
    expect(report.hooks).toEqual([
      { event: "canvas.act", matcher: { action: "quarantine" } },
      { event: "ui.render", matcher: { component: "Pane" } },
    ]);
    expect(report.canvases?.map((c) => [c.id, c.view])).toEqual([["board", { frame: "./board.html" }], ["list", { pane: true }]]);
  });

  test("quarantine marks the named test with a patch, and refuses one that isn't on the list", async () => {
    const [action] = hooks();
    expect(await action.fn({}, act({ test: "cart > totals" }))).toEqual({
      summary: "Quarantined cart > totals",
      patch: [{ op: "replace", path: "/tests/1/quarantined", value: true }],
    });
    expect(await action.fn({}, act({ test: "nope" }))).toEqual({ refused: 'There\'s no test called "nope" on the list.' });
  });

  test("the list pane draws each test and leaves other panes alone", () => {
    const [, pane] = hooks();
    const element = (type: string) => (p: Record<string, unknown>) => ({ type, ...p });
    const $ = { ui: { resolve: () => ({ Box: element("Box"), Text: element("Text"), Pill: element("Pill") }) } };
    const drawn = pane.fn($, { component: "Pane", requestId: "cv_1", props: { kind: "list", state } }, () => "next") as any;
    expect(JSON.stringify(drawn)).toContain("3 failures");
    expect(pane.fn($, { component: "Pane", requestId: "x", props: { kind: "other" } }, () => "next")).toBe("next");
  });
});
