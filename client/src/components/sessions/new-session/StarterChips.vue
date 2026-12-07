<script setup lang="ts">
import { computed, shallowRef } from "vue";
import { Compass, Ellipsis, EyeOff, ListChecks, Pencil, Search, Trash2, Workflow } from "lucide-vue-next";
import { DropdownMenuItem } from "reka-ui";
import { DropdownMenu, DropdownMenuContent, DropdownMenuTrigger } from "@/components/ui/dropdown-menu";
import { confirmAction } from "@/components/ui/confirm";
import StarterDialog from "@/components/sessions/new-session/StarterDialog.vue";
import { useUserStarters } from "@/composables/use-user-starters";
import { BUILT_IN_STARTERS, type UserStarter } from "@/lib/starters";

defineProps<{
  /** Fix a bug, when Workflows is on. */
  showWorkflow: boolean;
}>();

const emit = defineEmits<{
  fill: [starter: { text: string }];
  openWorkflow: [];
  hide: [];
  closeAutoFocus: [event: Event];
}>();

const icons = { explore: Compass, plan: ListChecks, review: Search } as const;

// Fleet's own first, then the person's, kept from prompts they repeat.
const { starters: userStarters, update, remove } = useUserStarters();
const chips = computed(() => [
  ...BUILT_IN_STARTERS.map((starter) => ({ key: starter.id, text: starter.text, label: starter.label, icon: icons[starter.id], mine: false })),
  ...userStarters.value.map((starter) => ({ key: `user-${starter.id}`, text: starter.text, label: starter.label, icon: null, mine: true })),
]);

const editing = shallowRef<UserStarter | null>(null);
const editOpen = shallowRef(false);

function edit(starter: UserStarter): void {
  editing.value = starter;
  editOpen.value = true;
}

function saveEdit(label: string, text: string): void {
  if (editing.value) void update(editing.value.id, label, text);
}

async function removeStarter(starter: UserStarter): Promise<void> {
  if (await confirmAction({
    title: "Remove this starter?",
    subject: starter.label,
    body: "It goes from the new-session page. The prompts you sent stay as they are.",
    confirmLabel: "Remove starter",
    destructive: true,
  })) await remove(starter.id);
}
</script>

<template>
  <div
    class="ns-starters"
    role="group"
    aria-label="Starters"
    data-testid="new-session-starters"
  >
    <button
      v-for="starter in chips"
      :key="starter.key"
      type="button"
      class="ns-starter"
      :class="{ 'ns-starter--mine': starter.mine }"
      :data-testid="`new-session-starter-${starter.key}`"
      title="Fills the box. Sends nothing."
      @click="emit('fill', starter)"
    >
      <component
        :is="starter.icon"
        v-if="starter.icon"
        class="ns-starter__icon"
        aria-hidden="true"
      />
      {{ starter.label }}
    </button>
    <button
      v-if="showWorkflow"
      type="button"
      class="ns-starter"
      data-testid="new-session-starter-fix-a-bug"
      title="Opens the workflow's Run box. Starts nothing."
      @click="emit('openWorkflow')"
    >
      <Workflow
        class="ns-starter__icon"
        aria-hidden="true"
      />
      Fix a bug
      <span class="ns-starter__tag">workflow</span>
    </button>

    <DropdownMenu :modal="false">
      <DropdownMenuTrigger as-child>
        <button
          type="button"
          class="ns-starter ns-starter--menu"
          data-testid="new-session-starters-menu"
          aria-label="Starter options"
        >
          <Ellipsis
            class="ns-starter__icon"
            aria-hidden="true"
          />
        </button>
      </DropdownMenuTrigger>
      <DropdownMenuContent
        class="ns-pop ns-starters__pop"
        side="bottom"
        align="end"
        :side-offset="6"
        :collision-padding="8"
        @close-auto-focus="emit('closeAutoFocus', $event)"
      >
        <template
          v-for="starter in userStarters"
          :key="starter.id"
        >
          <DropdownMenuItem
            class="ns-option"
            :data-testid="`new-session-starter-edit-${starter.id}`"
            @select="edit(starter)"
          >
            <Pencil
              class="ns-option__icon"
              aria-hidden="true"
            />
            <span class="ns-option__text">Edit "{{ starter.label }}"…</span>
          </DropdownMenuItem>
          <DropdownMenuItem
            class="ns-option"
            :data-testid="`new-session-starter-remove-${starter.id}`"
            @select="removeStarter(starter)"
          >
            <Trash2
              class="ns-option__icon"
              aria-hidden="true"
            />
            <span class="ns-option__text">Remove "{{ starter.label }}"</span>
          </DropdownMenuItem>
        </template>
        <DropdownMenuItem
          class="ns-option"
          data-testid="new-session-starters-hide"
          @select="emit('hide')"
        >
          <EyeOff
            class="ns-option__icon"
            aria-hidden="true"
          />
          <span class="ns-option__text">Hide starters</span>
        </DropdownMenuItem>
        <p class="ns-pop__note">
          Settings → General → Show starters brings them back.
        </p>
      </DropdownMenuContent>
    </DropdownMenu>

    <StarterDialog
      v-model:open="editOpen"
      mode="edit"
      :label="editing?.label ?? ''"
      :text="editing?.text ?? ''"
      @save="saveEdit"
    />
  </div>
</template>

<style scoped>
/* One quiet line. When it doesn't fit (a phone) it scrolls sideways instead of wrapping. */
.ns-starters {
  display: flex;
  max-width: 100%;
  gap: 6px;
  margin-top: 16px;
  overflow-x: auto;
  scrollbar-width: none;
}

.ns-starters::-webkit-scrollbar {
  display: none;
}

/* Centred while it fits; from the start once it scrolls, so the first chip is never cut off. */
.ns-starters > :first-child {
  margin-left: auto;
}

.ns-starters > :last-child {
  margin-right: auto;
}

.ns-starter {
  display: inline-flex;
  height: 26px;
  flex-shrink: 0;
  align-items: center;
  gap: 5px;
  padding: 0 10px;
  border: 1px solid var(--border);
  border-radius: 999px;
  background: transparent;
  color: var(--muted);
  cursor: pointer;
  font-size: 12.5px;
  white-space: nowrap;
  transition: background var(--transition), color var(--transition);
}

.ns-starter:hover,
.ns-starter[data-state="open"] {
  background: color-mix(in srgb, var(--text) 6%, transparent);
  color: var(--text);
}

.ns-starter:focus-visible {
  outline: 2px solid var(--accent);
  outline-offset: -1px;
}

/* The person's own: an accent edge, so they read apart from Fleet's. */
.ns-starter--mine {
  border-color: color-mix(in srgb, var(--accent) 55%, var(--border));
}

.ns-starter--menu {
  padding: 0 8px;
  border-color: transparent;
}

.ns-starter__icon {
  width: 12px;
  height: 12px;
  opacity: 0.7;
}

.ns-starter__tag {
  margin-left: 2px;
  padding: 0 4px;
  border: 1px solid var(--border);
  border-radius: 4px;
  color: var(--muted);
  font-size: 10.5px;
}

.ns-starters__pop {
  width: 260px;
}

@media (max-width: 767px) {
  .ns-starter {
    height: 32px;
  }
}
</style>
