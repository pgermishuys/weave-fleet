<script setup lang="ts">
import { computed } from "vue";
import DeclaredCanvas from "@/components/canvas/DeclaredCanvas.vue";
import ModKindOff from "@/components/canvas/ModKindOff.vue";
import ModKindPaneCanvas from "@/components/canvas/ModKindPaneCanvas.vue";
import { modCanvasKinds } from "@/lib/canvas-registry";
import type { DeclaredCanvasData } from "@/lib/declared-canvas";

/**
 * The tab of a canvas of a kind a mod declares. One component for every state of the kind, so the tab stays mounted when the mod
 * is turned off or on: it draws the mod's frame, the mod's Pane hook, or "<mod> is off", by what the mod declares right now.
 */
const props = defineProps<{
  sessionId: string;
  canvasId: string;
  /** The kind's id, `mod:{mod}:{id}`. */
  kind: string;
  mod: string;
  version: number;
  data: DeclaredCanvasData;
}>();

const declared = computed(() => modCanvasKinds.value.find((kind) => kind.id === props.kind));
</script>

<template>
  <ModKindOff
    v-if="!declared"
    :session-id="sessionId"
    :mod="mod"
    :title="data.title"
  />
  <ModKindPaneCanvas
    v-else-if="declared.view === 'pane'"
    :session-id="sessionId"
    :canvas-id="canvasId"
    :mod="mod"
    :kind="declared.localId ?? kind"
    :title="data.title"
    :version="version"
    :state="data.state"
  />
  <DeclaredCanvas
    v-else
    :session-id="sessionId"
    :canvas-id="canvasId"
    :kind="kind"
    :version="version"
    :data="data"
  />
</template>
