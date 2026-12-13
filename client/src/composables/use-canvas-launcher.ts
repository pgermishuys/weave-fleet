import { computed, ref, watch, type Component, type MaybeRefOrGetter, toValue } from "vue";
import { Globe, Puzzle } from "lucide-vue-next";
import { useMachineTarget } from "@/lib/machine-target";
import { pickableCanvasTypes, visualIcon } from "@/lib/canvas-registry";
import { modIcon } from "@/components/mods/mod-icons";
import { openAndDrawModPane } from "@/lib/mods/pane-renders";
import { declaredModPanes, watchModSession } from "@/lib/mods/renders";
import { type BuiltInCanvasKind, modPaneCanvasId, useCanvasesStore, visualCanvasId, visualCanvasTitle } from "@/stores/canvases";
import type { VisualPayload } from "@/lib/visual-payload";

export interface CanvasLauncherItem {
  key: string;
  label: string;
  icon: Component;
  /** A mod pane that is still a draft: a Draft mark follows its label. */
  draft?: boolean;
  /** The quiet text on the right: "Open", "Off", the mod's name, or a note. */
  hint?: string;
  /** A mod's name gives way before its pane's title does; "Open" and "Off" don't. */
  hintIsName?: boolean;
  testId?: string;
  select: () => void;
}

export interface CanvasLauncherGroup {
  id: "built-in" | "mods" | "pages";
  label: string;
  items: CanvasLauncherItem[];
}

/**
 * The list of things a person can open in the right panel: the built-in canvases and Browser…, the panes the
 * session's mods declare, and the pages from the conversation. The tab bar's + menu and the empty panel's launcher
 * both draw it, so the two can't drift apart. Whoever draws it also draws the Browser… dialog (`browserDialogOpen`).
 */
export function useCanvasLauncher(sessionId: MaybeRefOrGetter<string>) {
  const machine = useMachineTarget();
  const store = useCanvasesStore();
  const browserDialogOpen = ref(false);

  watch(() => toValue(sessionId), (id) => watchModSession(machine, id), { immediate: true });

  const state = computed(() => store.sessionCanvases(toValue(sessionId)));
  const openIds = computed(() => new Set(state.value.canvases.map((canvas) => canvas.id)));

  // Visuals from the conversation, newest first, one entry per canvas title.
  const conversationVisuals = computed(() => {
    const seen = new Set<string>();
    const result: VisualPayload[] = [];
    for (const payload of [...state.value.knownVisuals].reverse()) {
      const id = visualCanvasId(payload);
      if (seen.has(id)) continue;
      seen.add(id);
      result.push(payload);
    }
    return result;
  });

  const groups = computed<CanvasLauncherGroup[]>(() => {
    const id = toValue(sessionId);
    const result: CanvasLauncherGroup[] = [
      {
        id: "built-in",
        label: "Built in",
        items: [
          ...pickableCanvasTypes().map((type): CanvasLauncherItem => ({
            key: type.kind,
            label: type.label,
            icon: type.icon,
            hint: openIds.value.has(type.kind) ? "Open" : undefined,
            select: () => store.open(id, type.kind as BuiltInCanvasKind),
          })),
          {
            key: "browser",
            label: "Browser…",
            icon: Globe,
            hint: "Run or open a page",
            testId: "canvas-picker-browser",
            select: () => { browserDialogOpen.value = true; },
          },
        ],
      },
    ];

    const panes = declaredModPanes(id);
    if (panes.length > 0) {
      result.push({
        id: "mods",
        label: "From mods",
        items: panes.map((pane): CanvasLauncherItem => {
          const hint = pane.off ? "Off" : openIds.value.has(modPaneCanvasId(pane.mod, pane.id)) ? "Open" : pane.mod;
          return {
            key: `${pane.mod}:${pane.id}`,
            label: pane.title,
            icon: modIcon(pane.icon) ?? Puzzle,
            draft: pane.draft,
            hint,
            hintIsName: hint === pane.mod,
            testId: `canvas-picker-mod-${pane.mod}-${pane.id}`,
            select: () => openAndDrawModPane(machine, id, pane.mod, pane.id, pane.title),
          };
        }),
      });
    }

    if (conversationVisuals.value.length > 0) {
      result.push({
        id: "pages",
        label: "From this conversation",
        items: conversationVisuals.value.map((payload): CanvasLauncherItem => ({
          key: visualCanvasId(payload),
          label: visualCanvasTitle(payload),
          icon: visualIcon(payload),
          hint: openIds.value.has(visualCanvasId(payload)) ? "Open" : undefined,
          select: () => store.openVisual(id, payload),
        })),
      });
    }

    return result;
  });

  return { groups, browserDialogOpen };
}

export type CanvasLauncher = ReturnType<typeof useCanvasLauncher>;
