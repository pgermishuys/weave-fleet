<script setup lang="ts">
import { computed, onMounted, shallowRef } from "vue";
import { openMcpView, type McpViewInfo } from "@/api/mcp-views";
import McpViewFrame from "@/components/session/McpViewFrame.vue";
import { Button } from "@/components/ui/button";
import { ErrorNote } from "@/components/ui/error-note";
import { Spinner } from "@/components/ui/spinner";
import { useIsMobileNav } from "@/composables/use-media-query";
import { useSidebarMobile } from "@/composables/use-sidebar-mobile";
import { useMachineTarget } from "@/lib/machine-target";
import type { McpViewRef } from "@/lib/mcp-views";
import { useCanvasesStore } from "@/stores/canvases";

/**
 * The view an MCP tool returned, under its call (Labs: Views from MCP tools). The call's text result stays in its row
 * above; this adds the server's view, which can be hidden ("Show text only") or opened in the side panel. A view that
 * can't load says why and can be tried again. A session that isn't running shows the copy Fleet saved, read only.
 */
const props = defineProps<{
  sessionId: string;
  /** The call the view belongs to. */
  callId: string;
  view: McpViewRef;
  toolInput: Record<string, unknown>;
}>();

const machine = useMachineTarget();
const canvases = useCanvasesStore();
const isPhone = useIsMobileNav();
const { showRightPanel } = useSidebarMobile();

const info = shallowRef<McpViewInfo | null>(null);
const problem = shallowRef<string | null>(null);
const loading = shallowRef(false);
const hidden = shallowRef(false);

const name = computed(() => `${props.view.server} view`);

async function load(): Promise<void> {
  loading.value = true;
  problem.value = null;
  try {
    info.value = await openMcpView(machine, props.sessionId, props.callId, props.view.server, props.view.uri);
  } catch (error) {
    info.value = null;
    problem.value = error instanceof Error ? error.message : String(error);
  } finally {
    loading.value = false;
  }
}

function openInPanel(): void {
  canvases.openMcpView(props.sessionId, {
    callId: props.callId,
    title: name.value,
    view: props.view,
    toolInput: props.toolInput,
  });
  // Like every other place that opens a canvas: the panel shows, closed or not, and on a phone it's the sheet.
  showRightPanel();
}

onMounted(() => void load());
</script>

<template>
  <section
    class="mcp-view"
    data-testid="mcp-view"
    :aria-label="name"
  >
    <header class="mcp-view__bar">
      <span class="mcp-view__name">{{ name }}</span>
      <span
        v-if="info && !info.live"
        class="mcp-view__saved rounded-full"
        data-testid="mcp-view-saved"
      >Saved view, not live</span>
      <span class="mcp-view__actions">
        <Button
          variant="ghost"
          size="sm"
          data-testid="mcp-view-toggle"
          @click="hidden = !hidden"
        >
          {{ hidden ? "Show view" : "Show text only" }}
        </Button>
        <Button
          v-if="info && !hidden"
          variant="outline"
          size="sm"
          data-testid="mcp-view-open-panel"
          @click="openInPanel"
        >
          {{ isPhone ? "Open full screen" : "Open in side panel" }}
        </Button>
      </span>
    </header>

    <template v-if="!hidden">
      <div
        v-if="loading"
        class="mcp-view__loading"
      >
        <Spinner
          size="sm"
          :label="`Loading the ${name}`"
        />
      </div>
      <ErrorNote
        v-else-if="problem"
        :message="`Couldn't show the ${name}.`"
        :reason="problem"
        :retrying="loading"
        data-testid="mcp-view-error"
        @retry="load"
      />
      <McpViewFrame
        v-else-if="info"
        :session-id="sessionId"
        :view="info"
        :tool-input="toolInput"
        :tool-result="view.result"
        :title="name"
        place="inline"
      />
    </template>
  </section>
</template>

<style scoped>
.mcp-view {
  display: flex;
  flex-direction: column;
  gap: 6px;
  margin: 8px 0 4px;
}

.mcp-view__bar {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 4px 8px;
  min-height: 28px;
  font-size: 12px;
  color: var(--muted);
}

.mcp-view__name {
  min-width: 0;
  max-width: 100%;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.mcp-view__saved {
  flex-shrink: 0;
  padding: 1px 8px;
  border: 1px solid var(--border);
  color: var(--muted);
}

.mcp-view__actions {
  display: flex;
  gap: 4px;
  margin-left: auto;
}

.mcp-view__loading {
  display: flex;
  align-items: center;
  justify-content: center;
  height: 120px;
}
</style>
