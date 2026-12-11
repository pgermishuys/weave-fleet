<script setup lang="ts">
import { computed } from "vue";
import { ChevronDown, Copy, FolderOpen, GitBranch, SquareTerminal } from "lucide-vue-next";
import { Button } from "@/components/ui/button";
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuLabel,
  DropdownMenuSeparator,
  DropdownMenuShortcut,
  DropdownMenuTrigger,
} from "@/components/ui/dropdown-menu";
import { getToolsByCategory, useAvailableTools } from "@/composables/use-available-tools";
import { useOpenDirectory } from "@/composables/use-open-directory";
import { formatShortcut } from "@/lib/keybinding-utils";
import { useAppShellStore } from "@/stores/app-shell";
import { useKeybindingsStore } from "@/stores/keybindings";
import { useTerminalsStore } from "@/stores/terminals";

/**
 * The branch button on the right of the session header: the branch (or the folder, for a plain folder) with a menu to
 * copy it, copy the path, open the folder or a terminal there. Its label line names the folder and the project.
 */
const props = defineProps<{
  sessionId: string;
  branch?: string | null;
  directory?: string | null;
  projectName?: string | null;
}>();

const { tools } = useAvailableTools();
const { openDirectory } = useOpenDirectory();
const appShell = useAppShellStore();
const terminals = useTerminalsStore();
const keybindings = useKeybindingsStore();
const isMac = typeof navigator !== "undefined" && (navigator.platform ?? "").toUpperCase().includes("MAC");

const folderLeaf = computed(() => {
  const directory = (props.directory ?? "").replace(/[\\/]+$/, "");
  const index = Math.max(directory.lastIndexOf("/"), directory.lastIndexOf("\\"));
  return index >= 0 ? directory.slice(index + 1) : directory;
});
const buttonLabel = computed(() => props.branch || folderLeaf.value);
const menuLabel = computed(() => [folderLeaf.value, props.projectName?.trim()].filter(Boolean).join(" · "));
const explorer = computed(() => getToolsByCategory(tools.value, "explorer")[0] ?? null);
const terminalShortcut = computed(() => {
  const binding = keybindings.bindingFor("toggle-terminal")?.globalShortcut;
  return binding ? formatShortcut(binding, isMac) : "";
});

async function copy(text: string | null | undefined): Promise<void> {
  if (!text) return;
  try {
    await navigator.clipboard.writeText(text);
  } catch {
    // Clipboard failures are non-fatal.
  }
}

function openFolder(): void {
  if (!props.directory || !explorer.value) return;
  void openDirectory(props.directory, explorer.value.id).catch(() => undefined);
}
</script>

<template>
  <DropdownMenu
    v-if="buttonLabel"
    :modal="false"
  >
    <DropdownMenuTrigger as-child>
      <Button
        variant="ghost"
        size="sm"
        class="session-branch-button"
        data-testid="session-branch"
        :title="props.branch ? `Branch ${props.branch}` : props.directory ?? undefined"
        :aria-label="`${props.branch ? 'Branch' : 'Folder'} ${buttonLabel}`"
      >
        <GitBranch
          class="size-3.5 shrink-0 text-muted"
          aria-hidden="true"
        />
        <span class="session-branch-button__name">{{ buttonLabel }}</span>
        <ChevronDown
          class="size-3 shrink-0 text-muted"
          aria-hidden="true"
        />
      </Button>
    </DropdownMenuTrigger>
    <DropdownMenuContent
      align="end"
      class="w-60"
    >
      <DropdownMenuLabel
        v-if="menuLabel"
        class="session-branch-label"
        :title="props.directory ?? undefined"
        data-testid="session-directory"
      >
        {{ menuLabel }}
      </DropdownMenuLabel>
      <DropdownMenuItem
        v-if="props.branch"
        data-testid="session-copy-branch"
        @select="copy(props.branch)"
      >
        <Copy class="size-3.5" />
        Copy branch name
      </DropdownMenuItem>
      <DropdownMenuItem
        v-if="props.directory"
        data-testid="session-copy-directory"
        :title="props.directory"
        @select="copy(props.directory)"
      >
        <Copy class="size-3.5" />
        Copy folder path
      </DropdownMenuItem>
      <DropdownMenuItem
        v-if="props.directory && explorer"
        data-testid="session-open-folder"
        @select="openFolder"
      >
        <FolderOpen class="size-3.5" />
        Open folder
      </DropdownMenuItem>
      <template v-if="appShell.config.terminalEnabled">
        <DropdownMenuSeparator />
        <DropdownMenuItem
          data-testid="session-open-terminal"
          @select="terminals.setOpen(props.sessionId, true)"
        >
          <SquareTerminal class="size-3.5" />
          Open in terminal
          <DropdownMenuShortcut
            v-if="terminalShortcut"
            class="tracking-normal"
          >
            {{ terminalShortcut }}
          </DropdownMenuShortcut>
        </DropdownMenuItem>
      </template>
    </DropdownMenuContent>
  </DropdownMenu>
</template>

<style scoped>
.session-branch-button {
  max-width: 16rem;
  gap: 6px;
  font-family: var(--font-mono-stack);
  font-size: 11.5px;
  font-weight: 400;
  color: var(--text);
}

.session-branch-button__name {
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

/* The title comes first: in a narrow header the button is its icon and chevron (the tooltip has the name). */
@container session-detail-header (max-width: 34rem) {
  .session-branch-button__name {
    display: none;
  }
}

.session-branch-label {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
</style>
