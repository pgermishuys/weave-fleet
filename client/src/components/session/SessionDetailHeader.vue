<script setup lang="ts">
import { formatDate } from "@/lib/format";
import { computed, nextTick, onUnmounted, ref, shallowRef, useTemplateRef, watch } from "vue";
import { storeToRefs } from "pinia";
import SessionContextChips from "@/components/session-context/SessionContextChips.vue";
import SessionBranchMenu from "@/components/session/SessionBranchMenu.vue";
import StatusGlyph from "@/components/sessions/StatusGlyph.vue";
import { Badge } from "@/components/ui/badge";
import type { SessionOrigin } from "@/api/client";
import { useIsMobileNav } from "@/composables/use-media-query";
import { useTagRequest } from "@/composables/use-tag-request";
import { describeRetry, retryAttemptLabel, type RetryStatus } from "@/lib/retry-status";
import { useSessionsStore } from "@/stores/sessions";
import { useMachinesStore } from "@/stores/machines";
import { extractApiError } from "@/lib/api-error";
import { apiFetchOn } from "@/lib/api-client";
import { useMachineTarget } from "@/lib/machine-target";
import { useSidebarStore } from "@/stores/sidebar";
import { useSessionTitle } from "@/composables/use-session-lineage";
import { lineageLinkLabel, type LineageKind } from "@/lib/session-lineage";
import { useRouter } from "@tanstack/vue-router";
import { ArchiveRestore, CornerLeftUp, X } from "lucide-vue-next";
import { Spinner } from "@/components/ui/spinner";
import { plainTerminalText } from "@/lib/tool-output";

const phone = useIsMobileNav();

interface Props {
  id: string;
  instanceId?: string;
  origin?: SessionOrigin | null;
  title?: string | null;
  projectName?: string | null;
  harnessType?: string | null;
  /** The profile the session started with; it keeps it for as long as it lives. */
  harnessProfileName?: string | null;
  activityStatus?: string | null;
  lifecycleStatus?: string | null;
  retentionStatus?: string | null;
  totalTokens?: number | null;
  totalCost?: number | null;
  retryAttempt?: number | null;
  retryMaxAttempts?: number | null;
  retryMessage?: string | null;
  retryNext?: string | null;
  directory?: string | null;
  branch?: string | null;
  /** When Fleet removed this session's worktree checkout; null or absent while it has one. */
  checkoutRemovedAt?: string | null;
  /** The checkout is being put back (a restore started here or elsewhere). */
  checkoutRestoring?: boolean;
  tags?: readonly string[];
  /** The session this one was forked from or started by: "Started by …" next to the title links to it. */
  lineageParentId?: string | null;
  lineageKind?: LineageKind | null;
  /** Whether the title is an input; the ⋯ menu's Rename sets it, as does double-clicking the title. */
  editingTitle?: boolean;
  renameDisabled?: boolean;
  canRestore?: boolean;
  isRestoring?: boolean;
  sessionStateChanged?: (patch: {
    activityStatus?: string | null;
    lifecycleStatus?: string | null;
    retentionStatus?: string | null;
    sessionStatus?: string | null;
  }) => void;
}

const props = defineProps<Props>();

// The removed-checkout chip: Restore now, the putting-back state, and a short note once it is back.
const restoreStarted = shallowRef(false);
const restoredNote = shallowRef(false);
const restoreError = shallowRef<string | null>(null);
const checkoutRestoringNow = computed(() => restoreStarted.value || props.checkoutRestoring === true);
const checkoutRemovedLabel = computed(() => {
  const date = formatDate(props.checkoutRemovedAt);
  const when = date ? ` on ${date}` : "";
  return `Fleet removed this session's checkout${when} to save space. The branch${props.branch ? ` ${props.branch}` : ""} and this conversation are kept; your next message puts it back.`;
});
const showCheckoutChip = computed(() => Boolean(props.checkoutRemovedAt) || checkoutRestoringNow.value || restoredNote.value);

async function restoreCheckout(): Promise<void> {
  const workspaceId = sessionsStore.sessionById(props.id)?.workspaceId;
  if (!workspaceId) return;
  restoreStarted.value = true;
  restoreError.value = null;
  try {
    const response = await apiFetchOn(machine.connection, `/api/storage/worktrees/${encodeURIComponent(workspaceId)}/restore`, { method: "POST" });
    if (!response.ok) {
      const body = await response.json().catch(() => null);
      restoreError.value = extractApiError(body, "Couldn't put the checkout back.");
      return;
    }
    sessionsStore.patchSession(props.id, { checkoutRemovedAt: null, checkoutRestoring: false });
    restoredNote.value = true;
    setTimeout(() => { restoredNote.value = false; }, 6000);
  } catch (cause) {
    restoreError.value = extractApiError(cause, "Couldn't put the checkout back.");
  } finally {
    restoreStarted.value = false;
  }
}
const machine = useMachineTarget();
const emit = defineEmits<{
  "update:editingTitle": [editing: boolean];
  rename: [title: string];
  restore: [];
}>();
const sessionsStore = useSessionsStore();
const machines = useMachinesStore();
/** Its machine stopped answering: a turn it was running when it went quiet reads so, not "Working". */
const answering = computed(() => machines.isAnswering(machine.key));
const { sessionListShown } = storeToRefs(useSidebarStore());

const isAddingTag = ref(false);
const tagInput = useTemplateRef<HTMLInputElement>("tagInput");
const newTagInput = ref("");

const sessionTitle = computed(() => (props.title ? plainTerminalText(props.title).trim() : "") || "Untitled session");

// "Started by …": the session another session forked or started links back to it.
const router = useRouter();
const lineageParentTitle = useSessionTitle(() => props.lineageParentId);
const lineageLink = computed(() => {
  const parentId = props.lineageParentId;
  if (!parentId || !props.lineageKind) return null;
  const parent = sessionsStore.sessionById(parentId);
  const instanceId = parent?.instanceId;
  return {
    parentId,
    instanceId,
    label: lineageLinkLabel(props.lineageKind),
    title: lineageParentTitle.value ?? "another session",
    href: `/sessions/${encodeURIComponent(parentId)}${instanceId ? `?instanceId=${encodeURIComponent(instanceId)}` : ""}`,
  };
});

function openLineageParent(event: MouseEvent): void {
  const link = lineageLink.value;
  if (!link || event.metaKey || event.ctrlKey || event.shiftKey || event.button !== 0) return;
  event.preventDefault();
  void router.navigate({
    to: "/sessions/$id",
    params: { id: link.parentId },
    search: { instanceId: link.instanceId, parentSessionId: undefined },
  });
}

const titleDraft = shallowRef("");
const titleInput = useTemplateRef<HTMLInputElement>("titleInput");
let titleEditHandled = false;

watch(() => props.editingTitle, async (editing) => {
  if (!editing) {
    return;
  }

  titleDraft.value = props.title?.trim() ?? "";
  titleEditHandled = false;
  await nextTick();
  titleInput.value?.focus();
  titleInput.value?.select();
}, { immediate: true });

function startTitleEdit(): void {
  if (props.renameDisabled || isArchived.value) {
    return;
  }

  emit("update:editingTitle", true);
}

function finishTitleEdit(save: boolean): void {
  if (titleEditHandled) {
    return;
  }

  titleEditHandled = true;
  const nextTitle = titleDraft.value.trim();
  emit("update:editingTitle", false);
  if (save && nextTitle && nextTitle !== (props.title?.trim() ?? "")) {
    emit("rename", nextTitle);
  }
}

function handleTitleInputKeydown(event: KeyboardEvent): void {
  if (event.key === "Enter") {
    event.preventDefault();
    finishTitleEdit(true);
  } else if (event.key === "Escape") {
    event.preventDefault();
    finishTitleEdit(false);
  }
}

function handleTitleKeydown(event: KeyboardEvent): void {
  if (event.key === "F2") {
    event.preventDefault();
    startTitleEdit();
  }
}
const titleTooltip = computed(() => {
  const rename = !props.renameDisabled && !isArchived.value ? "Double-click to rename" : null;
  return [props.directory, rename].filter(Boolean).join("\n") || undefined;
});
const effectiveActivityStatus = computed(() => props.activityStatus);
const effectiveLifecycleStatus = computed(() => props.lifecycleStatus);
const sessionStatusIndicator = computed(() => {
  switch (effectiveLifecycleStatus.value) {
    case "disconnected":
      return "disconnected";
    default:
      if (!answering.value && ["busy", "delegating", "retry"].includes(effectiveActivityStatus.value ?? "")) {
        return "not-answering";
      }
      if (effectiveActivityStatus.value === "retry") {
        return "retry";
      }
      // Stopped on a question, its own or a sub-agent's.
      if (effectiveActivityStatus.value === "waiting_input") {
        return "waiting";
      }
      return effectiveActivityStatus.value === "busy" || effectiveActivityStatus.value === "delegating"
        ? "working"
        : "idle";
  }
});
const sessionStatusLabel = computed(() => {
  switch (sessionStatusIndicator.value) {
    case "working":
      return "Working";
    case "disconnected":
      return "Disconnected";
    case "not-answering":
      return "Not answering";
    case "retry":
      return retryAttemptLabel(retry.value) ? `Retrying (${retryAttemptLabel(retry.value)})…` : "Retrying…";
    case "waiting":
      return "Needs input";
    default:
      return "Idle";
  }
});
// The session row owns the visible status. The header repeats the row's glyph
// only when no sessions list is on screen, and names a retry because the row
// has no room for why the session is stalled.
const glyphStatus = computed(() => {
  if (sessionStatusIndicator.value === "working" || sessionStatusIndicator.value === "retry") {
    return "active";
  }
  if (sessionStatusIndicator.value === "waiting") {
    return "waiting_input";
  }
  switch (effectiveLifecycleStatus.value) {
    case "disconnected":
    case "completed":
    case "stopped":
    case "error":
      return effectiveLifecycleStatus.value;
    default:
      return "idle";
  }
});
const retry = computed<RetryStatus>(() => ({
  attempt: props.retryAttempt,
  maxAttempts: props.retryMaxAttempts,
  message: props.retryMessage,
  next: props.retryNext,
}));
// Counts down to the next attempt, ticking only while the session retries.
const retryNow = shallowRef(Date.now());
let retryTimer: ReturnType<typeof setInterval> | undefined;
watch(
  () => sessionStatusIndicator.value === "retry",
  (retrying) => {
    clearInterval(retryTimer);
    retryTimer = undefined;
    retryNow.value = Date.now();
    if (retrying) retryTimer = setInterval(() => (retryNow.value = Date.now()), 1_000);
  },
  { immediate: true },
);
onUnmounted(() => clearInterval(retryTimer));
// "Retrying · attempt 3 of 10 · in 12 s · API overloaded (529)": the row has no room for why the session is stalled.
const retryNote = computed(() => (sessionStatusIndicator.value === "retry" ? describeRetry(retry.value, retryNow.value) : null));
const isArchived = computed(() => props.retentionStatus === "archived");
// A stopped or finished session says so in the composer's placeholder; only a lost connection changes what you can do.
const showDisconnectedBanner = computed(() => effectiveLifecycleStatus.value === "disconnected");

async function removeTag(tagToRemove: string): Promise<void> {
  if (!props.tags) return;
  
  const updatedTags = props.tags.filter((t) => t !== tagToRemove);
  await updateTags(updatedTags);
}

async function addTag(): Promise<void> {
  const trimmedTag = newTagInput.value.trim();
  if (!trimmedTag) {
    isAddingTag.value = false;
    newTagInput.value = "";
    return;
  }

  const currentTags = props.tags ?? [];
  if (currentTags.includes(trimmedTag)) {
    // Tag already exists, just close the input
    isAddingTag.value = false;
    newTagInput.value = "";
    return;
  }

  const updatedTags = [...currentTags, trimmedTag];
  await updateTags(updatedTags);
  
  isAddingTag.value = false;
  newTagInput.value = "";
}

async function updateTags(tags: readonly string[]): Promise<void> {
  try {
    const response = await apiFetchOn(machine.connection, `/api/sessions/${encodeURIComponent(props.id)}/tags`, {
      method: "PATCH",
      headers: {
        "Content-Type": "application/json",
      },
      body: JSON.stringify({ tags: [...tags] }),
    });
    
    if (!response.ok) {
      throw new Error(`Failed to update tags: ${response.statusText}`);
    }
    
    // Update the store with the new tags
    sessionsStore.patchSession(props.id, { tags });
  } catch (error) {
    console.error("Failed to update tags:", error);
  }
}

// A menu that has just closed hands focus back to its own button, which would blur the new input and close it.
let tagInputOpenedAt = 0;
function startAddingTag(): void {
  isAddingTag.value = true;
  tagInputOpenedAt = Date.now();
  void nextTick(() => tagInput.value?.focus());
}

function handleTagInputBlur(): void {
  if (!newTagInput.value.trim() && Date.now() - tagInputOpenedAt < 600) {
    void nextTick(() => tagInput.value?.focus());
    return;
  }
  void addTag();
}

// "Add tag…" from the ⋯ menu or a session row's menu opens the input here, once this header shows that session.
const { requested: tagRequest, clear: clearTagRequest } = useTagRequest();
watch(
  [tagRequest, () => props.id],
  ([requestedId]) => {
    if (requestedId !== props.id) return;
    clearTagRequest();
    startAddingTag();
  },
  { immediate: true },
);

function cancelAddingTag(): void {
  isAddingTag.value = false;
  newTagInput.value = "";
}

function handleTagInputKeydown(event: KeyboardEvent): void {
  if (event.key === "Enter") {
    event.preventDefault();
    addTag();
  } else if (event.key === "Escape") {
    event.preventDefault();
    cancelAddingTag();
  }
}

</script>

<template>
  <div class="session-detail-chrome">
    <header class="session-detail-header">
      <div class="session-detail-header__main">
        <div class="session-detail-header__title-row">
          <StatusGlyph
            v-if="!sessionListShown"
            data-testid="session-header-glyph"
            :status="glyphStatus"
            :activity="effectiveActivityStatus"
            :label="sessionStatusLabel"
          />
          <input
            v-if="props.editingTitle"
            ref="titleInput"
            v-model="titleDraft"
            type="text"
            spellcheck="false"
            aria-label="Session name"
            placeholder="Session name"
            data-testid="session-title-input"
            class="session-detail-header__title-input"
            dir="auto"
            @blur="finishTitleEdit(true)"
            @keydown="handleTitleInputKeydown"
          >
          <h2
            v-else
            class="session-detail-header__title"
            dir="auto"
            :class="{ 'session-detail-header__title--editable': !props.renameDisabled && !isArchived }"
            :title="titleTooltip"
            :tabindex="!props.renameDisabled && !isArchived ? 0 : undefined"
            data-testid="session-title"
            @dblclick="startTitleEdit"
            @keydown="handleTitleKeydown"
          >
            {{ sessionTitle }}
          </h2>
          <a
            v-if="lineageLink && !props.editingTitle"
            class="session-detail-header__from"
            :href="lineageLink.href"
            :title="`This session was ${lineageLink.label.toLowerCase()} ${lineageLink.title}`"
            :aria-label="`This session was ${lineageLink.label.toLowerCase()} ${lineageLink.title}`"
            data-testid="session-lineage-link"
            @click="openLineageParent"
          >
            <CornerLeftUp
              :size="12"
              aria-hidden="true"
            />
            <span class="session-detail-header__from-label">{{ lineageLink.label }}</span>{{ " " }}<b class="session-detail-header__from-title">{{ lineageLink.title }}</b>
          </a>
          <span
            v-if="(props.tags && props.tags.length > 0) || isAddingTag"
            class="session-detail-header__tags-row"
          >
            <Badge
              v-for="tag in props.tags"
              :key="tag"
              variant="outline"
              class="session-detail-header__tag"
            >
              {{ tag }}
              <button
                type="button"
                :aria-label="`Remove tag ${tag}`"
                class="session-detail-header__tag-remove"
                @click="removeTag(tag)"
              >
                <X :size="12" />
              </button>
            </Badge>

            <input
              v-if="isAddingTag"
              ref="tagInput"
              v-model="newTagInput"
              type="text"
              data-testid="tag-input"
              placeholder="Tag name…"
              class="session-detail-header__tag-input"
              @blur="handleTagInputBlur"
              @keydown="handleTagInputKeydown"
            >
          </span>
          <span
            v-if="retryNote"
            data-testid="session-retry-note"
            class="session-detail-header__retry"
            :title="retryNote"
          >
            {{ retryNote }}
          </span>
          <span
            :data-status="sessionStatusIndicator"
            data-testid="session-status-indicator"
            role="status"
            class="sr-only"
          >
            {{ sessionStatusLabel }}
          </span>
          <Badge
            v-if="isArchived"
            data-testid="session-archived-badge"
            variant="secondary"
          >
            Archived
          </Badge>
          <span
            v-if="showCheckoutChip"
            class="session-detail-header__checkout"
            :class="{ 'session-detail-header__checkout--quiet': restoredNote && !checkoutRestoringNow && !props.checkoutRemovedAt }"
            data-testid="session-checkout-chip"
            :title="restoreError ?? checkoutRemovedLabel"
          >
            <template v-if="checkoutRestoringNow">
              <Spinner size="xs" />
              Putting the checkout back…
            </template>
            <template v-else-if="props.checkoutRemovedAt">
              Checkout removed
              <button
                type="button"
                class="session-detail-header__checkout-restore"
                data-testid="session-checkout-restore"
                @click="restoreCheckout"
              >Restore now</button>
              <span
                v-if="restoreError"
                class="session-detail-header__checkout-error"
                role="alert"
              >{{ restoreError }}</span>
            </template>
            <template v-else>
              Checkout restored. Dependencies and .env aren't back.
            </template>
          </span>
        </div>
      </div>

      <div class="session-detail-header__context">
        <SessionContextChips
          :session-id="props.id"
          :origin="props.origin"
        />
      </div>

      <SessionBranchMenu
        v-if="!phone"
        class="session-detail-header__branch"
        :session-id="props.id"
        :branch="props.branch"
        :directory="props.directory"
        :project-name="props.projectName"
      />

      <div class="session-detail-header__actions">
        <slot name="actions" />
      </div>
    </header>

    <div class="session-detail-banners">
      <div
        v-if="showDisconnectedBanner"
        data-testid="session-stopped-banner"
        class="border border-border bg-secondary px-4 py-3"
      >
        <p class="text-sm text-muted-foreground">
          Connection to this session was lost. Weave will reconnect automatically when the backend becomes reachable again, or send a message to reconnect now.
        </p>
      </div>

      <div
        v-if="isArchived"
        data-testid="session-archived-banner"
        class="session-archived-banner"
      >
        <p class="session-archived-banner__copy">
          This session is archived and read-only.
        </p>
        <button
          v-if="props.canRestore"
          type="button"
          class="session-archived-banner__restore"
          data-testid="session-restore-button"
          :disabled="props.isRestoring"
          @click="emit('restore')"
        >
          <Spinner
            v-if="props.isRestoring"
            size="lg"
          />
          <ArchiveRestore
            v-else
            aria-hidden="true"
          />
          Restore
        </button>
      </div>
    </div>
  </div>
</template>

<style scoped>
.session-archived-banner {
  display: flex;
  align-items: center;
  gap: 12px;
  padding: 8px 16px;
  border-bottom: 1px solid color-mix(in srgb, var(--status-waiting) 30%, transparent);
  background: color-mix(in srgb, var(--status-waiting) 10%, transparent);
}

.session-archived-banner__copy {
  flex: 1;
  margin: 0;
  color: var(--text);
  font-size: 13px;
}

.session-archived-banner__restore {
  display: inline-flex;
  flex-shrink: 0;
  align-items: center;
  gap: 6px;
  height: 28px;
  padding: 0 12px;
  border: 1px solid var(--border);
  border-radius: 999px;
  background: var(--panel-bg);
  color: var(--text);
  font-size: 12px;
  font-weight: 500;
  cursor: pointer;
  transition: background var(--transition);
}

.session-archived-banner__restore:hover:not(:disabled) {
  background: color-mix(in srgb, var(--text) 5%, var(--panel-bg));
}

.session-archived-banner__restore:disabled {
  opacity: 0.6;
  cursor: default;
}

.session-archived-banner__restore svg {
  width: 13px;
  height: 13px;
}

.session-detail-header__title--editable {
  margin-inline: -6px;
  padding-inline: 6px;
  border-radius: 6px;
  cursor: text;
  transition: background var(--transition);
}

.session-detail-header__title--editable:hover {
  background: color-mix(in srgb, var(--text) 5%, transparent);
}

.session-detail-header__title--editable:focus-visible {
  outline: 2px solid var(--accent);
  outline-offset: 0;
}

/* The input takes the title's place at the title's size, so nothing shifts. */
.session-detail-header__title-input {
  flex: 1 1 auto;
  min-width: 0;
  max-width: 480px;
  margin-inline: -7px;
  padding: 0 6px;
  border: 1px solid var(--accent);
  border-radius: 6px;
  background: var(--card-bg);
  box-shadow: 0 0 0 3px var(--accent-dim);
  color: var(--text);
  font: inherit;
  font-size: 14px;
  font-weight: 600;
  letter-spacing: -0.005em;
  line-height: 1.3;
  outline: none;
}

.session-detail-chrome {
  container: session-detail-header / inline-size;
  display: flex;
  flex-direction: column;
  flex-shrink: 0;
}

/* One line: the title with its tags, the context chips, the branch button and the actions. */
.session-detail-header {
  display: flex;
  min-height: 48px;
  gap: 0.75rem;
  align-items: center;
  border-bottom: 1px solid var(--border);
  background: transparent;
  padding: 8px max(1rem, env(safe-area-inset-right)) 8px max(1rem, env(safe-area-inset-left));
}

.session-detail-header__main {
  display: flex;
  min-width: min(24ch, 40cqw);
  flex: 1;
  flex-direction: column;
  overflow: hidden;
  /* Room for the rename field's ring, which would otherwise be clipped; the margins cancel it out. */
  margin: -4px -8px;
  padding: 4px 8px;
}

.session-detail-header__actions {
  display: flex;
  flex-shrink: 0;
  align-items: center;
  gap: 2px;
}

.session-detail-header__context {
  display: flex;
  min-width: 0;
  flex-shrink: 0;
  align-items: center;
}

.session-detail-header__title-row,
.session-detail-header__tags-row {
  display: flex;
  min-width: 0;
  align-items: center;
  gap: 6px;
}

/* The title comes first: it keeps about 24 characters before the chips and the branch button give way. */
.session-detail-header__title {
  min-width: min(24ch, 100%);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  font-size: 14px;
  font-weight: 600;
  letter-spacing: -0.005em;
  line-height: 1.3;
  color: var(--text);
}

/* "Started by …": a quiet pill after the title that links to the session this one came from. */
.session-detail-header__from {
  display: inline-flex;
  flex-shrink: 1;
  align-items: center;
  gap: 4px;
  min-width: 0;
  max-width: 50%;
  padding: 2px 8px;
  border: 1px solid var(--border);
  border-radius: 999px;
  color: var(--muted);
  font-size: 12px;
  line-height: 1.3;
  text-decoration: none;
  white-space: nowrap;
  transition: background var(--transition), color var(--transition);
}

.session-detail-header__from:hover {
  background: color-mix(in srgb, var(--text) 5%, transparent);
  color: var(--text);
}

.session-detail-header__from:focus-visible {
  outline: 2px solid var(--accent);
  outline-offset: 1px;
}

.session-detail-header__from svg {
  flex-shrink: 0;
}

.session-detail-header__from-label {
  flex-shrink: 0;
}

.session-detail-header__from-title {
  min-width: 0;
  overflow: hidden;
  color: var(--text);
  font-weight: 500;
  text-overflow: ellipsis;
}

.session-detail-header__checkout {
  display: inline-flex;
  flex: 0 0 auto;
  align-items: center;
  gap: 6px;
  padding: 1px 8px;
  border: 1px solid color-mix(in srgb, var(--status-waiting) 45%, transparent);
  border-radius: 999px;
  background: color-mix(in srgb, var(--status-waiting) 10%, transparent);
  white-space: nowrap;
  color: var(--status-waiting-text);
  font-size: 11px;
}

.session-detail-header__checkout--quiet {
  background: transparent;
  color: var(--muted);
}

.session-detail-header__checkout-restore {
  border: 0;
  background: transparent;
  color: var(--text);
  font-size: 11px;
  text-decoration: underline;
  cursor: pointer;
}

.session-detail-header__checkout-error {
  color: var(--error-text);
}

.session-detail-header__tags-row {
  flex-shrink: 0;
  gap: 4px;
}

.session-detail-header__tag {
  display: inline-flex;
  align-items: center;
  gap: 0.25rem;
  padding-right: 0.25rem;
}

.session-detail-header__tag-remove {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  border: none;
  background: transparent;
  padding: 0.125rem;
  cursor: pointer;
  color: var(--muted);
  transition: color var(--transition);
}

.session-detail-header__tag-remove:hover {
  color: var(--text);
}

.session-detail-header__tag-input {
  border: 1px solid var(--border);
  border-radius: calc(var(--radius-btn) - 2px);
  background: var(--card-bg);
  padding: 1px 8px;
  font-size: 12px;
  color: var(--text);
  outline: none;
  min-width: 120px;
}

.session-detail-header__tag-input:focus {
  border-color: var(--ring, var(--accent));
}

.session-detail-header__retry {
  flex-shrink: 1;
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  font-size: 12px;
  font-weight: 500;
  line-height: 1.4;
  color: var(--status-waiting-text);
  white-space: nowrap;
}

.session-detail-banners {
  display: flex;
  flex-direction: column;
  gap: 0.75rem;
  padding: 0.75rem 1rem 0;
}

.session-detail-banners:empty {
  display: none;
}



/*
 * A phone: a 48px header with the menu button on the left, the title on one line and two buttons on the right (the
 * right panel and ⋯). Everything else moves into the ⋯ menu or the right panel.
 */
@media (max-width: 716px), (max-height: 500px) and (pointer: coarse) {
  /* Banners run the full width under the header, with a hairline under them instead of a box. */
  .session-detail-banners {
    gap: 0;
    padding: 0;
  }

  .session-detail-banners > [data-testid="session-stopped-banner"] {
    border-width: 0 0 1px;
    padding-inline: 16px;
  }

  /* One level more specific than the wide-container rule below, which would put the padding back. */
  .session-detail-chrome .session-detail-header {
    padding: 0 12px 0 52px;
  }

  .session-detail-header__main {
    justify-content: center;
  }

  .session-detail-header__title {
    font-size: 15px;
  }

  .session-detail-header__context,
  .session-detail-header__branch,
  .session-detail-header__tags-row {
    display: none;
  }

  /* A phone has no room for both: the title keeps it, and the pill is its icon (its label names the parent). */
  .session-detail-header__from {
    flex-shrink: 0;
    padding: 3px 5px;
  }

  .session-detail-header__from-label,
  .session-detail-header__from-title {
    display: none;
  }
}

@container session-detail-header (min-width: 48rem) {
  .session-detail-header {
    padding-inline: 1.25rem;
  }
}
</style>

<style>
/* The terminal button is in a phone's ⋯ menu instead. */
@media (max-width: 716px), (max-height: 500px) and (pointer: coarse) {
  .session-detail-header__desktop-only {
    display: none;
  }
}
</style>
