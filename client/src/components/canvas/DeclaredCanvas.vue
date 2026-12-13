<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from "vue";
import { appendDraftText } from "@/composables/use-draft-state";
import { apiUrlOn } from "@/lib/api-client";
import {
  canvasStateMessage,
  clearAttention,
  declaredFrameAddress,
  noteAttention,
  readCanvasMessage,
  writeDeclaredCanvas,
  writeResultMessage,
  type DeclaredCanvasData,
} from "@/lib/declared-canvas";
import { useMachineTarget } from "@/lib/machine-target";
import { pageFrameName, pageThemeMessage, usePageTheme } from "@/lib/page-theme";
import { runSessionCommand } from "@/lib/session-commands";
import { serverCanvasTabId } from "@/stores/canvases";

/**
 * A canvas of a declared kind (Plan): its package's page in a sandboxed frame, with no Fleet origin, so it can't read
 * Fleet's cookies or call Fleet as the user. The state lives on the server. This tab sends it to the frame (on hello and on
 * every change), writes the frame's patches as the user, and passes on the little else the SDK can say: text for the
 * composer, a dot on the tab. It reads only messages from its own frame.
 */
const props = defineProps<{
  sessionId: string;
  canvasId: string;
  kind: string;
  version: number;
  data: DeclaredCanvasData;
}>();

const machine = useMachineTarget();
const frame = ref<HTMLIFrameElement | null>(null);
const address = computed(() => apiUrlOn(machine.connection, declaredFrameAddress(props.kind)));
const theme = usePageTheme();
const frameName = computed(() => pageFrameName("tab", theme.value));
const tabId = computed(() => serverCanvasTabId(props.canvasId));
// The frame has said hello: it's ready for state. Until then a change would be lost.
const ready = ref(false);

function post(message: unknown): void {
  frame.value?.contentWindow?.postMessage(message, "*");
}

function sendState(): void {
  post(canvasStateMessage(props.data.state, props.version, props.data.by, true));
}

watch(() => [props.version, props.data] as const, () => {
  if (ready.value) sendState();
});
watch(theme, () => post(pageThemeMessage(theme.value)));

async function onMessage(event: MessageEvent): Promise<void> {
  // Only this tab's own frame, which the sandbox keeps at an opaque origin.
  if (!frame.value?.contentWindow || event.source !== frame.value.contentWindow || event.origin !== "null") return;
  const message = readCanvasMessage(event.data);
  if (!message) return;

  switch (message.type) {
    case "fleet:canvas-hello":
      ready.value = true;
      sendState();
      return;
    case "fleet:canvas-write":
      post(writeResultMessage(message.id, await writeDeclaredCanvas(machine, props.sessionId, props.canvasId, message.patch, message.ifVersion)));
      return;
    case "fleet:canvas-reply":
      appendDraftText(props.sessionId, message.text);
      runSessionCommand("focus-prompt", props.sessionId);
      return;
    case "fleet:canvas-attention":
      noteAttention(tabId.value, message.label);
      return;
  }
}

onMounted(() => {
  window.addEventListener("message", onMessage);
  clearAttention(tabId.value);
});
onBeforeUnmount(() => window.removeEventListener("message", onMessage));
</script>

<template>
  <div class="declared-canvas">
    <iframe
      ref="frame"
      :src="address"
      :name="frameName"
      :title="data.title"
      class="declared-canvas__frame"
      sandbox="allow-scripts allow-forms allow-popups allow-popups-to-escape-sandbox allow-modals allow-downloads"
      referrerpolicy="no-referrer"
      data-testid="declared-canvas-frame"
      @load="post(pageThemeMessage(theme))"
    />
  </div>
</template>

<style scoped>
.declared-canvas {
  width: 100%;
  height: 100%;
  min-height: 0;
}

.declared-canvas__frame {
  display: block;
  width: 100%;
  height: 100%;
  border: 0;
  background: var(--main-bg);
}
</style>
