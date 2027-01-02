import { describe, expect, test } from "bun:test";
import { errorSummary } from "./error-screen-core";

describe("errorSummary", () => {
  test("is the error's message on one line, cut short, or a plain line when there's none", () => {
    expect(errorSummary(new TypeError("Cannot read property 'title'\n of undefined"))).toBe("Cannot read property 'title' of undefined");
    expect(errorSummary("boom")).toBe("boom");
    expect(errorSummary(null)).toBe("Something went wrong while drawing it.");
    expect(errorSummary(new Error("x".repeat(500)), 20)).toBe(`${"x".repeat(19)}…`);
  });
});
