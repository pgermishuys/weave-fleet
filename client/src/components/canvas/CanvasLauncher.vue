<script setup lang="ts">
import { computed } from "vue";
import { SquareTerminal } from "lucide-vue-next";
import { Button } from "@/components/ui/button";
import ModDraftMark from "@/components/mods/ModDraftMark.vue";
import type { CanvasLauncher } from "@/composables/use-canvas-launcher";
import { formatShortcut } from "@/lib/keybinding-utils";
import { useAppShellStore } from "@/stores/app-shell";
import { useKeybindingsStore } from "@/stores/keybindings";
import { useTerminalsStore } from "@/stores/terminals";

/**
 * The right panel when it's open and has nothing in it: the list the tab bar's + menu holds, as the panel's body, with
 * Terminal added where Fleet has terminals on. Picking a row opens it as a tab.
 */
const props = defineProps<{ sessionId: string; launcher: CanvasLauncher }>();

const terminals = useTerminalsStore();
const appShell = useAppShellStore();
const keybindings = useKeybindingsStore();

const isMac = typeof navigator !== "undefined" && navigator.platform.toUpperCase().includes("MAC");
const terminalShortcut = computed(() => {
  const binding = keybindings.bindingFor("toggle-terminal")?.globalShortcut;
  return binding ? formatShortcut(binding, isMac) : undefined;
});

// Terminal sits after the built-in canvases and Browser…, in the first group.
const groups = computed(() => props.launcher.groups.value);
</script>

<template>
  <div
    class="canvas-launcher"
    data-testid="canvas-launcher"
  >
    <div class="canvas-launcher__list">
      <section
        v-for="group in groups"
        :key="group.id"
        class="canvas-launcher__group"
        :aria-label="group.label"
      >
        <h3
          v-if="group.id !== 'built-in'"
          class="canvas-launcher__heading"
        >
          {{ group.label }}
        </h3>
        <Button
          v-for="item in group.items"
          :key="item.key"
          variant="ghost"
          class="canvas-launcher__row"
          :data-testid="item.testId ? item.testId.replace('canvas-picker', 'canvas-launcher') : `canvas-launcher-${item.key}`"
          @click="item.select()"
        >
          <component
            :is="item.icon"
            :size="16"
            aria-hidden="true"
          />
          <span class="canvas-launcher__label">{{ item.label }}</span>
          <ModDraftMark v-if="item.draft" />
          <span
            v-if="item.hint"
            class="canvas-launcher__hint"
            :class="{ 'canvas-launcher__hint--name': item.hintIsName }"
          >{{ item.hint }}</span>
        </Button>
        <Button
          v-if="group.id === 'built-in' && appShell.config.terminalEnabled"
          variant="ghost"
          class="canvas-launcher__row"
          data-testid="canvas-launcher-terminal"
          @click="terminals.setOpen(props.sessionId, true)"
        >
          <SquareTerminal
            :size="16"
            aria-hidden="true"
          />
          <span class="canvas-launcher__label">Terminal</span>
          <span
            v-if="terminalShortcut"
            class="canvas-launcher__hint"
          >{{ terminalShortcut }}</span>
        </Button>
      </section>
    </div>
  </div>
</template>

<style scoped>
.canvas-launcher {
  flex: 1;
  min-height: 0;
  overflow-y: auto;
  display: flex;
  justify-content: center;
  padding: 32px 16px;
}

.canvas-launcher__list {
  width: 100%;
  max-width: 280px;
  display: flex;
  flex-direction: column;
  gap: 2px;
}

.canvas-launcher__group {
  display: flex;
  flex-direction: column;
  gap: 2px;
}

.canvas-launcher__heading {
  margin: 12px 0 4px;
  padding: 0 8px;
  font-size: 11px;
  font-weight: 600;
  color: var(--muted);
}

.canvas-launcher__row {
  height: 32px;
  width: 100%;
  justify-content: flex-start;
  gap: 8px;
  padding: 0 8px;
  font-size: 13px;
  font-weight: 400;
  color: var(--text);
}

.canvas-launcher__label {
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.canvas-launcher__hint {
  margin-left: auto;
  padding-left: 12px;
  font-size: 11.5px;
  color: var(--muted);
  white-space: nowrap;
}

.canvas-launcher__hint--name {
  flex-shrink: 1000;
  min-width: calc(3ch + 12px);
  overflow: hidden;
  text-overflow: ellipsis;
}
</style>
