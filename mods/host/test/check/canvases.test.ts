import { describe, expect, test } from "bun:test";
import { check, codes, reg } from "./helpers";

const ok = reg(`on("canvas.act", ($, e, next) => next(e));`);
const kind = {
  id: "flaky",
  title: "Flaky tests",
  icon: "bug",
  description: "A list of flaky tests.",
  input: { type: "object", properties: { name: { type: "string" } } },
  key: "/name",
  state: { schema: { type: "object" }, initial: { name: "Flaky", tests: [] } },
  actions: [{ name: "quarantine", title: "Quarantine", description: "Skips a test.", icon: "ban", asks: true }],
  view: { frame: "./view.html" },
};
const files = { "view.html": "<!doctype html><title>x</title>" };

describe("canvases in mod.json", () => {
  test("a declared kind passes and is carried in the report as written", async () => {
    const r = await check({ source: ok, files, manifest: { canvases: [kind] } });
    expect(r.report.ok).toBe(true);
    expect(r.report.canvases).toEqual([kind]);
    expect(r.manifest?.canvases).toEqual([kind]);
  });

  test("a pane view needs no file", async () => {
    const r = await check({ source: ok, manifest: { canvases: [{ ...kind, view: { pane: true } }] } });
    expect(r.report.ok).toBe(true);
  });

  test("a mod with no canvases has no canvases in its report", async () => {
    expect((await check({ source: ok })).report.canvases).toBeUndefined();
  });

  const refused: Array<[string, Record<string, unknown>, RegExp]> = [
    ["a bad id", { id: "no good" }, /canvases\[0\]\.id/],
    ["no title", { title: "" }, /canvases\[0\]\.title/],
    ["no description", { description: undefined }, /canvases\[0\]\.description/],
    ["a key that isn't a pointer", { key: "name" }, /JSON Pointer/],
    ["no state", { state: undefined }, /canvases\[0\]\.state/],
    ["actions that aren't a list", { actions: {} }, /actions must be a list/],
    ["a frame outside the folder", { view: { frame: "../x.html" } }, /inside the mod's folder/],
    ["a frame that isn't there", { view: { frame: "./nope.html" } }, /doesn't exist/],
    ["a frame that isn't html", { view: { frame: "./view.txt" } }, /\.html file/],
  ];
  for (const [name, change, message] of refused) {
    test(`refuses ${name}`, async () => {
      const r = await check({ source: ok, files, manifest: { canvases: [{ ...kind, ...change }] } });
      expect(r.report.ok).toBe(false);
      expect(codes(r)).toEqual(["manifest"]);
      expect(r.report.errors[0]?.message).toMatch(message);
    });
  }

  test("refuses the same id twice and more than eight kinds", async () => {
    expect((await check({ source: ok, files, manifest: { canvases: [kind, kind] } })).report.errors[0]?.message).toMatch(/declared twice/);
    const nine = Array.from({ length: 9 }, (_, i) => ({ ...kind, id: `k${i}` }));
    expect((await check({ source: ok, files, manifest: { canvases: nine } })).report.errors[0]?.message).toMatch(/the limit is 8/);
  });
});
