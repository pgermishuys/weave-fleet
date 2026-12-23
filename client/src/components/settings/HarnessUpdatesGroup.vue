<script setup lang="ts">
import { computed } from "vue";
import { RefreshCw } from "lucide-vue-next";
import HarnessUpdateStrip from "@/components/settings/HarnessUpdateStrip.vue";
import SettingGroup from "@/components/settings/SettingGroup.vue";
import SettingRow from "@/components/settings/SettingRow.vue";
import SettingSwitch from "@/components/settings/SettingSwitch.vue";
import { Button } from "@/components/ui/button";
import { useHarnessUpdatePoll } from "@/composables/use-harness-update-poll";
import { useHarnesses } from "@/composables/use-harnesses";
import { useMachineTarget } from "@/lib/machine-target";
import { usePreferencesStore } from "@/stores/preferences";
import type { HarnessInfo } from "@/api/client";
import { RelativeTime } from "@/components/ui/relative-time";
import { Spinner } from "@/components/ui/spinner";
import { usePreferenceSwitch } from "@/composables/use-preference-switch";
import { UPDATE_RULE_DEFAULT_KEY, UPDATE_RULE_OVERRIDES_KEY } from "@/lib/fleet-updates";
import { HARNESS_SELF_UPDATE_PREFERENCE_KEY, harnessUpdateRule, selfUpdateSummary, UPDATE_CHECKS_PREFERENCE_KEY } from "@/lib/harness-updates";
import { useMachinesStore } from "@/stores/machines";

/**
 * Updates & about › Harnesses: the Check for updates and Update harnesses too switches and, for each harness Fleet
 * found, its version with the update it can run or last made by itself. Each harness's tab in Settings → Harnesses still
 * shows its version in its header.
 */
const target = useMachineTarget();
const prefsStore = usePreferencesStore(target);
const homePreferences = usePreferencesStore();
const machines = useMachinesStore();
const { harnesses, isLoading, refresh } = useHarnesses();

const areUpdateChecksOn = computed(() => prefsStore.get(UPDATE_CHECKS_PREFERENCE_KEY, "true") !== "false");

async function toggleUpdateChecks(): Promise<void> {
  await prefsStore.set(UPDATE_CHECKS_PREFERENCE_KEY, areUpdateChecksOn.value ? "false" : "true");
  void refresh();
}

const selfUpdate = usePreferenceSwitch(HARNESS_SELF_UPDATE_PREFERENCE_KEY);
const selfUpdateLine = computed(() => {
  const machine = machines.entries.find((entry) => entry.key === target.key);
  const rule = machine
    ? harnessUpdateRule(
      { key: machine.key, webApp: machine.info?.webApp, update: machine.info?.update },
      { all: homePreferences.get(UPDATE_RULE_DEFAULT_KEY, ""), overrides: homePreferences.get(UPDATE_RULE_OVERRIDES_KEY, "{}") },
    )
    : null;
  return selfUpdateSummary(rule, areUpdateChecksOn.value);
});

function isEnabled(harness: HarnessInfo): boolean {
  return prefsStore.get(`${harness.type}.enabled`, harness.userEnabled ? "true" : "false") === "true";
}

function versionLine(harness: HarnessInfo): string {
  if (!harness.version) return harness.available ? "Installed" : "Not installed";
  // The version is weave-copilot's, the program Fleet runs for GitHub Copilot, and the CLI it drives has its own.
  const cli = harness.type === "copilot" && harness.cliVersion ? ` · Copilot CLI ${harness.cliVersion}` : "";
  return `${harness.version}${cli}`;
}

useHarnessUpdatePoll(harnesses);
</script>

<template>
  <SettingGroup
    id="harnesses"
    title="Harnesses"
    hint="Each harness's version and its update."
  >
    <SettingRow
      id="harness-update-checks"
      title="Check for updates"
      summary="Fleet looks up each harness's latest version on npm."
    >
      <template #control>
        <div class="flex items-center gap-3">
          <Button
            variant="outline"
            size="sm"
            :disabled="isLoading"
            data-testid="harnesses-check-again"
            @click="void refresh()"
          >
            <Spinner
              v-if="isLoading"
              size="lg"
            />
            <RefreshCw
              v-else
              aria-hidden="true"
            />
            Check again
          </Button>
          <SettingSwitch
            :checked="areUpdateChecksOn"
            aria-label="Check for updates"
            data-testid="harnesses-update-checks"
            @click="void toggleUpdateChecks()"
          />
        </div>
      </template>
    </SettingRow>
    <SettingRow
      id="harness-self-update"
      title="Update harnesses too"
      :summary="selfUpdateLine"
    >
      <template #badge>
        <span class="rounded-full border border-border px-2 text-xs font-normal text-muted">Labs</span>
      </template>
      <template #more>
        Fleet updates OpenCode 2 and Claude Code by itself, one at a time, when the rule allows. One whose own settings
        turn automatic updates off is left alone. Off: Fleet only tells you an update is out.
      </template>
      <template #control>
        <SettingSwitch
          :checked="selfUpdate.enabled.value"
          :saving="selfUpdate.saving.value"
          :disabled="prefsStore.isLoading || selfUpdate.saving.value || (!areUpdateChecksOn && !selfUpdate.enabled.value)"
          aria-label="Update harnesses too"
          data-testid="harness-self-update-switch"
          @click="void selfUpdate.toggle()"
        />
      </template>
    </SettingRow>
    <SettingRow
      v-for="harness in harnesses"
      :id="`harness-version-${harness.type}`"
      :key="harness.type"
      :title="harness.displayName"
      :summary="versionLine(harness)"
    >
      <template #below>
        <p
          v-if="harness.update?.lastUpdate"
          class="mt-1 text-xs text-muted"
          :data-testid="`harness-last-update-${harness.type}`"
        >
          Updated {{ harness.update.lastUpdate.from }} → {{ harness.update.lastUpdate.to }} ·
          <RelativeTime :at="harness.update.lastUpdate.at" />
        </p>
        <div class="mt-2 empty:hidden">
          <HarnessUpdateStrip
            v-if="isEnabled(harness)"
            :harness="harness"
          />
        </div>
      </template>
    </SettingRow>
  </SettingGroup>
</template>
