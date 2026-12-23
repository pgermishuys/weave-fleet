import { effectiveRule, isUpdateRule, parseRuleOverrides, UPDATE_RULES, type MachineUpdate, type UpdateRule } from "@/lib/fleet-updates";

/** Off stops Fleet looking up harnesses' latest versions on npm (`HarnessPreferences.UpdateChecksKey`). */
export const UPDATE_CHECKS_PREFERENCE_KEY = "harnessUpdates.check";

/** "Update harnesses too" (Labs): a machine updates its harnesses under its own rule (`HarnessPreferences.SelfUpdateKey`). Off until turned on. */
export const HARNESS_SELF_UPDATE_PREFERENCE_KEY = "harnessUpdates.auto";

/**
 * The rule a machine's harnesses follow: the one it follows for Fleet's own updates, as the Machines group shows it.
 * The desktop app installs its own updates and always asks, so its harnesses do too. Null while the machine hasn't said.
 */
export function harnessUpdateRule(
  machine: { key: string; webApp?: boolean; update?: MachineUpdate | null },
  chosen: { all: string; overrides: string },
): UpdateRule | null {
  if (!machine.update) return null;
  if (machine.update.status === "managed") return "ask";
  if (machine.update.rule === undefined) return null;
  return effectiveRule(
    parseRuleOverrides(chosen.overrides)[machine.key] ?? null,
    isUpdateRule(chosen.all) ? chosen.all : null,
    machine.webApp === false ? "node" : "fleet",
  );
}

/** What "Update harnesses too" says under its title. */
export function selfUpdateSummary(rule: UpdateRule | null, areChecksOn: boolean): string {
  if (!areChecksOn) return "Needs Check for updates on.";
  const change = "Change the rule under Machines.";
  if (!rule) return `Follows this machine's rule. ${change}`;
  const name = UPDATE_RULES.find((candidate) => candidate.value === rule)?.short ?? rule;
  return rule === "ask"
    ? `Follows this machine's rule: ${name}, so nothing updates by itself. ${change}`
    : `Follows this machine's rule: ${name}. ${change}`;
}
