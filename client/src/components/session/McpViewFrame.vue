<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, shallowRef, useTemplateRef, watch } from "vue";
import { callMcpViewTool, readMcpViewResource, type McpViewInfo } from "@/api/mcp-views";
import { apiUrlOn } from "@/lib/api-client";
import { useMachineTarget } from "@/lib/machine-target";
import {
  createMcpViewBridge,
  inlineViewHeight,
  MCP_VIEW_HEIGHT,
  MCP_VIEW_MAX_HEIGHT,
  mcpViewStyleVariables,
  type McpToolResult,
  type McpViewBridge,
} from "@/lib/mcp-views";
import { usePageTheme } from "@/lib/page-theme";

/**
 * A view an MCP tool returned, in its frame. Fleet serves it sandboxed (an opaque origin, no cookies) under a policy
 * from the domains its server declared; this side speaks the MCP Apps bridge with it. Under a call it starts 320 px
 * tall and may grow to 560; in the side panel it fills the tab.
 */
const props = defineProps<{
  sessionId: string;
  view: McpViewInfo;
  toolInput: Record<string, unknown>;
  toolResult: McpToolResult;
  /** Names the frame for screen readers: "<server> view". */
  title: string;
  place: "inline" | "panel";
}>();

const machine = useMachineTarget();
const theme = usePageTheme();
const frame = useTemplateRef<HTMLIFrameElement>("frame");
const height = shallowRef(MCP_VIEW_HEIGHT);
const address = computed(() => apiUrlOn(machine.connection, props.view.path));

function hostContext(): Record<string, unknown> {
  return {
    theme: theme.value.appearance,
    styles: { variables: mcpViewStyleVariables(theme.value) },
    displayMode: "inline",
    availableDisplayModes: ["inline"],
    containerDimensions: props.place === "inline"
      ? { width: frame.value?.clientWidth ?? 0, maxHeight: MCP_VIEW_MAX_HEIGHT }
      : { width: frame.value?.clientWidth ?? 0, height: frame.value?.clientHeight ?? 0 },
    platform: "web",
    locale: navigator.language,
  };
}

// Made before the frame loads: a view starts talking while its document is still parsing, before `load` fires. A
// document the frame loads again starts over with its own initialize.
let bridge: McpViewBridge | null = createMcpViewBridge({
  send: (message) => frame.value?.contentWindow?.postMessage(message, "*"),
  host: {
    callTool: (name, args) => callMcpViewTool(machine, props.sessionId, props.view.viewId, name, args),
    readResource: (uri) => readMcpViewResource(machine, props.sessionId, props.view.viewId, uri),
    openLink: (url) => window.open(url, "_blank", "noopener,noreferrer"),
    resize: (reported) => {
      if (props.place === "inline") height.value = inlineViewHeight(reported);
    },
    hostContext,
  },
  toolInput: props.toolInput,
  toolResult: props.toolResult,
  readOnly: !props.view.live,
  hostVersion: import.meta.env.VITE_APP_VERSION ?? "dev",
});

function onMessage(event: MessageEvent): void {
  // Only this view's own frame, which the sandbox keeps at an opaque origin.
  if (!frame.value?.contentWindow || event.source !== frame.value.contentWindow || event.origin !== "null") return;
  bridge?.receive(event.data);
}

watch(theme, () => bridge?.contextChanged());

onMounted(() => window.addEventListener("message", onMessage));
onBeforeUnmount(() => {
  window.removeEventListener("message", onMessage);
  bridge?.teardown();
  bridge = null;
});
</script>

<template>
  <iframe
    ref="frame"
    :src="address"
    :title="title"
    :style="place === 'inline' ? { height: `${height}px` } : undefined"
    class="mcp-view-frame"
    :class="{ 'mcp-view-frame--panel': place === 'panel', 'mcp-view-frame--border': view.prefersBorder }"
    sandbox="allow-scripts allow-forms"
    referrerpolicy="no-referrer"
    data-testid="mcp-view-frame"
  />
</template>

<style scoped>
.mcp-view-frame {
  display: block;
  width: 100%;
  border: 0;
  border-radius: var(--radius-btn);
  background: transparent;
  color-scheme: normal;
}

.mcp-view-frame--border {
  border: 1px solid var(--border);
}

.mcp-view-frame--panel {
  flex: 1;
  min-height: 0;
  height: 100%;
}
</style>
