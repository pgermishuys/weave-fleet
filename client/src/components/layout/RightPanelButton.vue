<script setup lang="ts">
import { computed } from "vue";
import { PanelRight } from "lucide-vue-next";
import { Button } from "@/components/ui/button";
import { useRightPanelAttention } from "@/composables/use-right-panel-attention";
import { useSidebarMobile } from "@/composables/use-sidebar-mobile";
import { formatShortcut } from "@/lib/keybinding-utils";
import { useKeybindingsStore } from "@/stores/keybindings";

/**
 * The session header's panel button, last among its actions: shows or hides the right panel, a column on a wide
 * window and a sheet on a phone or a narrow one. A dot says the agent opened or updated something while it was closed,
 * or that a linked pull request needs you.
 */
const props = defineProps<{ sessionId: string }>();

const { rightPanelAsSheet, isRightPanelVisible, toggleRightPanel } = useSidebarMobile();
const keybindings = useKeybindingsStore();
const { attention, prNeedsYou } = useRightPanelAttention(() => props.sessionId);

const isMac = typeof navigator !== "undefined" && navigator.platform.toUpperCase().includes("MAC");
const label = computed(() => {
  const binding = keybindings.bindingFor("toggle-right-panel")?.globalShortcut;
  const shortcut = binding ? ` (${formatShortcut(binding, isMac)})` : "";
  return `${isRightPanelVisible.value ? "Hide" : "Show"} panel${shortcut}`;
});
const dotLabel = computed(() => (prNeedsYou.value ? "A linked pull request needs attention" : "Something new in the panel"));
</script>

<template>
  <Button
    variant="toolbar-icon"
    size="toolbar"
    class="right-panel-button"
    data-testid="right-panel-toggle"
    :aria-label="label"
    :title="label"
    :aria-haspopup="rightPanelAsSheet ? 'dialog' : undefined"
    :aria-expanded="isRightPanelVisible"
    @click="toggleRightPanel"
  >
    <PanelRight aria-hidden="true" />
    <span
      v-if="attention"
      class="right-panel-button__dot"
      role="img"
      :aria-label="dotLabel"
      data-testid="right-panel-dot"
    />
  </Button>
</template>

<style scoped>
.right-panel-button {
  position: relative;
}

.right-panel-button[aria-expanded="true"] {
  background-color: color-mix(in srgb, var(--text) 9%, transparent);
  color: var(--text);
}

.right-panel-button__dot {
  position: absolute;
  top: 5px;
  right: 5px;
  width: 6px;
  height: 6px;
  border-radius: 50%;
  background: var(--accent);
  box-shadow: 0 0 0 2px var(--panel-bg);
}
</style>
