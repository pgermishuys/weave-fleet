<script setup lang="ts">
import { formatCount, formatMoney } from "@/lib/format";
import { computed } from "vue";
import { Archive, ArchiveRestore, ChartNoAxesColumn, Copy, Ellipsis, FileDown, GitFork, OctagonX, Pencil, SquareTerminal, Tag, Trash2 } from "lucide-vue-next";
import { useIsMobileNav } from "@/composables/use-media-query";
import { useAppShellStore } from "@/stores/app-shell";
import { formatShortcut } from "@/lib/keybinding-utils";
import { useKeybindingsStore } from "@/stores/keybindings";
import { useTerminalsStore } from "@/stores/terminals";
import { Button } from "@/components/ui/button";
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuSeparator,
  DropdownMenuShortcut,
  DropdownMenuSub,
  DropdownMenuSubContent,
  DropdownMenuSubTrigger,
  DropdownMenuTrigger,
} from "@/components/ui/dropdown-menu";
import { Spinner } from "@/components/ui/spinner";
import SessionUsageSummary from "@/components/session/SessionUsageSummary.vue";
import { requestAddTag } from "@/composables/use-tag-request";

const props = withDefaults(defineProps<{
  canAbort?: boolean;
  canArchive?: boolean;
  canRestore?: boolean;
  canFork?: boolean;
  /** Why Fork is off; given, the button shows disabled with it instead of going away. */
  forkDisabledReason?: string | null;
  canDelete?: boolean;
  canRename?: boolean;
  isPending?: boolean;
  isAborting?: boolean;
  isRenaming?: boolean;
  isDeleting?: boolean;
  isArchiving?: boolean;
  hasSession?: boolean;
  hasInstance?: boolean;
  /** The session's working folder (the worktree in a worktree session): Copy folder path copies it. */
  directory?: string | null;
  errors?: readonly string[];
  /** For a phone's ⋯ menu, which holds the actions and the usage the header has no room for. */
  sessionId?: string | null;
  totalTokens?: number | null;
  totalCost?: number | null;
}>(), {
  canFork: true,
  forkDisabledReason: null,
  directory: null,
  sessionId: null,
  totalTokens: null,
  totalCost: null,
  canDelete: true,
  canRename: true,
});

const emit = defineEmits<{
  abort: [];
  fork: [];
  rename: [];
  delete: [];
  archive: [];
  restore: [];
  export: [];
}>();

// On a phone the header keeps two buttons (the right panel and this menu), so the rest moves in here.
const phone = useIsMobileNav();
const appShell = useAppShellStore();
const terminals = useTerminalsStore();
const keybindings = useKeybindingsStore();
const showTerminalItem = computed(() => Boolean(props.sessionId) && appShell.config.terminalEnabled);
const terminalOpen = computed(() => Boolean(props.sessionId) && terminals.isOpen(props.sessionId as string));
const terminalRunning = computed(() => !terminalOpen.value && Boolean(props.sessionId) && terminals.terminalsFor(props.sessionId as string).length > 0);
const isMac = typeof navigator !== "undefined" && (navigator.platform ?? "").toUpperCase().includes("MAC");
const terminalShortcut = computed(() => {
  const binding = keybindings.bindingFor("toggle-terminal")?.globalShortcut;
  return binding ? formatShortcut(binding, isMac) : "";
});
const usage = computed(() => {
  const parts: string[] = [];
  if (props.totalTokens != null) parts.push(`${formatCount(props.totalTokens)} tokens`);
  if (props.totalCost != null) parts.push(`${formatMoney(props.totalCost)} estimated`);
  return parts.join(" · ");
});

async function copyDirectory(): Promise<void> {
  if (!props.directory) return;
  try {
    await navigator.clipboard.writeText(props.directory);
  } catch {
    // Clipboard failures are non-fatal.
  }
}
</script>

<template>
  <div
    class="session-action-toolbar"
    aria-label="Session actions"
  >
    <!-- Actions that are costly to hit by mistake live one click further away. -->
    <DropdownMenu :modal="false">
      <DropdownMenuTrigger as-child>
        <Button
          variant="toolbar-icon"
          size="toolbar"
          data-testid="session-more-actions"
          :disabled="!props.hasSession"
          aria-label="More actions"
          title="More actions"
        >
          <Spinner
            v-if="props.isRenaming || props.isArchiving || props.isDeleting"
            size="lg"
          />
          <Ellipsis
            v-else
            aria-hidden="true"
          />
        </Button>
      </DropdownMenuTrigger>
      <DropdownMenuContent
        align="end"
        class="w-56"
      >
        <DropdownMenuItem
          v-if="props.canAbort && !phone"
          variant="destructive"
          data-testid="abort-button"
          :disabled="props.isPending || !props.hasSession || !props.hasInstance"
          @select="emit('abort')"
        >
          <Spinner
            v-if="props.isAborting"
            size="xs"
          />
          <OctagonX
            v-else
            class="size-3.5"
          />
          Stop turn
          <DropdownMenuShortcut class="tracking-normal">
            Esc
          </DropdownMenuShortcut>
        </DropdownMenuItem>
        <DropdownMenuItem
          v-if="phone && usage"
          disabled
          data-testid="session-usage-item"
          class="opacity-100 text-muted-foreground"
        >
          <ChartNoAxesColumn class="size-3.5" />
          {{ usage }}
        </DropdownMenuItem>
        <DropdownMenuItem
          v-if="showTerminalItem"
          data-testid="session-terminal-action"
          @select="terminals.toggleOpen(props.sessionId as string)"
        >
          <SquareTerminal class="size-3.5" />
          {{ terminalOpen ? "Hide terminal" : terminalRunning ? "Open terminal (shells running)" : "Open terminal" }}
          <DropdownMenuShortcut
            v-if="terminalShortcut"
            class="tracking-normal"
          >
            {{ terminalShortcut }}
          </DropdownMenuShortcut>
        </DropdownMenuItem>
        <DropdownMenuItem
          v-if="props.canFork || props.forkDisabledReason"
          data-testid="session-fork-action"
          :disabled="props.isPending || !props.hasSession || !props.canFork"
          :title="props.canFork ? 'Fork: a new session with a copy of this conversation' : props.forkDisabledReason ?? undefined"
          @select="emit('fork')"
        >
          <GitFork class="size-3.5" />
          Fork
        </DropdownMenuItem>
        <DropdownMenuSeparator v-if="(props.canAbort && !phone) || showTerminalItem || props.canFork || props.forkDisabledReason || (phone && usage)" />
        <!-- First, for windows too narrow for the header to show the path. -->
        <DropdownMenuItem
          v-if="props.directory"
          data-testid="session-copy-directory-action"
          :title="props.directory"
          @select="copyDirectory"
        >
          <Copy class="size-3.5" />
          Copy folder path
        </DropdownMenuItem>
        <DropdownMenuItem
          v-if="props.canRename"
          data-testid="session-rename-action"
          :disabled="props.isPending"
          @select="emit('rename')"
        >
          <Pencil class="size-3.5" />
          Rename
          <!-- A double-click is a pointer's gesture; on touch the hint means nothing. -->
          <DropdownMenuShortcut class="tracking-normal [@media(pointer:coarse)]:hidden">
            Double-click title
          </DropdownMenuShortcut>
        </DropdownMenuItem>
        <DropdownMenuItem
          data-testid="session-export-markdown-action"
          @select="emit('export')"
        >
          <FileDown class="size-3.5" />
          Export as Markdown…
        </DropdownMenuItem>
        <DropdownMenuItem
          v-if="props.sessionId && !phone"
          data-testid="session-add-tag-action"
          @select="requestAddTag(props.sessionId as string)"
        >
          <Tag class="size-3.5" />
          Add tag…
        </DropdownMenuItem>
        <DropdownMenuSub v-if="!phone">
          <DropdownMenuSubTrigger data-testid="session-usage-action">
            <ChartNoAxesColumn class="size-3.5" />
            Usage and cost
          </DropdownMenuSubTrigger>
          <DropdownMenuSubContent class="p-0">
            <SessionUsageSummary
              :total-tokens="props.totalTokens"
              :total-cost="props.totalCost"
            />
          </DropdownMenuSubContent>
        </DropdownMenuSub>
        <DropdownMenuItem
          v-if="props.canArchive"
          data-testid="session-archive-banner-button"
          :disabled="props.isPending"
          @select="emit('archive')"
        >
          <Archive class="size-3.5" />
          Archive
        </DropdownMenuItem>
        <DropdownMenuItem
          v-if="props.canRestore"
          data-testid="session-restore-action"
          :disabled="props.isPending"
          @select="emit('restore')"
        >
          <ArchiveRestore class="size-3.5" />
          Restore
        </DropdownMenuItem>
        <template v-if="props.canDelete">
          <DropdownMenuSeparator />
          <DropdownMenuItem
            variant="destructive"
            data-testid="session-delete-button"
            :disabled="props.isPending || !props.hasInstance"
            @select="emit('delete')"
          >
            <Trash2 class="size-3.5" />
            Delete…
          </DropdownMenuItem>
        </template>
      </DropdownMenuContent>
    </DropdownMenu>

    <p
      v-for="message in props.errors ?? []"
      :key="message"
      class="session-action-toolbar__error"
      role="alert"
    >
      {{ message }}
    </p>
  </div>
</template>

<style scoped>
.session-action-toolbar {
  display: flex;
  align-items: center;
  gap: 2px;
  flex-wrap: wrap;
}

.session-action-toolbar__error {
  width: 100%;
  margin: 2px 0 0;
  font-size: 10px;
  color: var(--error-text);
}

</style>
