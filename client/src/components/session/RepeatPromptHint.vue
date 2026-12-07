<script setup lang="ts">
import { computed, shallowRef } from "vue";
import { Ellipsis, Undo2, X } from "lucide-vue-next";
import { Button } from "@/components/ui/button";
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuTrigger } from "@/components/ui/dropdown-menu";
import StarterDialog from "@/components/sessions/new-session/StarterDialog.vue";
import type { useRepeatPrompt } from "@/composables/use-repeat-prompt";
import { useUserStarters } from "@/composables/use-user-starters";
import { describeRepeat } from "@/lib/repeat-prompts";
import { defaultStarterLabel } from "@/lib/starters";

/**
 * The quiet line after a send that's like ones sent before: "Like 3 earlier prompts (since 28 Nov). Keep it?". It never
 * blocks the composer. The phone shows Keep as starter only.
 */
const props = defineProps<{
  repeat: ReturnType<typeof useRepeatPrompt>;
  /** The phone: no More menu. */
  compact?: boolean;
}>();

const { starters, add, remove } = useUserStarters();
const hint = computed(() => props.repeat.hint.value);
const dialogOpen = shallowRef(false);
const draftText = computed(() => (hint.value?.kind === "match" ? hint.value.match.text : ""));
const draftLabel = computed(() => defaultStarterLabel(draftText.value));

async function save(label: string, text: string): Promise<void> {
  const starter = await add(label, text);
  props.repeat.kept(starter.id, starter.label);
}

async function undo(): Promise<void> {
  const current = hint.value;
  props.repeat.dismiss();
  if (current?.kind === "kept" && starters.value.some((s) => s.id === current.starterId)) await remove(current.starterId);
}
</script>

<template>
  <div
    v-if="hint"
    class="repeat-hint"
    role="status"
    data-testid="repeat-prompt-hint"
  >
    <template v-if="hint.kind === 'match'">
      <span class="repeat-hint__text">{{ describeRepeat(hint.match) }}</span>
      <Button
        size="sm"
        class="repeat-hint__keep"
        data-testid="repeat-prompt-keep"
        @click="dialogOpen = true"
      >
        Keep as starter
      </Button>
      <DropdownMenu
        v-if="!compact"
        :modal="false"
      >
        <DropdownMenuTrigger as-child>
          <Button
            variant="toolbar-icon"
            size="toolbar"
            aria-label="More"
            data-testid="repeat-prompt-more"
          >
            <Ellipsis aria-hidden="true" />
          </Button>
        </DropdownMenuTrigger>
        <DropdownMenuContent
          align="end"
          side="top"
        >
          <DropdownMenuItem
            data-testid="repeat-prompt-mute"
            @select="repeat.muteThis()"
          >
            Not this one
          </DropdownMenuItem>
          <DropdownMenuItem
            data-testid="repeat-prompt-stop"
            @select="repeat.stopSuggesting()"
          >
            Stop suggesting
          </DropdownMenuItem>
        </DropdownMenuContent>
      </DropdownMenu>
    </template>
    <template v-else-if="hint.kind === 'kept'">
      <span class="repeat-hint__text">Kept. "{{ hint.label }}" is on the new-session page.</span>
      <Button
        variant="ghost"
        size="sm"
        data-testid="repeat-prompt-undo"
        @click="undo"
      >
        <Undo2 aria-hidden="true" />
        Undo
      </Button>
    </template>
    <span
      v-else
      class="repeat-hint__text"
    >No more suggestions. Settings → General → Suggest prompts to keep brings them back.</span>
    <Button
      variant="toolbar-icon"
      size="toolbar"
      aria-label="Dismiss"
      data-testid="repeat-prompt-dismiss"
      @click="repeat.dismiss()"
    >
      <X aria-hidden="true" />
    </Button>

    <StarterDialog
      v-model:open="dialogOpen"
      mode="keep"
      :label="draftLabel"
      :text="draftText"
      @save="save"
    />
  </div>
</template>

<style scoped>
.repeat-hint {
  display: flex;
  min-height: 32px;
  align-items: center;
  gap: 8px;
  padding: 2px 4px 2px 12px;
  color: var(--muted);
  font-size: 12.5px;
}

.repeat-hint__text {
  min-width: 0;
  flex: 1;
}

.repeat-hint__keep {
  flex-shrink: 0;
}
</style>
