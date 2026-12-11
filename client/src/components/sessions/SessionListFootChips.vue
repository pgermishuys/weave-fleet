<script setup lang="ts">
import { computed } from "vue";
import NoticeChips from "@/components/notices/NoticeChips.vue";
import RunningWorkCounter from "@/components/layout/RunningWorkCounter.vue";
import UsageLimitsPopover from "@/components/layout/UsageLimitsPopover.vue";
import { USAGE_LIMITS_CHIP_PREFERENCE_KEY } from "@/lib/usage-providers";
import { usePreferencesStore } from "@/stores/preferences";

/**
 * What the window-wide status bar used to hold, at the foot of the session list beside Archived: work left running
 * in any session, the tightest usage window (unless Settings hides it), and the notices that settled into chips.
 */
const preferences = usePreferencesStore();
preferences.ensureLoaded();
const usageLimitsChipShown = computed(() => preferences.get(USAGE_LIMITS_CHIP_PREFERENCE_KEY, "true") !== "false");
</script>

<template>
  <div class="foot-chips">
    <RunningWorkCounter />
    <UsageLimitsPopover v-if="usageLimitsChipShown" />
    <NoticeChips />
  </div>
</template>

<style scoped>
.foot-chips {
  display: flex;
  min-width: 0;
  flex: 1;
  flex-wrap: wrap;
  align-items: center;
  justify-content: flex-end;
  gap: 4px 10px;
  font-size: 0.78571rem;
  color: var(--muted);
}
</style>
