<script setup lang="ts">
import { onMounted, shallowRef } from "vue";
import { openMcpView, type McpViewInfo } from "@/api/mcp-views";
import McpViewFrame from "@/components/session/McpViewFrame.vue";
import { ErrorNote } from "@/components/ui/error-note";
import { Spinner } from "@/components/ui/spinner";
import { useMachineTarget } from "@/lib/machine-target";
import type { McpViewTab } from "@/stores/canvases";

/**
 * A view from an MCP tool opened in the side panel ("Open in side panel" under its call). It's the same view as the
 * one in the conversation, a document of its own with its own bridge, and it fills the tab.
 */
const props = defineProps<{
  sessionId: string;
  mcpView: McpViewTab;
}>();

const machine = useMachineTarget();
const info = shallowRef<McpViewInfo | null>(null);
const problem = shallowRef<string | null>(null);
const loading = shallowRef(false);

async function load(): Promise<void> {
  loading.value = true;
  problem.value = null;
  try {
    info.value = await openMcpView(machine, props.sessionId, props.mcpView.callId, props.mcpView.view.server, props.mcpView.view.uri);
  } catch (error) {
    problem.value = error instanceof Error ? error.message : String(error);
  } finally {
    loading.value = false;
  }
}

onMounted(() => void load());
</script>

<template>
  <div
    class="mcp-view-canvas"
    data-testid="mcp-view-canvas"
  >
    <p
      v-if="info && !info.live"
      class="mcp-view-canvas__saved"
    >
      Saved view, not live
    </p>
    <div
      v-if="loading"
      class="mcp-view-canvas__center"
    >
      <Spinner
        size="lg"
        :label="`Loading the ${mcpView.title}`"
      />
    </div>
    <ErrorNote
      v-else-if="problem"
      class="m-4"
      :message="`Couldn't show the ${mcpView.title}.`"
      :reason="problem"
      :retrying="loading"
      @retry="load"
    />
    <McpViewFrame
      v-else-if="info"
      :session-id="sessionId"
      :view="info"
      :tool-input="mcpView.toolInput"
      :tool-result="mcpView.view.result"
      :title="mcpView.title"
      place="panel"
    />
  </div>
</template>

<style scoped>
.mcp-view-canvas {
  display: flex;
  flex-direction: column;
  height: 100%;
  min-height: 0;
  padding: 12px;
}

.mcp-view-canvas__saved {
  margin: 0 0 8px;
  font-size: 12px;
  color: var(--muted);
}

.mcp-view-canvas__center {
  display: flex;
  flex: 1;
  align-items: center;
  justify-content: center;
}
</style>
