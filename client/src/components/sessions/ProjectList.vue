<script setup lang="ts">
import { shallowRef } from "vue";
import { Pin } from "lucide-vue-next";
import type { ProjectResponse } from "@/api/client";
import { Button } from "@/components/ui/button";
import { RelativeTime } from "@/components/ui/relative-time";
import { formatCount } from "@/lib/format";
import { PINNED_GROUP_ID } from "@/lib/session-project-groups";
import { SCRATCH_PROJECT_KEY } from "@/lib/session-tree";

/**
 * The top of the sidebar: the live machine's projects, one line each, with what's working or waiting in it and how
 * many sessions the user started there. Picking one shows its sessions in the tree below. A session dragged onto a
 * project moves there; onto Pinned, it's pinned.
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
}>();

const dropTarget = shallowRef<string | null>(null);

function sessionsLabel(project: ProjectResponse): string {
  const count = project.rootCount ?? project.sessionCount;
  return `${formatCount(count)} ${count === 1 ? "session" : "sessions"}`;
}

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
      data-testid="project-list-pinned"
      @click="emit('select', PINNED_GROUP_ID)"
      @dragover="onDragOver($event, PINNED_GROUP_ID)"
      @dragleave="onDragLeave(PINNED_GROUP_ID)"
      @drop="onDrop($event, PINNED_GROUP_ID)"
    >
      <Pin
        class="project-list__pin"
        aria-hidden="true"
      />
      <span class="project-list__name">Pinned</span>
      <span class="project-list__count">{{ formatCount(pinnedCount) }}</span>
    </Button>

    <Button
      v-for="project in projects"
      :key="project.id"
      variant="ghost"
      class="project-list__row"
      :class="{ 'project-list__row--picked': selected === project.id, 'project-list__row--drop': dropTarget === project.id }"
      :aria-current="selected === project.id ? 'true' : undefined"
      :title="sessionsLabel(project)"
      :data-project-id="project.id"
      data-testid="project-list-row"
      @click="emit('select', project.id)"
      @dragover="onDragOver($event, project.id)"
      @dragleave="onDragLeave(project.id)"
      @drop="onDrop($event, project.id)"
    >
      <span class="project-list__name">{{ project.name }}</span>
      <span
        v-if="project.waitingCount"
        class="rounded-full project-list__pill project-list__pill--waiting"
        :aria-label="`${project.waitingCount} waiting on you`"
      >{{ formatCount(project.waitingCount) }} need{{ project.waitingCount === 1 ? "s" : "" }} you</span>
      <span
        v-if="project.liveCount"
        class="rounded-full project-list__pill project-list__pill--working"
        :aria-label="`${project.liveCount} working`"
      ><i aria-hidden="true" />{{ formatCount(project.liveCount) }}</span>
      <RelativeTime
        v-if="!project.liveCount && !project.waitingCount && project.lastActivityAt"
        class="project-list__when"
        :at="project.lastActivityAt"
        compact
      />
      <span class="project-list__count">{{ formatCount(project.rootCount ?? project.sessionCount) }}</span>
    </Button>
  </nav>
</template>

<style scoped>
.project-list {
  display: flex;
  flex-direction: column;
  gap: 1px;
  padding: 2px 0;
}

.project-list__row {
  width: 100%;
  height: auto;
  min-height: 28px;
  justify-content: flex-start;
  gap: 8px;
  padding: 3px 10px 3px 8px;
  border-radius: var(--radius-btn);
  color: var(--text);
  font-weight: 500;
  text-align: left;
  transition: background var(--transition), color var(--transition);
}

.project-list__row--picked,
.project-list__row--picked:hover {
  background: var(--accent-dim);
  color: var(--accent-text);
}

.project-list__row--drop {
  outline: 2px dashed var(--accent);
  outline-offset: -2px;
}

.project-list__pin {
  width: 12px;
  height: 12px;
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

.project-list__pill {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  flex-shrink: 0;
  padding: 0 6px;
  font-size: 0.78571rem;
  font-weight: 500;
  font-variant-numeric: tabular-nums;
}

.project-list__pill--waiting {
  color: var(--status-waiting-text);
  background: color-mix(in srgb, var(--status-waiting) 14%, transparent);
}

.project-list__pill--working {
  color: var(--running-text);
  background: color-mix(in srgb, var(--running) 12%, transparent);
}

.project-list__pill--working i {
  width: 6px;
  height: 6px;
  border-radius: 50%;
  background: var(--running);
}

.project-list__when,
.project-list__count {
  flex-shrink: 0;
  color: color-mix(in srgb, var(--text) var(--row-meta), transparent);
  font-size: 0.78571rem;
  font-weight: 400;
  font-variant-numeric: tabular-nums;
}

.project-list__row--picked .project-list__count,
.project-list__row--picked .project-list__when {
  color: inherit;
}
</style>
