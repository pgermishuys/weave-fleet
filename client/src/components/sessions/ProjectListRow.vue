<script setup lang="ts">
import { computed, shallowRef } from "vue";
import { Ellipsis, Folder, MessageCircleQuestion, Pencil, Plus, Trash2 } from "lucide-vue-next";
import type { ProjectResponse } from "@/api/client";
import { Button } from "@/components/ui/button";
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from "@/components/ui/dropdown-menu";
import { useDeleteProject, useUpdateProject, type DeleteProjectMode } from "@/composables/use-session-actions";
import { formatCount, formatDateTime, formatRelative } from "@/lib/format";
import { SCRATCH_PROJECT_KEY } from "@/lib/session-tree";
import ConfirmDeleteProjectDialog from "./ConfirmDeleteProjectDialog.vue";
import InlineEdit from "./InlineEdit.vue";
import StatusGlyph from "./StatusGlyph.vue";

/**
 * One project in the sidebar's project list: a folder and the name, and one slot on the right that only says
 * something when it matters (waiting on you, else running). The total and the last activity are in the tooltip. While
 * the row is hovered or focused the folder becomes its ⋯ menu.
 */
const props = defineProps<{
  project: ProjectResponse;
  picked: boolean;
  /** A session is being dragged over it. */
  dropOver: boolean;
}>();

const emit = defineEmits<{
  select: [];
  newSession: [];
  changed: [];
}>();

/** Ungrouped is where old sessions are; it can't be renamed, deleted or started in. */
const hasMenu = computed(() => props.project.id !== SCRATCH_PROJECT_KEY && props.project.type !== "scratch");

const waiting = computed(() => props.project.waitingCount ?? 0);
const running = computed(() => props.project.liveCount ?? 0);
const slot = computed<"waiting" | "running" | null>(() => (waiting.value > 0 ? "waiting" : running.value > 0 ? "running" : null));
const slotLabel = computed(() => (slot.value === "waiting"
  ? `${formatCount(waiting.value)} waiting on you`
  : slot.value === "running" ? `${formatCount(running.value)} running` : ""));

const tooltip = computed(() => {
  const total = props.project.rootCount ?? props.project.sessionCount;
  const lines = [props.project.name, `${formatCount(total)} ${total === 1 ? "session" : "sessions"}`];
  const at = props.project.lastActivityAt;
  if (at) lines.push(`Last active ${formatRelative(at)} (${formatDateTime(at)})`);
  return lines.join("\n");
});

const { updateProject, isUpdating } = useUpdateProject();
const { deleteProject, isDeleting } = useDeleteProject();
const renaming = shallowRef(false);
const deleteOpen = shallowRef(false);

async function commitRename(next: string): Promise<void> {
  renaming.value = false;
  const name = next.trim();
  if (!name || name === props.project.name) return;
  try {
    await updateProject(props.project.id, { name, description: null });
    emit("changed");
  } catch {
    // The mutation composable keeps the error.
  }
}

async function confirmDelete(mode: DeleteProjectMode): Promise<void> {
  try {
    await deleteProject(props.project.id, mode);
    deleteOpen.value = false;
    emit("changed");
  } catch {
    // The mutation composable keeps the error.
  }
}
</script>

<template>
  <div
    class="project-row"
    :class="{ 'project-row--picked': picked, 'project-row--drop': dropOver }"
  >
    <div
      v-if="renaming"
      class="project-row__edit"
    >
      <Folder
        class="project-row__icon"
        aria-hidden="true"
      />
      <InlineEdit
        :initial-value="project.name"
        :disabled="isUpdating"
        placeholder="Project name"
        @cancel="renaming = false"
        @commit="commitRename"
      />
    </div>
    <template v-else>
      <Button
        variant="ghost"
        class="project-row__button"
        :aria-current="picked ? 'true' : undefined"
        :title="tooltip"
        :data-project-id="project.id"
        data-testid="project-list-row"
        @click="emit('select')"
      >
        <Folder
          class="project-row__icon"
          aria-hidden="true"
        />
        <span class="project-row__name">{{ project.name }}</span>
        <span
          v-if="slot"
          class="project-row__slot"
          :class="`project-row__slot--${slot}`"
          :data-slot="slot"
          data-testid="project-slot"
        >
          <MessageCircleQuestion
            v-if="slot === 'waiting'"
            aria-hidden="true"
          />
          <StatusGlyph
            v-else
            status="active"
            :label="slotLabel"
            aria-hidden="true"
          />
          <span aria-hidden="true">{{ formatCount(slot === "waiting" ? waiting : running) }}</span>
          <span class="sr-only">{{ slotLabel }}</span>
        </span>
      </Button>
      <DropdownMenu v-if="hasMenu">
        <DropdownMenuTrigger as-child>
          <Button
            variant="toolbar-icon"
            size="toolbar"
            class="project-row__more"
            :aria-label="`More actions for ${project.name}`"
            title="More"
            data-testid="project-row-more"
          >
            <Ellipsis aria-hidden="true" />
          </Button>
        </DropdownMenuTrigger>
        <DropdownMenuContent
          align="start"
          class="w-48"
        >
          <DropdownMenuItem @select="emit('newSession')">
            <Plus class="size-3.5" />
            New session
          </DropdownMenuItem>
          <DropdownMenuSeparator />
          <DropdownMenuItem @select="renaming = true">
            <Pencil class="size-3.5" />
            Rename
          </DropdownMenuItem>
          <DropdownMenuItem
            variant="destructive"
            @select="deleteOpen = true"
          >
            <Trash2 class="size-3.5" />
            Delete…
          </DropdownMenuItem>
        </DropdownMenuContent>
      </DropdownMenu>
    </template>

    <ConfirmDeleteProjectDialog
      v-if="hasMenu"
      v-model:open="deleteOpen"
      :project-name="project.name"
      :session-count="project.sessionCount"
      :is-deleting="isDeleting"
      @confirm="confirmDelete"
    />
  </div>
</template>

<style scoped>
.project-row {
  --row-radius: calc(var(--radius-btn) - 2px);
  position: relative;
  border-radius: var(--row-radius);
}

.project-row__button {
  width: 100%;
  height: 32px;
  justify-content: flex-start;
  gap: 8px;
  padding: 0 8px;
  border-radius: var(--row-radius);
  color: var(--text);
  font-size: 0.92857rem;
  font-weight: 400;
  text-align: left;
  transition: background var(--transition), color var(--transition);
}

.project-row--picked .project-row__button,
.project-row--picked .project-row__button:hover {
  background: color-mix(in srgb, var(--text) 10%, transparent);
  font-weight: 500;
}

.project-row--drop {
  outline: 2px dashed var(--accent);
  outline-offset: -2px;
}

.project-row__icon {
  width: 14px;
  height: 14px;
  flex-shrink: 0;
  color: var(--muted);
}

.project-row__edit {
  display: flex;
  align-items: center;
  gap: 8px;
  height: 32px;
  padding: 0 8px;
}

.project-row__name {
  flex: 1;
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

/* The one slot: only while something waits on you or runs. */
.project-row__slot {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  flex-shrink: 0;
  font-size: 0.85714rem;
  font-variant-numeric: tabular-nums;
}

.project-row__slot svg {
  width: 14px;
  height: 14px;
}

.project-row__slot--waiting {
  color: var(--status-waiting-text);
}

.project-row__slot--waiting svg {
  color: var(--status-waiting);
}

.project-row__slot--running {
  color: var(--running-text);
}

/* ⋯ sits over the folder: the icon's place doesn't change, so the name never shifts. */
.project-row__more {
  position: absolute;
  top: 50%;
  left: 4px;
  opacity: 0;
  pointer-events: none;
  transform: translateY(-50%);
}

.project-row__more svg {
  width: 16px;
  height: 16px;
}

.project-row__more:focus-visible,
.project-row__more[data-state="open"] {
  opacity: 1;
  pointer-events: auto;
}

@media (hover: hover) {
  .project-row:hover .project-row__more {
    opacity: 1;
    pointer-events: auto;
  }

  .project-row:hover .project-row__icon,
  .project-row:has(.project-row__more:focus-visible) .project-row__icon,
  .project-row:has(.project-row__more[data-state="open"]) .project-row__icon {
    visibility: hidden;
  }
}
</style>
