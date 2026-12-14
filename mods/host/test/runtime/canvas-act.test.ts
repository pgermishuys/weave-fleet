import { describe, expect, test } from "bun:test";
import { setup } from "../helpers/harness";

const act = { sessionId: "ses_test1", canvasId: "cv_1", kind: "flaky", action: "quarantine", input: { test: "checkout > pays" }, state: { tests: [] }, version: 3, actor: "agent" };
const ids = (...names: string[]) => names.map((n) => `${n}@v1`);

describe("canvas.act", () => {
  test("with no hook that does the action, the answer says so", async () => {
    const s = setup();
    await s.load("test-pass", `on("canvas.act", ($, e, next) => next(e));`);
    expect((await s.dispatch("canvas.act", ids("test-pass"), act)).result).toEqual({ unhandled: true });
  });

  test("a hook that matches the action returns a summary and a patch", async () => {
    const s = setup();
    await s.load("test-flaky", `on("canvas.act", { kind: "flaky", action: "quarantine" }, ($, e) => ({
      summary: "Quarantined " + e.input.test,
      patch: [{ op: "add", path: "/tests/-", value: { name: e.input.test, quarantined: true } }],
    }));`);
    const r = await s.dispatch("canvas.act", ids("test-flaky"), act);
    expect(r.failures).toEqual([]);
    expect(r.result).toEqual({ summary: "Quarantined checkout > pays", patch: [{ op: "add", path: "/tests/-", value: { name: "checkout > pays", quarantined: true } }] });
  });

  test("a hook that matches another action leaves it unhandled", async () => {
    const s = setup();
    await s.load("test-flaky", `on("canvas.act", { action: "other" }, () => ({ summary: "no" }));`);
    expect((await s.dispatch("canvas.act", ids("test-flaky"), act)).result).toEqual({ unhandled: true });
  });

  test("a refusal passes through, and a malformed answer is a failure", async () => {
    const s = setup();
    await s.load("test-no", `on("canvas.act", () => ({ refused: "Only on weekdays." }));`);
    expect((await s.dispatch("canvas.act", ids("test-no"), act)).result).toEqual({ refused: "Only on weekdays." });
    await s.load("test-bad", `on("canvas.act", () => ({ patch: "nope" }));`);
    const r = await s.dispatch("canvas.act", ids("test-bad"), act);
    expect(r.result).toEqual({ unhandled: true });
    expect(r.failures).toMatchObject([{ mod: "test-bad@v1", event: "canvas.act", kind: "throw" }]);
  });
});
