<script setup lang="ts">
import ModPaneOff from "@/components/mods/ModPaneOff.vue";

/**
 * A canvas of a kind a mod declares, while that mod is off: the server keeps its state, and Turn on is the same switch as
 * Settings → Skills & tools → Mods. When the mod is on again its own tab takes this one's place.
 */
defineProps<{ sessionId: string; mod: string; title: string }>();
</script>

<template>
  <div
    class="mod-kind-off"
    data-testid="mod-kind-off"
  >
    <ModPaneOff
      :session-id="sessionId"
      :mod="mod"
      what="canvas"
    />
  </div>
</template>

<style scoped>
.mod-kind-off {
  flex: 1;
  min-height: 0;
  overflow: auto;
  padding: 12px;
}
</style>
