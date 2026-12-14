<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref, watch } from "vue";
import { Puzzle } from "lucide-vue-next";
import ModTree from "@/components/mods/ModTree.vue";
import { EmptyState } from "@/components/ui/empty-state";
import { onDomainEvent } from "@/composables/on-domain-event";
import { apiFetchOn } from "@/lib/api-client";
import { useMachineTarget } from "@/lib/machine-target";
import { modActionSender } from "@/lib/mods/actions";
import type { ModWireElement } from "@/lib/mods/types";

/**
 * A canvas of a kind a mod declares with `view: { pane: true }`: the mod's own `Pane` hook draws it, as it draws a pane, with the
 * canvas's state in its props (`e.requestId` is the canvas's id, `e.props.kind` the kind's id in `mod.json`). The state lives on
 * the server; the tab asks again whenever it changes (a new version) and whenever the mod redraws.
 */
const props = defineProps<{
  sessionId: string;
  canvasId: string;
  mod: string;
  kind: string;
  title: string;
  version: number;
  state: unknown;
}>();

const machine = useMachineTarget();
const tree = ref<ModWireElement | null>(null);
const asked = ref(false);
// The newest ask wins, so a slow answer can't replace a newer one.
let newest = 0;

async function draw(): Promise<void> {
  const mine = ++newest;
  let drawn: ModWireElement | null = null;
  try {
    const answer = await apiFetchOn(machine.connection, `/api/sessions/${encodeURIComponent(props.sessionId)}/mods/render`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        site: "Pane",
        requestId: props.canvasId,
        mod: props.mod,
        props: { title: props.title, kind: props.kind, canvasId: props.canvasId, version: props.version, state: props.state },
      }),
    });
    drawn = answer.ok ? ((await answer.json()) as { tree: ModWireElement | null }).tree : null;
  } catch {
    drawn = null;
  }
  if (mine !== newest) return;
  tree.value = drawn;
  asked.value = true;
}

const send = modActionSender(machine, props.sessionId, () => void draw());

let stop: Array<() => void> = [];
onMounted(() => {
  void draw();
  stop = [
    onDomainEvent(machine, `session:${props.sessionId}`, "mod.ui", ({ payload }) => {
      if (!payload.mod || payload.mod === props.mod) void draw();
    }),
    onDomainEvent(machine, "sessions", "mod.ui", ({ payload }) => {
      if ((!payload.sessionId || payload.sessionId === props.sessionId) && (!payload.mod || payload.mod === props.mod)) void draw();
    }),
    onDomainEvent(machine, "sessions", "mods.changed", () => void draw()),
  ];
});
onBeforeUnmount(() => {
  newest += 1;
  for (const off of stop) off();
});
watch(() => [props.version, props.state] as const, () => void draw());
</script>

<template>
  <div
    class="mod-kind-pane"
    data-testid="mod-kind-pane"
  >
    <ModTree
      v-if="tree"
      :tree="tree"
      site="Pane"
      :session-id="sessionId"
      @action="(action) => send(action, 'desktop')"
    />
    <EmptyState
      v-else
      :icon="Puzzle"
      :title="asked ? 'Nothing to show here yet' : `Waiting for ${mod} to draw this canvas`"
      compact
      data-testid="mod-kind-pane-empty"
    />
  </div>
</template>

<style scoped>
.mod-kind-pane {
  flex: 1;
  min-height: 0;
  overflow: auto;
  padding: 12px;
}
</style>
