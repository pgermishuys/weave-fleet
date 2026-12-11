<script setup lang="ts">
import { computed, onBeforeUnmount, shallowRef, watch } from "vue";
import StatusGlyph from "@/components/sessions/StatusGlyph.vue";
import { elapsedTickMs } from "@/lib/running-work";
import { formatDuration } from "@/lib/format";
import { type WorkingOn } from "@/lib/working-on";
import { describeRetry, type RetryStatus } from "@/lib/retry-status";

const props = defineProps<{
  /** When the turn began (your last prompt), in epoch milliseconds; the time is left out without it. */
  since?: number | null;
  /** The turn is stopped on a question (a sub-agent's or its own) and waits for you, not for the agent. */
  waiting?: boolean;
  /** The harness is waiting to retry a failed model call: why, and when it tries again. */
  retry?: RetryStatus | null;
  /** The session's machine stopped answering (its name): the turn can't be known to run on. */
  notAnswering?: string | null;
  /** The tool call the turn is running: named after the time, with a note when your message waits for it. */
  work?: WorkingOn | null;
}>();

// Ticks every second in the turn's first minute, then once a minute, as the strip's times do.
const now = shallowRef(Date.now());
let timer: ReturnType<typeof setTimeout> | undefined;
function tick(): void {
  now.value = Date.now();
  // A retry counts down to its next attempt in seconds.
  const clock = props.work?.since ?? props.since;
  timer = setTimeout(tick, props.retry || !clock ? 1_000 : elapsedTickMs(now.value - clock));
}
tick();
// A new turn starts counting seconds again at once.
watch(() => [props.since, props.retry, props.work?.since], () => {
  clearTimeout(timer);
  tick();
});
onBeforeUnmount(() => clearTimeout(timer));

const elapsed = computed(() => (props.since ? formatDuration(now.value - props.since, { precision: "minutes" }) : null));
/** The current call's line, "+2 more" when others run beside it; "Thinking" while no call runs. */
const tickerText = computed(() => (props.work ? `${props.work.ticker}${props.work.more > 0 ? ` +${props.work.more} more` : ""}` : "Thinking"));
const retrying = computed(() => (props.retry ? describeRetry(props.retry, now.value) : null));
</script>

<template>
  <!-- A question holds the turn: the words and diamond the session row and header use for it. -->
  <div
    v-if="waiting"
    class="working working--waiting"
    role="status"
    data-testid="working-indicator"
  >
    <StatusGlyph
      status="waiting_input"
      label="Needs input"
    />
    <span class="working__waiting">Needs input</span>
  </div>
  <!-- Its machine went quiet mid-turn: no ticking dots or growing time, since nothing says it still works. -->
  <div
    v-else-if="notAnswering"
    class="working"
    role="status"
    data-testid="working-not-answering"
  >
    <StatusGlyph
      status="idle"
      label="Not answering"
    />
    <span>{{ notAnswering }} isn't answering. It was working when last heard.</span>
  </div>
  <!-- Still in the turn, waiting out a failed model call: the row's amber dots, and why. -->
  <div
    v-else-if="retrying"
    class="working working--retry"
    role="status"
    data-testid="working-indicator"
  >
    <StatusGlyph
      status="active"
      activity="retry"
      label="Retrying"
    />
    <span
      class="working__retry"
      data-testid="working-retry"
    >{{ retrying }}</span>
  </div>
  <!-- The live line: a breathing glyph, what the turn is doing now, and how long it has gone on. -->
  <div
    v-else
    class="working live-line"
    role="status"
    data-testid="working-indicator"
  >
    <span
      class="live-line__dots"
      aria-hidden="true"
    ><i /><i /><i /><i /></span>
    <span class="live-line__ticker">
      <Transition name="ticker">
        <span
          :key="tickerText"
          class="live-line__text"
          :class="{ 'live-line__text--thinking': !work }"
          data-testid="working-ticker"
        >{{ tickerText }}</span>
      </Transition>
    </span>
    <span
      v-if="elapsed"
      class="live-line__elapsed"
      data-testid="working-elapsed"
    >{{ elapsed }}</span>
    <span
      v-if="work?.held"
      class="live-line__elapsed"
      data-testid="working-tool"
    >Your message goes to the agent when it finishes.</span>
  </div>
</template>

<style scoped>
/* Why and when can be long: it wraps rather than cutting off the reason. */
.working--retry {
  height: auto;
  min-height: 24px;
}

.working__retry {
  min-width: 0;
  color: var(--status-waiting-text);
  line-height: 1.45;
}

.working {
  display: flex;
  align-items: center;
  gap: 10px;
  height: 24px;
  color: var(--muted);
  font-size: 13px;
}

/* The glyph: four dots in a 2x2 grid that fade in turn. */
.live-line__dots {
  display: grid;
  grid-template-columns: repeat(2, 3px);
  gap: 2px;
  flex-shrink: 0;
}

.live-line__dots i {
  width: 3px;
  height: 3px;
  border-radius: 50%;
  background: var(--muted);
  animation: live-breath var(--live-breath) ease-in-out infinite;
}

.live-line__dots i:nth-child(2) { animation-delay: var(--live-breath-delay-2); }
.live-line__dots i:nth-child(3) { animation-delay: var(--live-breath-delay-3); }
.live-line__dots i:nth-child(4) { animation-delay: var(--live-breath-delay-4); }

/* The ticker: the old line slides up and out as the new one comes in from below. */
.live-line__ticker {
  /* The leaving and the arriving line share one cell, so the seconds sit right after the longer of the two. */
  display: grid;
  height: 20px;
  min-width: 0;
  overflow: hidden;
}

.live-line__text {
  grid-area: 1 / 1;
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  line-height: 20px;
  color: var(--text);
}

/* While it only thinks, a highlight sweeps across the word. */
.live-line__text--thinking {
  background: linear-gradient(90deg, var(--muted) 0%, var(--muted) 40%, var(--text) 50%, var(--muted) 60%, var(--muted) 100%);
  background-size: 300% 100%;
  background-clip: text;
  -webkit-background-clip: text;
  color: transparent;
  animation: working-shimmer var(--live-shimmer) linear infinite;
}

.ticker-enter-active {
  animation: ticker-in var(--live-ticker) cubic-bezier(0, 0, 0.2, 1) both;
}

.ticker-leave-active {
  animation: ticker-out var(--live-ticker) cubic-bezier(0.4, 0, 1, 1) both;
}

.live-line__elapsed {
  flex-shrink: 0;
  font-variant-numeric: tabular-nums;
}

@keyframes live-breath {
  0%, 100% { opacity: 1; }
  50% { opacity: 0.25; }
}

@keyframes ticker-in {
  from { opacity: 0; transform: translateY(100%); }
  to { opacity: 1; transform: none; }
}

@keyframes ticker-out {
  from { opacity: 1; transform: none; }
  to { opacity: 0; transform: translateY(-100%); }
}

.working__waiting {
  color: var(--status-waiting-text);
  font-weight: 500;
}

@keyframes working-shimmer {
  from { background-position: 100% 0; }
  to { background-position: -150% 0; }
}

/* No motion: the text just changes. */
@media (prefers-reduced-motion: reduce) {
  .live-line__dots i,
  .live-line__text--thinking,
  .ticker-enter-active,
  .ticker-leave-active {
    animation: none;
  }

  .live-line__text--thinking {
    background: none;
    color: var(--muted);
  }

  /* Without the slide the leaving line must not sit on top of the new one. */
  .ticker-leave-active {
    display: none;
  }
}
</style>
