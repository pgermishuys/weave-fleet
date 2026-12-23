import { describe, expect, it } from "vitest";
import { harnessUpdateRule, selfUpdateSummary } from "@/lib/harness-updates";
import type { MachineUpdate } from "@/lib/fleet-updates";

const update = (over: Partial<MachineUpdate> = {}): MachineUpdate => ({ status: "uptodate", latestVersion: null, stagedVersion: null, checkedAt: null, rule: "ask", ...over });
const none = { all: "", overrides: "{}" };

describe("the rule a machine's harnesses follow", () => {
  it("is the machine's own: its override, the one chosen for all, or what suits its kind", () => {
    expect(harnessUpdateRule({ key: "m1", update: update() }, { all: "idle", overrides: "{\"m1\":\"overnight\"}" })).toBe("overnight");
    expect(harnessUpdateRule({ key: "m1", update: update() }, { all: "idle", overrides: "{}" })).toBe("idle");
    expect(harnessUpdateRule({ key: "m1", webApp: false, update: update() }, none)).toBe("idle");
    expect(harnessUpdateRule({ key: "home", update: update() }, none)).toBe("ask");
  });

  it("is Ask me on the desktop app, whatever is chosen for every machine", () => {
    expect(harnessUpdateRule({ key: "home", update: update({ status: "managed", rule: "idle" }) }, { all: "idle", overrides: "{}" })).toBe("ask");
  });

  it("isn't known until the machine answers, or from a Fleet older than rules", () => {
    expect(harnessUpdateRule({ key: "home" }, none)).toBeNull();
    expect(harnessUpdateRule({ key: "home", update: update({ rule: undefined }) }, none)).toBeNull();
  });

  it("is named in the switch's summary, which says when nothing will update by itself", () => {
    expect(selfUpdateSummary("idle", true)).toBe("Follows this machine's rule: When nothing is in use. Change the rule under Machines.");
    expect(selfUpdateSummary("ask", true)).toBe("Follows this machine's rule: Ask me, so nothing updates by itself. Change the rule under Machines.");
    expect(selfUpdateSummary(null, true)).toBe("Follows this machine's rule. Change the rule under Machines.");
    expect(selfUpdateSummary("idle", false)).toBe("Needs Check for updates on.");
  });
});
