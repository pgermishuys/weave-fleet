import { describe, expect, it } from "vitest";
import { describeRepeat } from "@/lib/repeat-prompts";
import { defaultStarterLabel, parseUserStarters, starterSelection } from "@/lib/starters";

describe("describeRepeat", () => {
  const now = new Date(2026, 11, 7, 10).getTime();

  it("says how many earlier prompts and since when", () => {
    const line = describeRepeat({ sessions: 3, since: "2026-11-28", text: "x", variables: [] }, now);
    expect(line).toMatch(/^Like 3 earlier prompts \(since .+\)\. Keep it\?$/);
    expect(line).toContain("28");
    expect(line).not.toContain("2026");
  });

  it("leaves the date out when it can't read it", () => {
    expect(describeRepeat({ sessions: 2, since: "", text: "x", variables: [] }, now)).toBe("Like 2 earlier prompts. Keep it?");
  });
});

describe("user starters", () => {
  it("reads the saved list and drops what it can't use", () => {
    const json = JSON.stringify([
      { id: "a", label: "Review and test", text: "Review my changes for bugs, then run the tests" },
      { id: "b", label: "", text: "no label" },
      { id: 3, label: "bad id", text: "x" },
      "nonsense",
    ]);
    expect(parseUserStarters(json)).toEqual([{ id: "a", label: "Review and test", text: "Review my changes for bugs, then run the tests" }]);
    expect(parseUserStarters("not json")).toEqual([]);
    expect(parseUserStarters("{}")).toEqual([]);
  });

  it("labels a starter by its first words", () => {
    expect(defaultStarterLabel("review my changes for bugs, then run the tests")).toBe("Review my changes for");
    expect(defaultStarterLabel("Read … and explain it")).toBe("Read and explain it");
    expect(defaultStarterLabel("Fix it, now.", 2)).toBe("Fix it");
  });

  it("selects a kept starter's … so typing replaces it", () => {
    expect(starterSelection("Read … and explain")).toEqual([5, 6]);
  });
});
