<script setup lang="ts">
import { computed, onBeforeUnmount, provide, ref, watch } from "vue";
import { storeToRefs } from "pinia";
import { PanelRightClose, X } from "lucide-vue-next";
import { Button } from "@/components/ui/button";
import AnnotationPopover from "@/components/annotations/AnnotationPopover.vue";
import CanvasHost from "@/components/canvas/CanvasHost.vue";
import SessionMetadataHeader from "@/components/session/SessionMetadataHeader.vue";
import { useSessionProgress } from "@/composables/use-session-progress";
import { useAnnotation } from "@/composables/use-annotation";
import { useSendPrompt } from "@/composables/use-send-prompt";
import { useSidebarMobile } from "@/composables/use-sidebar-mobile";
import { useDraftState } from "@/composables/use-draft-state";
import { provideCanvasAnnotate } from "@/composables/use-canvas-annotation";
import { useDiffs, type UseDiffsResult } from "@/composables/use-diffs";
import { useSessionDiffsContext } from "@/composables/use-session-diffs-context";
import { useFileLiveUpdates } from "@/composables/use-file-live-updates";
import { useServerCanvases } from "@/composables/use-server-canvases";
import { useSessionLineage } from "@/composables/use-session-lineage";
import { useCanvasesStore } from "@/stores/canvases";
import { useSessionsStore } from "@/stores/sessions";
import { useSidebarStore } from "@/stores/sidebar";
import { useSmartLinksStore } from "@/stores/smart-links";
import { useMachineTarget } from "@/lib/machine-target";
import type { CanvasTabBadge } from "@/lib/canvas-registry";
import { declaredAttention } from "@/lib/declared-canvas";
import { needsAttention } from "@/lib/smart-links";
import { formatAnnotationPrompt } from "@/lib/format-annotation-prompt";
import { extractAnchorText } from "@/lib/annotation-types";
import { panelHasContent } from "@/lib/panel-content";
import type { AnnotationAnchor } from "@/lib/annotation-types";

interface Props {
  width?: number;
  /** The panel fills a sheet over the conversation (phones, narrow windows): no rail, no Widen, and collapsing closes it. */
  inSheet?: boolean;
  /**
   * The open session. AppShell passes it in the render that keys the panel by the session's machine; the store's
   * active session changes as the next session's page mounts, while this panel may still be the last machine's.
   */
  sessionId: string | null;
}

const props = withDefaults(defineProps<Props>(), {
  width: 360,
  inSheet: false,
});

const sidebarStore = useSidebarStore();
const sessionsStore = useSessionsStore();
const canvasesStore = useCanvasesStore();

const { rightPanelCollapsed } = storeToRefs(sidebarStore);
const activeSessionId = computed(() => props.sessionId);

// One diffs instance per session: the open session's route already holds one, so this panel reads that and only
// runs its own (no /diffs fetch, no topic listener) when no route does.
const routeDiffs = useSessionDiffsContext();
const ownDiffs = useDiffs(() => (routeDiffs.value ? null : activeSessionId.value));
const activeDiffs = computed(() => routeDiffs.value?.diffState ?? ownDiffs);
const sharedDiffs: UseDiffsResult = {
  diffs: computed(() => activeDiffs.value.diffs.value),
  byFile: computed(() => activeDiffs.value.byFile.value),
  available: computed(() => activeDiffs.value.available.value),
  refusal: computed(() => activeDiffs.value.refusal.value),
  base: computed(() => activeDiffs.value.base.value),
  isLoading: computed(() => activeDiffs.value.isLoading.value),
  hasLoaded: computed(() => activeDiffs.value.hasLoaded.value),
  isStale: computed(() => activeDiffs.value.isStale.value),
  error: computed(() => activeDiffs.value.error.value),
  fetchDiffs: (options) => activeDiffs.value.fetchDiffs(options),
  markStale: () => activeDiffs.value.markStale(),
};
provide('sharedDiffs', sharedDiffs);

// Watch session ID and fetch diffs when it changes to a non-null value. The session's page asks for the same list as it
// opens: the two share one request.
watch(
  activeSessionId,
  (sessionId) => {
    if (sessionId) {
      void sharedDiffs.fetchDiffs({ join: true });
    }
  },
  { immediate: true },
);

// Server canvases stay in sync while the panel is collapsed, so they're current when it opens.
useServerCanvases(activeSessionId);

// Open files follow the agent's edits: a clean file updates in place, an edited one gets the conflict bar.
useFileLiveUpdates(activeSessionId);

const selectedSession = computed(() =>
  sessionsStore.sessionById(activeSessionId.value),
);

// --- Context tab: added (without focus) the first time the session has something attached ---
const smartLinksStore = useSmartLinksStore();
const machine = useMachineTarget();

watch(
  activeSessionId,
  (sessionId) => {
    if (sessionId) void smartLinksStore.ensureLoaded(machine, sessionId);
  },
  { immediate: true },
);

const contextLinks = computed(() =>
  activeSessionId.value ? smartLinksStore.visibleLinks(activeSessionId.value) : [],
);

const hasContext = computed(() =>
  contextLinks.value.length > 0 || selectedSession.value?.origin?.sourceType === "automation",
);

watch(
  [activeSessionId, hasContext],
  ([sessionId, has]) => {
    if (sessionId && has) canvasesStore.introduce(sessionId, "context");
  },
  { immediate: true },
);

// --- Progress tab: added (without focus) the first time the session has a todo list or a plan ---
const { progress } = useSessionProgress(computed(() => activeSessionId.value ?? ""));
const hasProgress = computed(() => (progress.value?.total ?? 0) > 0);

watch(
  [activeSessionId, hasProgress],
  ([sessionId, has]) => {
    if (sessionId && has) canvasesStore.introduce(sessionId, "progress");
  },
  { immediate: true },
);

// --- Agents tab: added (without focus) the first time something in it is running or waiting on you. Lineage that is
// only history doesn't add it (nothing shown at zero): the tab stays one click away under +, and the header's pill
// links the parent. ---
const { activeCount: activeAgentCount } = useSessionLineage(activeSessionId);
const hasAgents = computed(() => activeAgentCount.value > 0);

watch(
  [activeSessionId, hasAgents],
  ([sessionId, has]) => {
    if (sessionId && has) canvasesStore.introduce(sessionId, "agents");
  },
  { immediate: true },
);

// A session with nothing to show (no changes, open files, todo list, links or running agents) keeps the panel collapsed
// until the agent first gives it something; then it opens on its own.
const sessionTabs = computed(() => (activeSessionId.value ? canvasesStore.sessionCanvases(activeSessionId.value).canvases : []));
watch(
  [activeSessionId, () => sharedDiffs.hasLoaded.value, () => sharedDiffs.diffs.value.length, sessionTabs, hasProgress, hasContext, hasAgents, () => Boolean(sharedDiffs.error.value)],
  ([sessionId, loaded, changedFiles, canvases, progress, context, agents, changesFailed]) => {
    if (sessionId && loaded) {
      sidebarStore.noteSessionContent(sessionId, panelHasContent({ changedFiles, canvases, progress, context, agents, changesFailed }));
    }
  },
  { immediate: true },
);

const tabBadges = computed<Record<string, CanvasTabBadge>>(() => {
  const attention = contextLinks.value.some(needsAttention);
  const count = contextLinks.value.length;
  const done = progress.value?.done ?? 0;
  const total = progress.value?.total ?? 0;
  const declared = Object.fromEntries(
    Object.entries(declaredAttention.value).map(([tabId, label]) => [tabId, { attention: true, label }]),
  );
  return {
    ...declared,
    context: {
      attention,
      count,
      label: attention ? "A linked pull request needs attention" : `${count} linked`,
    },
    progress: {
      count: total > 0 ? `${done}/${total}` : undefined,
      label: `${done} of ${total} done`,
    },
    agents: {
      count: activeAgentCount.value > 0 ? activeAgentCount.value : undefined,
      label: `${activeAgentCount.value} running or waiting`,
    },
  };
});

const { hideRightPanel } = useSidebarMobile();

// Animate the width only when Widen is toggled, never while the gutter is dragged.
const isResizingForWiden = ref(false);
let widenTimer: ReturnType<typeof setTimeout> | undefined;

watch(
  () => canvasesStore.widened,
  () => {
    isResizingForWiden.value = true;
    clearTimeout(widenTimer);
    widenTimer = setTimeout(() => {
      isResizingForWiden.value = false;
    }, 240);
  },
);

onBeforeUnmount(() => clearTimeout(widenTimer));

// --- Annotation flow: any canvas can ask the agent about selected text ---
const annotationFilePath = ref("");

const {
  activeAnchor,
  isPopoverOpen,
  popoverPosition,
  openAnnotation,
  closeAnnotation,
  submitAnnotation,
} = useAnnotation({
  onSubmit: (formattedText: string) => {
    const sessionId = activeSessionId.value;
    if (!sessionId) return;

    const { sendPrompt } = useSendPrompt(sessionId);
    const { setText } = useDraftState(sessionId, {
      agentId: "",
      modelId: "",
    });

    const anchorText = activeAnchor.value ? extractAnchorText(activeAnchor.value) : "";
    setText(formatAnnotationPrompt(annotationFilePath.value, anchorText, formattedText));
    sendPrompt();
  },
});

provideCanvasAnnotate((anchor: AnnotationAnchor, position: { x: number; y: number }, sourceFilePath: string) => {
  annotationFilePath.value = sourceFilePath;
  openAnnotation(anchor, position);
});
</script>

<template>
  <!-- Collapsed on a wide window the panel draws nothing: the header's panel button opens it. -->
  <aside
    v-if="!rightPanelCollapsed || props.inSheet"
    class="right-panel"
    :class="{ 'right-panel--widening': isResizingForWiden, 'right-panel--sheet': props.inSheet }"
    :style="props.inSheet ? undefined : { width: `${props.width}px`, minWidth: '280px' }"
    aria-label="Right panel"
  >
    <CanvasHost
      :session-id="activeSessionId ?? ''"
      :tab-badges="tabBadges"
      :widenable="!props.inSheet"
    >
      <template #header-actions>
        <Button
          variant="toolbar-icon"
          size="toolbar"
          class="right-panel__collapse"
          :aria-label="props.inSheet ? 'Close right panel' : 'Collapse right panel'"
          :title="props.inSheet ? 'Close right panel' : 'Collapse right panel'"
          @click="hideRightPanel"
        >
          <X v-if="props.inSheet" />
          <PanelRightClose v-else />
        </Button>
      </template>
      <template #footer>
        <SessionMetadataHeader :session-id="activeSessionId ?? ''" />
      </template>
    </CanvasHost>

    <Teleport to="body">
      <AnnotationPopover
        v-if="isPopoverOpen && activeAnchor"
        :x="popoverPosition.x"
        :y="popoverPosition.y"
        :anchor-text="extractAnchorText(activeAnchor)"
        @send="submitAnnotation"
        @cancel="closeAnnotation"
      />
    </Teleport>
  </aside>
</template>

<style scoped>
.right-panel {
  position: relative;
  min-height: 0;
  background: transparent;
  border-left: 1px solid var(--border);
  display: flex;
  flex-direction: column;
  overflow: hidden;
}

.right-panel--sheet {
  flex: 1;
  width: 100%;
  border-left: 0;
}

.right-panel--widening {
  transition: width 200ms cubic-bezier(0.2, 0.8, 0.2, 1), min-width 200ms cubic-bezier(0.2, 0.8, 0.2, 1);
}

@media (prefers-reduced-motion: reduce) {
  .right-panel--widening {
    transition: none;
  }
}
</style>
