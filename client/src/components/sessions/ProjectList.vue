<script setup lang="ts">
import { shallowRef } from "vue";
import { Pin } from "lucide-vue-next";
import type { ProjectResponse } from "@/api/client";
import { Button } from "@/components/ui/button";
import { formatCount } from "@/lib/format";
import { PINNED_GROUP_ID } from "@/lib/session-project-groups";
import { SCRATCH_PROJECT_KEY } from "@/lib/session-tree";
import ProjectListRow from "./ProjectListRow.vue";

/**
 * The top of the sidebar: the live machine's projects, one line each. A row says one thing on the right and only when
 * it matters: what's waiting on you, else what's running. Picking one shows its sessions in the tree below. A session
 * dragged onto a project moves there; onto Pinned, it's pinned.
 */
const props = defineProps<{
  projects: readonly ProjectResponse[];
  selected: string | null;
  /** Pinned sessions, any project; the Pinned entry shows while there are some, or while a session is dragged. */
  pinnedCount: number;
  dragging: boolean;
}>();

const emit = defineEmits<{
  select: [key: string];
  /** A session dropped on a project (its id) or on Pinned (`PINNED_GROUP_ID`). */
  dropSession: [key: string];
  /** A project's ⋯ → New session. */
  newSession: [projectId: string];
  /** A project was renamed or deleted. */
  changed: [];
}>();

const dropTarget = shallowRef<string | null>(null);

function accepts(event: DragEvent): boolean {
  return props.dragging || Boolean(event.dataTransfer?.types.includes("application/weave-session-id"));
}

function onDragOver(event: DragEvent, key: string): void {
  // Ungrouped is where old sessions are, not a project a session can be moved into.
  if (key === SCRATCH_PROJECT_KEY || !accepts(event)) return;
  event.preventDefault();
  if (event.dataTransfer) event.dataTransfer.dropEffect = "move";
  dropTarget.value = key;
}

function onDragLeave(key: string): void {
  if (dropTarget.value === key) dropTarget.value = null;
}

function onDrop(event: DragEvent, key: string): void {
  dropTarget.value = null;
  if (key === SCRATCH_PROJECT_KEY || !accepts(event)) return;
  event.preventDefault();
  emit("dropSession", key);
}
</script>

<template>
  <nav
    class="project-list"
    aria-label="Projects"
    data-testid="project-list"
  >
    <Button
      v-if="pinnedCount > 0 || dragging"
      variant="ghost"
      class="project-list__row"
      :class="{ 'project-list__row--picked': selected === PINNED_GROUP_ID, 'project-list__row--drop': dropTarget === PINNED_GROUP_ID }"
      :aria-current="selected === PINNED_GROUP_ID ? 'true' : undefined"
      :title="`${formatCount(pinnedCount)} pinned`"
      data-testid="project-list-pinned"
      @click="emit('select', PINNED_GROUP_ID)"
      @dragover="onDragOver($event, PINNED_GROUP_ID)"
      @dragleave="onDragLeave(PINNED_GROUP_ID)"
      @drop="onDrop($event, PINNED_GROUP_ID)"
    >
      <Pin
        class="project-list__icon"
        aria-hidden="true"
      />
      <span class="project-list__name">Pinned</span>
    </Button>

    <ProjectListRow
      v-for="project in projects"
      :key="project.id"
      :project="project"
      :picked="selected === project.id"
      :drop-over="dropTarget === project.id"
      @select="emit('select', project.id)"
      @new-session="emit('newSession', project.id)"
      @changed="emit('changed')"
      @dragover="onDragOver($event, project.id)"
      @dragleave="onDragLeave(project.id)"
      @drop="onDrop($event, project.id)"
    />
  </nav>
</template>

<style scoped>
.project-list {
  /* The same corner as a session row. */
  --row-radius: calc(var(--radius-btn) - 2px);
  display: flex;
  flex-direction: column;
  gap: 1px;
  padding: 2px 0;
}

/* The Pinned row looks like a project's (ProjectListRow shares these values). */
.project-list__row {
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

.project-list__row--picked,
.project-list__row--picked:hover {
  background: color-mix(in srgb, var(--text) 10%, transparent);
  font-weight: 500;
}

.project-list__row--drop {
  outline: 2px dashed var(--accent);
  outline-offset: -2px;
}

.project-list__icon {
  width: 14px;
  height: 14px;
  flex-shrink: 0;
  color: var(--muted);
}

.project-list__name {
  flex: 1;
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
</style>
