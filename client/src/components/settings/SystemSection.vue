<script setup lang="ts">
import { formatBytes } from "@/lib/format";
import { computed, ref } from "vue";
import { AlertCircle, CheckCircle2, Download, RefreshCw } from "lucide-vue-next";
import { useUpdateStatus } from "@/composables/use-update-status";
import DesktopAppUpdates from "@/components/settings/DesktopAppUpdates.vue";
import SettingGroup from "@/components/settings/SettingGroup.vue";
import SettingRow from "@/components/settings/SettingRow.vue";
import { getDesktopBridge } from "@/lib/desktop";
import { useWhatsNew } from "@/composables/use-whats-new";
import { useSettingsNav } from "@/composables/use-settings-nav";
import { ErrorNote } from "@/components/ui/error-note";
import { Spinner } from "@/components/ui/spinner";
import SettingSegments from "@/components/settings/SettingSegments.vue";
import { channelOf, isDevVersion, nextStableOf, UPDATE_CHANNELS, type UpdateChannel } from "@/lib/fleet-updates";

const { updateStatus, isLoading, checkForUpdate, downloadUpdate, setChannel } = useUpdateStatus();
const { openWhatsNew } = useWhatsNew();
const { setActiveSection } = useSettingsNav();
// This Fleet's own update is one of the machines' updates: this line points there.
const updateWaiting = computed(() => {
  const status = updateStatus.value?.status;
  return (status === "available" || status === "downloading" || status === "staged");
});
const inApp = getDesktopBridge() !== null;
// In the app's window, a Fleet the app started is updated with the app, so its row says so instead of the server's.
const showServerUpdates = computed(() => !(inApp && updateStatus.value?.status === "managed"));

const channel = computed(() => channelOf(updateStatus.value?.channel));
const channelBusy = ref(false);
const channelError = ref<string | null>(null);
/** Leaving Dev doesn't go back: the Fleet stays on its dev build until the next release. */
const onDevBuild = computed(() => isDevVersion(updateStatus.value?.currentVersion));

async function pickChannel(next: UpdateChannel): Promise<void> {
  channelBusy.value = true;
  channelError.value = null;
  try {
    if (!(await setChannel(next))) channelError.value = "This Fleet didn't take the channel.";
  } catch {
    channelError.value = "Couldn't reach this Fleet.";
  } finally {
    channelBusy.value = false;
  }
}

const statusLabel = computed(() => {
  switch (updateStatus.value?.status) {
    case "uptodate":
      return "Up to date";
    case "available":
      return isDevVersion(updateStatus.value.latestVersion) ? `Dev build ${updateStatus.value.latestVersion} available` : `Update available: v${updateStatus.value.latestVersion}`;
    case "downloading":
      return `Downloading v${updateStatus.value.latestVersion}…`;
    case "staged":
      return isDevVersion(updateStatus.value.latestVersion) ? `Dev build ${updateStatus.value.latestVersion} ready` : `v${updateStatus.value.latestVersion} is ready`;
    case "error":
      return "Update check failed";
    case "managed":
      return "Updates come from the Fleet app";
    default:
      return "Checking for updates…";
  }
});

const statusVariant = computed<"ok" | "info" | "warn" | "error" | "muted">(() => {
  switch (updateStatus.value?.status) {
    case "uptodate":
      return "ok";
    case "available":
    case "downloading":
      return "info";
    case "staged":
      return "warn";
    case "error":
      return "error";
    default:
      return "muted";
  }
});

const isCheckingOrDownloading = computed(
  () => updateStatus.value?.status === "downloading" || isLoading.value,
);

const canCheck = computed(
  () =>
    updateStatus.value?.status !== "downloading" &&
    updateStatus.value?.status !== "staged" &&
    updateStatus.value?.status !== "managed",
);

const canDownload = computed(() => updateStatus.value?.status === "available");

const notesVersion = computed(() => {
  const s = updateStatus.value;
  return s?.latestVersion && (s.status === "available" || s.status === "downloading" || s.status === "staged")
    ? s.latestVersion
    : null;
});

const downloadProgressPercent = computed(() => {
  const s = updateStatus.value;
  if (s?.status !== "downloading" || !s.downloadBytesTotal || s.downloadBytesTotal <= 0)
    return null;
  return Math.min(100, Math.round((s.downloadBytesReceived ?? 0) / s.downloadBytesTotal * 100));
});

const downloadProgressLabel = computed(() => {
  const s = updateStatus.value;
  if (s?.status !== "downloading") return null;
  const received = s.downloadBytesReceived ?? 0;
  const total = s.downloadBytesTotal;
  const fmt = (bytes: number) => formatBytes(bytes);
  if (total && total > 0) return `${fmt(received)} / ${fmt(total)}`;
  return `${fmt(received)}`;
});
</script>

<template>
  <SettingGroup
    id="fleet"
    title="Fleet"
    hint="This Fleet's version and its updates."
  >
    <SettingRow
      id="fleet-version"
      title="Installed version"
    >
      <template #below>
        <p
          v-if="updateStatus"
          class="mt-0.5 font-mono text-xs text-muted"
        >
          v{{ updateStatus.currentVersion }}{{ updateWaiting ? ", update waiting ·" : "" }}
          <button
            v-if="updateWaiting"
            type="button"
            class="underline underline-offset-2 transition-colors hover:text-text"
            data-testid="system-see-machines"
            @click="setActiveSection('updates', 'machines')"
          >
            see Machines
          </button>
        </p>
        <p
          v-else
          class="mt-0.5 text-xs text-muted"
        >
          Loading…
        </p>
      </template>
    </SettingRow>

    <SettingRow
      id="fleet-update-channel"
      title="Update channel"
      :summary="'Dev gets a build of every change merged to main, before it\'s released. It can break.'"
    >
      <template #below>
        <p
          v-if="channel === 'stable' && onDevBuild && updateStatus"
          class="mt-2 rounded-btn border border-border bg-main-bg px-3 py-2 text-xs text-muted"
          data-testid="channel-leaving-dev"
        >
          You're on a dev build. Fleet stays on <span class="font-mono">{{ updateStatus.currentVersion }}</span> until
          <span class="font-mono">{{ nextStableOf(updateStatus.currentVersion) }}</span> or later is released, then follows Stable.
          A release is always newer than the dev builds before it, so nothing is undone.
        </p>
        <ErrorNote
          v-if="channelError"
          class="mt-2"
          compact
          :message="channelError"
        />
      </template>
      <template #control>
        <SettingSegments
          v-if="updateStatus"
          :options="UPDATE_CHANNELS"
          :value="channel"
          label="Update channel"
          testid="update-channel"
          :disabled="channelBusy"
          @pick="pickChannel"
        />
      </template>
    </SettingRow>

    <DesktopAppUpdates v-if="inApp" />

    <!-- Update status row -->
    <div
      v-if="showServerUpdates"
      class="flex flex-col gap-2 px-4 py-3"
    >
      <div class="flex items-center justify-between">
        <div class="flex items-center gap-2">
          <Spinner
            v-if="isCheckingOrDownloading"
            size="sm"
            class="text-muted"
          />
          <CheckCircle2
            v-else-if="statusVariant === 'ok'"
            :size="15"
            class="text-running-text"
            aria-hidden="true"
          />
          <Download
            v-else-if="statusVariant === 'warn'"
            :size="15"
            class="text-idle-text"
            aria-hidden="true"
          />
          <AlertCircle
            v-else-if="statusVariant === 'error'"
            :size="15"
            class="text-error-text"
            aria-hidden="true"
          />
          <Download
            v-else-if="statusVariant === 'info'"
            :size="15"
            class="text-accent-text"
            aria-hidden="true"
          />

          <p
            class="text-sm"
            :class="{
              'text-text': statusVariant === 'ok' || statusVariant === 'muted',
              'text-accent-text': statusVariant === 'info',
              'text-idle-text': statusVariant === 'warn',
              'text-error-text': statusVariant === 'error',
            }"
          >
            {{ statusLabel }}
          </p>
        </div>

        <div class="flex items-center gap-2">
          <button
            v-if="notesVersion"
            type="button"
            class="text-xs text-muted underline underline-offset-2 transition-colors hover:text-text"
            @click="openWhatsNew(notesVersion)"
          >
            {{ isDevVersion(notesVersion) ? "What's in it" : "What's new" }}
          </button>
          <button
            v-if="canDownload"
            type="button"
            class="rounded-btn border border-border bg-card-bg px-3 py-1.5 text-xs font-medium text-text transition-colors hover:bg-main-bg disabled:cursor-not-allowed disabled:opacity-50"
            @click="downloadUpdate"
          >
            Download
          </button>

          <button
            v-if="canCheck"
            type="button"
            :disabled="isCheckingOrDownloading"
            class="flex items-center gap-1.5 rounded-btn border border-border bg-card-bg px-3 py-1.5 text-xs font-medium text-text transition-colors hover:bg-main-bg disabled:cursor-not-allowed disabled:opacity-50"
            @click="checkForUpdate"
          >
            <Spinner
              v-if="isCheckingOrDownloading"
              size="xs"
            />
            <RefreshCw
              v-else
              :size="12"
              aria-hidden="true"
            />
            Check for updates
          </button>
        </div>
      </div>

      <!-- Download progress bar -->
      <div
        v-if="updateStatus?.status === 'downloading'"
        class="flex flex-col gap-1"
      >
        <div class="h-1.5 w-full overflow-hidden rounded-full bg-border">
          <div
            class="h-full rounded-full bg-accent transition-all duration-300"
            :style="{ width: downloadProgressPercent != null ? `${downloadProgressPercent}%` : '100%' }"
            :class="{ 'animate-pulse': downloadProgressPercent == null }"
          />
        </div>
        <p
          v-if="downloadProgressLabel"
          class="text-xs text-muted"
        >
          {{ downloadProgressLabel }}
        </p>
      </div>
    </div>

    <!-- Error detail -->
    <div
      v-if="updateStatus?.status === 'error' && updateStatus.error"
      class="px-4 py-3"
    >
      <ErrorNote :message="updateStatus.error" />
    </div>

    <!-- Staged restart note -->
    <div
      v-if="updateStatus?.status === 'staged'"
      class="px-4 py-3"
    >
      <p class="text-xs text-muted">
        It's downloaded and installs the next time you start Fleet (<code class="font-mono">fleet</code>).
      </p>
    </div>
  </SettingGroup>
</template>
