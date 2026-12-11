import { computed, ref, watch, type MaybeRefOrGetter, toValue } from "vue";
import { useSidebarMobile } from "@/composables/use-sidebar-mobile";
import { needsAttention } from "@/lib/smart-links";
import { useCanvasesStore } from "@/stores/canvases";
import { useSmartLinksStore } from "@/stores/smart-links";

/**
 * Whether the header's panel button wears its dot: the panel is closed and, since it closed, the agent opened a tab
 * or one updated itself, or a linked pull request needs attention. Opening the panel (or another session) clears it.
 */
export function useRightPanelAttention(sessionId: MaybeRefOrGetter<string>) {
  const canvases = useCanvasesStore();
  const smartLinks = useSmartLinksStore();
  const { isRightPanelVisible } = useSidebarMobile();
  const news = ref(false);

  const tabIds = computed(() => canvases.sessionCanvases(toValue(sessionId)).canvases.map((canvas) => canvas.id));

  watch(tabIds, (ids, previous) => {
    if (!isRightPanelVisible.value && ids.some((id) => !previous.includes(id))) news.value = true;
  });
  watch(() => canvases.updatedAt, (next, previous) => {
    if (isRightPanelVisible.value) return;
    if (Object.entries(next).some(([id, at]) => previous?.[id] !== at && tabIds.value.includes(id))) news.value = true;
  });
  watch([isRightPanelVisible, () => toValue(sessionId)], ([visible]) => {
    if (visible) news.value = false;
  });
  watch(() => toValue(sessionId), () => { news.value = false; });

  const prNeedsYou = computed(() => smartLinks.visibleLinks(toValue(sessionId)).some(needsAttention));
  const attention = computed(() => !isRightPanelVisible.value && (news.value || prNeedsYou.value));

  return { attention, prNeedsYou };
}
