<script setup lang="ts">
import { computed, ref } from "vue";
import { ChevronRight } from "lucide-vue-next";
import { Button } from "@/components/ui/button";
import { EmptyState } from "@/components/ui/empty-state";
import { ErrorNote } from "@/components/ui/error-note";
import { Spinner } from "@/components/ui/spinner";
import { useContextBreakdown } from "@/composables/use-context-breakdown";
import { contextBreakdownNote, contextSegments, type ContextBreakdownItem } from "@/lib/context-breakdown";
import { formatTokens } from "@/lib/format";

/**
 * What fills the context, in the ring's popover: the bar split into setup, your messages, the agent's replies, tool
 * results and a summary, with the free space and the compact point, and a legend. Mounts with the popover, so it's
 * fetched only while the popover is open.
 */
const props = defineProps<{
  sessionId: string;
  /** Where the harness compacts, as a share of the window, for the tick. */
  compactsAtPercent: number | null;
  /** The session's harness, for the note under the legend. */
  harnessName?: string;
}>();

const emit = defineEmits<{
  /** An item was picked: the conversation should show its tool row. */
  jump: [item: ContextBreakdownItem];
}>();

const { breakdown, isLoading, error, reload } = useContextBreakdown(() => props.sessionId);
const segments = computed(() => (breakdown.value ? contextSegments(breakdown.value) : []));

const note = computed(() => (breakdown.value ? contextBreakdownNote(breakdown.value, props.harnessName) : ""));

/** The parts whose named rows are showing; Setup starts closed. */
const open = ref(new Set<string>());

function toggle(key: string): void {
  const next = new Set(open.value);
  if (!next.delete(key)) next.add(key);
  open.value = next;
}

function size(tokens: number, estimated: boolean): string {
  return `${estimated ? "about " : ""}${formatTokens(tokens)}`;
}

function percentLabel(percent: number): string {
  return percent > 0 && percent < 1 ? "<1%" : `${Math.round(percent)}%`;
}
</script>

<template>
  <section
    class="context-breakdown"
    aria-label="What fills the context"
    data-testid="context-breakdown"
  >
    <p class="context-breakdown__label">
      What fills the context
    </p>

    <div
      v-if="isLoading && !breakdown"
      class="context-breakdown__loading"
    >
      <Spinner
        size="sm"
        label="Loading what fills the context"
      />
    </div>
    <ErrorNote
      v-else-if="error"
      compact
      message="Couldn't load what fills the context."
      :reason="error"
      :retrying="isLoading"
      @retry="reload"
    />
    <EmptyState
      v-else-if="!breakdown"
      compact
      title="No context yet"
      description="It shows after the agent's first call."
    />
    <template v-else>
      <div
        class="context-breakdown__bar"
        aria-hidden="true"
      >
        <span
          v-for="segment in segments"
          :key="segment.key"
          class="context-breakdown__segment"
          :data-part="segment.key"
          :style="{ width: `${segment.percent}%` }"
        />
        <span
          v-if="compactsAtPercent !== null"
          class="context-breakdown__tick"
          :style="{ left: `${compactsAtPercent}%` }"
        />
      </div>
      <ul class="context-breakdown__list">
        <li
          v-for="segment in segments"
          :key="segment.key"
          :data-testid="`context-part-${segment.key}`"
        >
          <Button
            v-if="segment.rows.length"
            variant="ghost"
            class="context-breakdown__row context-breakdown__row--button"
            :aria-expanded="open.has(segment.key)"
            @click="toggle(segment.key)"
          >
            <span
              class="context-breakdown__dot"
              :data-part="segment.key"
              aria-hidden="true"
            />
            <span class="context-breakdown__name">
              {{ segment.name }}
              <ChevronRight
                class="context-breakdown__chevron"
                :class="{ 'context-breakdown__chevron--open': open.has(segment.key) }"
                aria-hidden="true"
              />
            </span>
            <span class="context-breakdown__size">{{ size(segment.tokens, segment.estimated) }}</span>
            <span class="context-breakdown__percent">{{ percentLabel(segment.percent) }}</span>
          </Button>
          <div
            v-else
            class="context-breakdown__row"
          >
            <span
              class="context-breakdown__dot"
              :data-part="segment.key"
              aria-hidden="true"
            />
            <span class="context-breakdown__name">{{ segment.name }}</span>
            <span class="context-breakdown__size">{{ size(segment.tokens, segment.estimated) }}</span>
            <span class="context-breakdown__percent">{{ percentLabel(segment.percent) }}</span>
          </div>
          <ul
            v-if="segment.rows.length && open.has(segment.key)"
            class="context-breakdown__subrows"
            :data-testid="`context-rows-${segment.key}`"
          >
            <li
              v-for="row in segment.rows"
              :key="row.name"
              class="context-breakdown__subrow"
            >
              <span class="context-breakdown__name">{{ row.name }}</span>
              <span class="context-breakdown__size">{{ formatTokens(row.tokens) }}</span>
            </li>
          </ul>
        </li>
      </ul>
      <div
        v-if="breakdown.items?.length"
        class="context-breakdown__items"
        data-testid="context-items"
      >
        <p class="context-breakdown__label">
          Biggest items
        </p>
        <ul class="context-breakdown__list">
          <li
            v-for="item in breakdown.items"
            :key="`${item.messageId}:${item.toolCallId}`"
          >
            <Button
              variant="ghost"
              class="context-breakdown__row context-breakdown__row--button context-breakdown__item"
              data-testid="context-item"
              :title="`Show it in the conversation: ${item.label}`"
              @click="emit('jump', item)"
            >
              <span class="context-breakdown__name context-breakdown__item-label">
                {{ item.label }}
                <span
                  v-if="item.count > 1"
                  class="context-breakdown__count"
                >×{{ item.count }}</span>
              </span>
              <span class="context-breakdown__size">{{ size(item.tokens, item.estimated) }}</span>
            </Button>
          </li>
        </ul>
      </div>
      <p
        class="context-breakdown__note"
        data-testid="context-breakdown-note"
      >
        {{ note }}
      </p>
    </template>
  </section>
</template>

<style scoped>
.context-breakdown {
  margin-top: 14px;
  padding-top: 12px;
  border-top: 1px solid var(--border);
}

.context-breakdown__label {
  margin: 0 0 8px;
  font-size: 11px;
  color: var(--muted);
}

.context-breakdown__loading {
  display: flex;
  justify-content: center;
  padding: 8px 0;
}

.context-breakdown__bar {
  position: relative;
  display: flex;
  height: 8px;
  border-radius: var(--radius-btn);
  background: color-mix(in srgb, var(--text) 9%, transparent);
}

.context-breakdown__segment {
  min-width: 2px;
  height: 100%;
}

.context-breakdown__segment:first-child {
  border-radius: var(--radius-btn) 0 0 var(--radius-btn);
}

.context-breakdown__tick {
  position: absolute;
  top: -3px;
  bottom: -3px;
  width: 2px;
  margin-left: -1px;
  border-radius: 0;
  background: var(--muted);
  opacity: 0.7;
}

[data-part="setup"] { background: color-mix(in srgb, var(--text) 38%, transparent); }
[data-part="user"] { background: var(--accent); }
[data-part="agent"] { background: color-mix(in srgb, var(--accent) 55%, var(--text)); }
[data-part="tools"] { background: var(--idle); }
[data-part="summary"] { background: var(--running); }
[data-part="free"] { background: transparent; }

.context-breakdown__list {
  display: flex;
  flex-direction: column;
  gap: 5px;
  margin: 10px 0 0;
  padding: 0;
  list-style: none;
}

.context-breakdown__row {
  display: grid;
  grid-template-columns: 8px 1fr auto 34px;
  align-items: center;
  gap: 8px;
  font-variant-numeric: tabular-nums;
}

.context-breakdown__row--button {
  display: grid;
  width: 100%;
  height: auto;
  padding: 0;
  font: inherit;
  font-weight: inherit;
  text-align: left;
}

.context-breakdown__chevron {
  display: inline-block;
  width: 12px;
  height: 12px;
  margin-left: 2px;
  vertical-align: -2px;
  color: var(--muted);
  transition: transform var(--transition);
}

.context-breakdown__chevron--open {
  transform: rotate(90deg);
}

.context-breakdown__subrows {
  display: flex;
  flex-direction: column;
  gap: 4px;
  margin: 5px 0 2px;
  padding: 0 0 0 16px;
  list-style: none;
  font-size: 12px;
}

.context-breakdown__subrow {
  display: flex;
  justify-content: space-between;
  gap: 8px;
  color: var(--muted);
  font-variant-numeric: tabular-nums;
}

.context-breakdown__dot {
  width: 8px;
  height: 8px;
  border-radius: 0;
}

.context-breakdown__dot[data-part="free"] {
  border: 1px solid var(--border);
}

.context-breakdown__size,
.context-breakdown__percent {
  color: var(--muted);
}

.context-breakdown__percent {
  text-align: right;
}

.context-breakdown__items {
  margin-top: 12px;
}

.context-breakdown__row.context-breakdown__item {
  grid-template-columns: minmax(0, 1fr) auto;
  padding: 3px 0;
}

.context-breakdown__item-label {
  min-width: 0;
  flex: 1;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  font-family: var(--font-mono, ui-monospace, monospace);
  font-size: 11.5px;
}

.context-breakdown__count {
  margin-left: 6px;
  color: var(--muted);
}

.context-breakdown__note {
  margin: 8px 0 0;
  font-size: 11px;
  line-height: 1.4;
  color: var(--muted);
}
</style>
