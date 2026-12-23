<script setup lang="ts">
import { useRouter } from "@tanstack/vue-router";
import { computed, shallowRef } from "vue";
import SettingGroup from "@/components/settings/SettingGroup.vue";
import SettingRow from "@/components/settings/SettingRow.vue";
import SettingSwitch from "@/components/settings/SettingSwitch.vue";
import { usePreferenceSwitch } from "@/composables/use-preference-switch";
import { useSettingsNav } from "@/composables/use-settings-nav";
import { useWorkflowsFeature } from "@/composables/use-workflows-feature";
import { CANVAS_KINDS_PREFERENCE_KEY } from "@/lib/canvas-kinds";
import { CONTEXT_BREAKDOWN_PREFERENCE_KEY } from "@/lib/context-breakdown";
import { HARNESS_SELF_UPDATE_PREFERENCE_KEY } from "@/lib/harness-updates";
import { JOBS_PREFERENCE_KEY } from "@/lib/jobs";
import { MCP_VIEWS_PREFERENCE_KEY } from "@/lib/mcp-views";
import { MEMORY_PREFERENCE_KEY, MEMORY_SEARCH_PREFERENCE_KEY } from "@/lib/agent-memory";
import { LIVE_MACHINES_PREFERENCE_KEY } from "@/lib/machines";
import { MISSION_CONTROL_PREFERENCE_KEY } from "@/lib/mission-control";
import { TERMINAL_SESSIONS_PREFERENCE_KEY } from "@/lib/terminal-sessions";
import { useMachinesStore } from "@/stores/machines";
import { usePreferencesStore } from "@/stores/preferences";

const preferencesStore = usePreferencesStore();
const machines = useMachinesStore();
const router = useRouter();
const { setActiveSection } = useSettingsNav();
preferencesStore.ensureLoaded();

const liveMachines = usePreferenceSwitch(LIVE_MACHINES_PREFERENCE_KEY);
const harnessSelfUpdate = usePreferenceSwitch(HARNESS_SELF_UPDATE_PREFERENCE_KEY);
const jobs = usePreferenceSwitch(JOBS_PREFERENCE_KEY);
const contextBreakdown = usePreferenceSwitch(CONTEXT_BREAKDOWN_PREFERENCE_KEY);
const canvasKinds = usePreferenceSwitch(CANVAS_KINDS_PREFERENCE_KEY);
const mcpViews = usePreferenceSwitch(MCP_VIEWS_PREFERENCE_KEY);
const terminalSessions = usePreferenceSwitch(TERMINAL_SESSIONS_PREFERENCE_KEY);
const missionControl = usePreferenceSwitch(MISSION_CONTROL_PREFERENCE_KEY);
const memorySearch = usePreferenceSwitch(MEMORY_SEARCH_PREFERENCE_KEY);
const memoryOn = computed(() => preferencesStore.get(MEMORY_PREFERENCE_KEY, "false") === "true");

const { isWorkflowsEnabled, setWorkflowsEnabled } = useWorkflowsFeature();
const isSavingWorkflows = shallowRef(false);

async function toggleWorkflows(): Promise<void> {
  isSavingWorkflows.value = true;
  try {
    await setWorkflowsEnabled(!isWorkflowsEnabled.value);
  } finally {
    isSavingWorkflows.value = false;
  }
}

/** What a switch adds while it is on, or nothing while it is off. */
function addsWhenOn(on: boolean, text: string): string | null {
  return on ? text : null;
}

function openRoute(path: string): void {
  void router.navigate({ to: path });
}
</script>

<template>
  <div
    class="flex flex-col gap-6"
    data-testid="labs-section"
  >
    <SettingGroup
      id="experiments"
      title="Experiments"
      hint="Each is off until you turn it on"
    >
      <SettingRow
        v-if="machines.hasMachines"
        id="live-machines"
        title="Keep every machine live"
        summary="Other machines update as they change, not every 15 seconds."
      >
        <template #more>
          Other machines' sessions update as they change, instead of every 15 seconds, and open here.
        </template>
        <template #control>
          <SettingSwitch
            :checked="liveMachines.enabled.value"
            :saving="liveMachines.saving.value"
            :disabled="preferencesStore.isLoading || liveMachines.saving.value"
            aria-label="Keep every machine live"
            data-testid="live-machines-switch"
            @click="liveMachines.toggle"
          />
        </template>
      </SettingRow>

      <SettingRow
        id="terminal-sessions"
        title="Claude Code sessions from a terminal"
        summary="A session you start with claude in a terminal shows here, with its turns."
        :adds="addsWhenOn(terminalSessions.enabled.value, 'Terminal sessions in the session list')"
        @open="openRoute('/')"
      >
        <template #more>
          Claude Code starts Fleet's MCP server, fleet mcp, with each session. It tells Fleet the session's ID and folder, and Fleet reads the turns from the session's transcript. Only a folder in a repository Fleet knows shows. Add the server by hand for now: claude mcp add --scope user fleet -- fleet mcp.
        </template>
        <template #control>
          <SettingSwitch
            :checked="terminalSessions.enabled.value"
            :saving="terminalSessions.saving.value"
            :disabled="preferencesStore.isLoading || terminalSessions.saving.value"
            aria-label="Show Claude Code sessions from a terminal"
            data-testid="terminal-sessions-switch"
            @click="terminalSessions.toggle"
          />
        </template>
      </SettingRow>

      <SettingRow
        id="harness-self-update"
        title="Update harnesses too"
        summary="OpenCode 2 and Claude Code update by themselves, under this machine's update rule."
        :adds="addsWhenOn(harnessSelfUpdate.enabled.value, 'A line in a harness\'s row when it updated by itself')"
        @open="setActiveSection('updates')"
      >
        <template #more>
          The same switch as in Updates &amp; about. A machine on Ask me never updates them by itself. Off: Fleet only tells
          you an update is out.
        </template>
        <template #control>
          <SettingSwitch
            :checked="harnessSelfUpdate.enabled.value"
            :saving="harnessSelfUpdate.saving.value"
            :disabled="preferencesStore.isLoading || harnessSelfUpdate.saving.value"
            aria-label="Update harnesses too"
            data-testid="labs-harness-self-update-switch"
            @click="harnessSelfUpdate.toggle"
          />
        </template>
      </SettingRow>

      <SettingRow
        id="context-breakdown"
        title="What fills the context"
        summary="The context ring's popover splits the window into setup, messages, replies and tool results."
        :adds="addsWhenOn(contextBreakdown.enabled.value, 'A breakdown in the context ring')"
      >
        <template #more>
          Click the context ring by Send to see what fills it. The parts are Fleet's estimate from the conversation,
          scaled to add up to the agent's own total. Off: the ring shows what it always has, and nothing is fetched.
        </template>
        <template #control>
          <SettingSwitch
            :checked="contextBreakdown.enabled.value"
            :saving="contextBreakdown.saving.value"
            :disabled="preferencesStore.isLoading || contextBreakdown.saving.value"
            aria-label="Enable what fills the context"
            data-testid="context-breakdown-switch"
            @click="contextBreakdown.toggle"
          />
        </template>
      </SettingRow>

      <SettingRow
        id="canvas-kinds"
        title="Canvas kinds"
        summary="The agent can open a Plan beside the chat that you tick off and edit together."
        :adds="addsWhenOn(canvasKinds.enabled.value, 'Four tools for the agent: list kinds, open a canvas, write to it, do one of its actions')"
        no-open
      >
        <template #more>
          Gives the agent fleet_canvas_kinds, fleet_canvas_open, fleet_canvas_write and fleet_canvas_act (restart or stop an app, read its output; an action that asks waits for your answer). A Plan is a checklist you and the
          agent both change; when the agent reads it again it hears what you changed. Takes effect on the agent's next
          session or restart of its server. Off: nothing is added and nothing is fetched.
        </template>
        <template #control>
          <SettingSwitch
            :checked="canvasKinds.enabled.value"
            :saving="canvasKinds.saving.value"
            :disabled="preferencesStore.isLoading || canvasKinds.saving.value"
            aria-label="Enable canvas kinds"
            data-testid="canvas-kinds-switch"
            @click="canvasKinds.toggle"
          />
        </template>
      </SettingRow>

      <SettingRow
        id="mcp-views"
        title="Views from MCP tools"
        summary="Draw the view an MCP server attaches to a tool, under the call (OpenCode 2 and GitHub Copilot)."
        :adds="addsWhenOn(mcpViews.enabled.value, 'A view under each MCP tool call that has one; Open in side panel')"
        no-open
      >
        <template #more>
          The view runs in a sandbox. Before it calls one of its server's tools, you're asked, with the tool and the view
          named; Always lets that tool run for the rest of the session. The text result is always kept. Works with
          OpenCode 2 and GitHub Copilot; Claude Code and Pi can't hand Fleet a view yet. A session already running gets
          views once its harness restarts: OpenCode 2's server when it's idle, a GitHub Copilot session's own process on
          its next start. Off: nothing is fetched and nothing changes.
        </template>
        <template #control>
          <SettingSwitch
            :checked="mcpViews.enabled.value"
            :saving="mcpViews.saving.value"
            :disabled="preferencesStore.isLoading || mcpViews.saving.value"
            aria-label="Enable views from MCP tools"
            data-testid="mcp-views-switch"
            @click="mcpViews.toggle"
          />
        </template>
      </SettingRow>

      <SettingRow
        id="jobs"
        title="Jobs"
        summary="One queue; Fleet starts each job wherever a seat is free."
        :adds="addsWhenOn(jobs.enabled.value, 'Jobs in the rail, seats on each machine')"
        @open="openRoute('/jobs')"
      >
        <template #more>
          One queue of jobs. Fleet starts each on whichever of your machines has a free seat. Give machines seats in Settings → Machines.
        </template>
        <template #control>
          <SettingSwitch
            :checked="jobs.enabled.value"
            :saving="jobs.saving.value"
            :disabled="preferencesStore.isLoading || jobs.saving.value"
            aria-label="Enable Jobs"
            data-testid="jobs-switch"
            @click="jobs.toggle"
          />
        </template>
      </SettingRow>

      <SettingRow
        id="mission-control"
        title="Mission control"
        summary="One screen for every running agent. It becomes the first screen."
        :adds="addsWhenOn(missionControl.enabled.value, 'Fleet in the rail, the first screen')"
        @open="openRoute('/fleet')"
      >
        <template #more>
          One screen for every running agent on every machine: what needs you, what each is doing right now, and a nudge box. It becomes the first screen when Fleet opens.
        </template>
        <template #control>
          <SettingSwitch
            :checked="missionControl.enabled.value"
            :saving="missionControl.saving.value"
            :disabled="preferencesStore.isLoading || missionControl.saving.value"
            aria-label="Enable Mission control"
            data-testid="mission-control-switch"
            @click="missionControl.toggle"
          />
        </template>
      </SettingRow>

      <SettingRow
        id="memory-search"
        title="Search older notes"
        :summary="memoryOn ? 'Sessions read a short list of notes and search the rest.' : 'Needs Memory on. Sessions read a short list of notes and search the rest.'"
        :adds="addsWhenOn(memorySearch.enabled.value && memoryOn, 'Two groups in Memory')"
        @open="setActiveSection('memory')"
      >
        <template #more>
          Every session reads 15 notes about its repository and 8 about the machine, and finds the rest with a search tool when it starts on a new area. A new note goes in the short list and the least used one moves down to search. Nothing is deleted, and turning this off puts every note back in the prompt. A weaker model may never search, so this stays here until it has been checked on every harness. Needs Memory on.
        </template>
        <template #control>
          <SettingSwitch
            :checked="memorySearch.enabled.value"
            :saving="memorySearch.saving.value"
            :disabled="preferencesStore.isLoading || memorySearch.saving.value || (!memoryOn && !memorySearch.enabled.value)"
            aria-label="Enable searching older notes"
            data-testid="memory-search-switch"
            @click="memorySearch.toggle"
          />
        </template>
      </SettingRow>

      <SettingRow
        id="workflows"
        title="Workflows"
        summary="Workflows in the rail; Fleet runs their steps and stops where one asks you."
        :adds="addsWhenOn(isWorkflowsEnabled, 'Workflows in the rail')"
        @open="openRoute('/workflows')"
      >
        <template #more>
          Show Workflows in the rail, and let Fleet run workflows: it moves between steps and stops where a step
          asks you. Off: no runner, no step tool, nothing changes.
        </template>
        <template #control>
          <SettingSwitch
            :checked="isWorkflowsEnabled"
            :saving="isSavingWorkflows"
            :disabled="preferencesStore.isLoading || isSavingWorkflows"
            aria-label="Enable workflows"
            data-testid="workflows-switch"
            @click="toggleWorkflows"
          />
        </template>
      </SettingRow>
    </SettingGroup>
  </div>
</template>
