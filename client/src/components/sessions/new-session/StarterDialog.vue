<script setup lang="ts">
import { computed, shallowRef, watch } from "vue";
import { Button } from "@/components/ui/button";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { Textarea } from "@/components/ui/textarea";
import { ErrorNote } from "@/components/ui/error-note";

/** Keep a prompt as a starter, or edit one: its label and text, where a "…" is the part filled in each time. */
const props = defineProps<{
  label: string;
  text: string;
  /** "keep" for a new starter, "edit" for one already kept. */
  mode: "keep" | "edit";
}>();
const open = defineModel<boolean>("open", { default: false });
const emit = defineEmits<{ save: [label: string, text: string] }>();

const label = shallowRef(props.label);
const text = shallowRef(props.text);
const error = shallowRef<string | null>(null);
const canSave = computed(() => label.value.trim() !== "" && text.value.trim() !== "");

watch(open, (isOpen) => {
  if (!isOpen) return;
  label.value = props.label;
  text.value = props.text;
  error.value = null;
});

function save(): void {
  if (!canSave.value) {
    error.value = "A starter needs a label and some text.";
    return;
  }
  emit("save", label.value.trim(), text.value.trim());
  open.value = false;
}
</script>

<template>
  <Dialog v-model:open="open">
    <DialogContent
      class="sm:max-w-lg"
      data-testid="starter-dialog"
    >
      <DialogHeader>
        <DialogTitle>{{ mode === "keep" ? "Keep as starter" : "Edit starter" }}</DialogTitle>
        <DialogDescription>
          It goes on the new-session page. Clicking it fills the box; nothing is sent until you press Enter.
        </DialogDescription>
      </DialogHeader>
      <form
        class="space-y-4"
        @submit.prevent="save"
      >
        <div class="space-y-2">
          <label
            for="starter-label"
            class="text-sm font-medium text-foreground"
          >Label</label>
          <Input
            id="starter-label"
            v-model="label"
            maxlength="40"
            data-testid="starter-dialog-label"
          />
        </div>
        <div class="space-y-2">
          <label
            for="starter-text"
            class="text-sm font-medium text-foreground"
          >Text</label>
          <Textarea
            id="starter-text"
            v-model="text"
            rows="4"
            data-testid="starter-dialog-text"
          />
          <p class="text-xs text-muted">
            A "…" is the part you fill in each time. Check there's no secret in it.
          </p>
        </div>
        <ErrorNote
          v-if="error"
          compact
          :message="error"
        />
        <DialogFooter>
          <Button
            type="button"
            variant="ghost"
            @click="open = false"
          >
            Cancel
          </Button>
          <Button
            type="submit"
            :disabled="!canSave"
            data-testid="starter-dialog-save"
          >
            Save starter
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
