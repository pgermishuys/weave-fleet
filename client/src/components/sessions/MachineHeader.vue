<script setup lang="ts">
import { computed } from "vue";
import { ChevronDown, FolderPlus, Monitor, Plus } from "lucide-vue-next";
import { Tooltip, TooltipContent, TooltipProvider, TooltipTrigger } from "@/components/ui/tooltip";
import type { MachineDiagnosis } from "@/lib/machine-diagnosis";
import {
  ContextMenu,
  ContextMenuContent,
  ContextMenuItem,
  ContextMenuSeparator,
  ContextMenuTrigger,
} from "@/components/ui/context-menu";

/**
 * A machine's heading in the sessions list. Machines get coral, a colour of their own, so where a session runs
 * never competes with its status colours. With `menu`, right-clicking it offers a new session and a new project there
 * and, for a machine that isn't live, Work here.
 */
const props = withDefaults(defineProps<{
  name: string;
  /** The machine the app is working in. */
  live?: boolean;
  /** Can't be reached right now; its rows are the last ones it returned. */
  unreachable?: boolean;
  /** Short note on the right: "4s ago", "unreachable". */
  note?: string | null;
  /** Why the machine isn't answering, when Fleet knows: shown when hovering the note. */
  why?: MachineDiagnosis | null;
  /** Collapsible groups show a chevron and report their state. */
  expanded?: boolean | null;
  /** Right-click offers New session and New project (and Work here on a machine that isn't live). */
  menu?: boolean;
}>(), { live: false, unreachable: false, note: null, why: null, expanded: null, menu: false });

const emit = defineEmits<{ toggle: []; newSession: []; newProject: []; workHere: [] }>();

const tag = computed(() => (props.expanded === null || props.expanded === undefined ? "div" : "button"));
</script>

<template>
  <ContextMenu>
    <ContextMenuTrigger
      as-child
      :disabled="!menu"
    >
      <component
        :is="tag"
        :type="tag === 'button' ? 'button' : undefined"
        class="machine-header"
        :class="{
          'machine-header--button': tag === 'button',
          'machine-header--collapsed': expanded === false,
        }"
        :aria-expanded="tag === 'button' ? expanded : undefined"
        data-testid="machine-header"
        :data-machine-live="live ? 'true' : undefined"
        @click="tag === 'button' && emit('toggle')"
      >
        <span
          class="machine-header__lead"
          aria-hidden="true"
        >
          <Monitor
            class="machine-header__icon"
            :class="{ 'machine-header__icon--down': unreachable }"
          />
          <ChevronDown
            v-if="tag === 'button'"
            class="machine-header__chevron"
          />
        </span>
        <span class="machine-header__name">{{ name }}</span>
        <TooltipProvider
          v-if="note && why"
          :delay-duration="150"
        >
          <Tooltip>
            <TooltipTrigger as-child>
              <span
                class="machine-header__note machine-header__note--down"
                data-testid="machine-header-note"
              >{{ note }}</span>
            </TooltipTrigger>
            <TooltipContent
              side="bottom"
              class="max-w-64"
            >
              <p class="font-medium">
                {{ why.headline }}
              </p>
              <p>{{ why.try }}</p>
            </TooltipContent>
          </Tooltip>
        </TooltipProvider>
        <span
          v-else-if="note"
          class="machine-header__note"
          :class="{ 'machine-header__note--down': unreachable }"
          data-testid="machine-header-note"
        >{{ note }}</span>
      </component>
    </ContextMenuTrigger>

    <ContextMenuContent
      v-if="menu"
      class="w-64"
      data-testid="machine-menu"
    >
      <ContextMenuItem
        :disabled="unreachable && !live"
        data-testid="machine-menu-new-session"
        @select="emit('newSession')"
      >
        <Plus class="size-3.5" />
        <template v-if="live">
          New session
        </template>
        <span
          v-else
          class="machine-header__menu-label"
        >New session on <span class="machine-header__menu-name">{{ name }}</span></span>
      </ContextMenuItem>
      <ContextMenuItem
        :disabled="unreachable && !live"
        data-testid="machine-menu-new-project"
        @select="emit('newProject')"
      >
        <FolderPlus class="size-3.5" />
        <template v-if="live">
          New project
        </template>
        <span
          v-else
          class="machine-header__menu-label"
        >New project on <span class="machine-header__menu-name">{{ name }}</span></span>
      </ContextMenuItem>

      <template v-if="!live">
        <ContextMenuSeparator />
        <ContextMenuItem
          data-testid="machine-menu-work-here"
          @select="emit('workHere')"
        >
          <Monitor class="size-3.5" />
          Work here
        </ContextMenuItem>
      </template>
    </ContextMenuContent>
  </ContextMenu>
</template>

<style scoped>
.machine-header {
  width: 100%;
  min-height: 28px;
  display: flex;
  align-items: center;
  gap: 7px;
  margin-top: 6px;
  padding: 0 10px 0 8px;
  border: 0;
  border-radius: var(--radius-btn);
  background: transparent;
  color: var(--text);
  text-align: left;
  font: inherit;
}

.machine-header--button {
  cursor: pointer;
  transition: background var(--transition);
}

.machine-header--button:hover,
.machine-header[data-state="open"] {
  background: color-mix(in srgb, var(--text) 5%, transparent);
}

.machine-header--button:hover /* The menu teleports out of the header, so its label is styled globally. One line; a long name is cut short. */
:global(.machine-header__menu-label) {
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

:global(.machine-header__menu-name) {
  font-family: var(--font-mono, ui-monospace, monospace);
  font-size: 0.82143rem;
  font-weight: 600;
}

.machine-header__name {
  color: var(--coral-text);
}

.machine-header--button:focus-visible {
  outline: 2px solid var(--accent);
  outline-offset: -2px;
}

/* A machine leads with its icon (red while it can't be reached); hovering or focusing the heading swaps it for the chevron. */
.machine-header__lead {
  display: grid;
  place-items: center;
  width: 14px;
  height: 14px;
  flex-shrink: 0;
}

.machine-header__icon,
.machine-header__chevron {
  grid-area: 1 / 1;
  width: 14px;
  height: 14px;
  color: var(--muted);
}

.machine-header__icon--down {
  color: var(--error);
}

.machine-header__chevron {
  opacity: 0;
  transition: transform var(--transition), opacity var(--transition);
}

.machine-header--collapsed .machine-header__chevron {
  transform: rotate(-90deg);
}

.machine-header--button:focus-visible .machine-header__icon {
  opacity: 0;
}

.machine-header--button:focus-visible .machine-header__chevron {
  opacity: 1;
}

@media (hover: hover) {
  .machine-header--button:hover .machine-header__icon {
    opacity: 0;
  }

  .machine-header--button:hover .machine-header__chevron {
    opacity: 1;
  }
}

.machine-header__name {
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  font-family: var(--font-mono, ui-monospace, monospace);
  font-size: 0.82143rem;
  font-weight: 600;
  letter-spacing: 0.02em;
  transition: color var(--transition);
}

.machine-header__note {
  margin-left: auto;
  flex-shrink: 0;
  font-size: 0.78571rem;
  color: color-mix(in srgb, var(--muted) 80%, transparent);
  font-variant-numeric: tabular-nums;
}

.machine-header__note--down {
  color: var(--error-text);
}
</style>
