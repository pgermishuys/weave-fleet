import { defineStore } from "pinia";
import { shallowRef } from "vue";
import { apiFetchOn } from "@/lib/api-client";
import type { MachineTarget } from "@/lib/machine-target";

/**
 * What each kind of canvas lets a person (and an agent) do to it, as the machine declares it: the app strip's Start,
 * Restart, Stop and Output. Loaded once per machine, and the strip draws its buttons from them.
 */

/** When an action applies, against the app the canvas shows. */
export type CanvasActionWhen = "always" | "live" | "notLive";

export interface CanvasAction {
  name: string;
  title: string;
  description: string;
  /** A lucide icon's kebab-case name. */
  icon: string;
  when: CanvasActionWhen;
  /** Shows or hides something in the strip itself; nothing to send to the server. */
  toggle: boolean;
  /** Fleet asks the user before an agent's call runs; the user's own click never asks. */
  asks: boolean;
}

interface KindActions {
  kind: string;
  actions: CanvasAction[];
}

export const useCanvasActionsStore = defineStore("canvas-actions", () => {
  const byMachine = shallowRef<Record<string, Record<string, CanvasAction[]>>>({});
  const loading = new Map<string, Promise<void>>();

  /** The kind's actions on that machine, in drawing order; empty until they've loaded. */
  function actionsFor(machine: MachineTarget, kind: string): CanvasAction[] {
    return byMachine.value[machine.key]?.[kind] ?? [];
  }

  /** Loads the machine's declared actions once. A failure is silent: the strip tries again the next time a canvas opens. */
  function load(machine: MachineTarget): Promise<void> {
    if (byMachine.value[machine.key]) return Promise.resolve();
    const pending = loading.get(machine.key);
    if (pending) return pending;

    const request = (async () => {
      try {
        const response = await apiFetchOn(machine.connection, "/api/canvas-actions");
        if (!response.ok) return;
        const kinds = (await response.json()) as KindActions[];
        byMachine.value = {
          ...byMachine.value,
          [machine.key]: Object.fromEntries(kinds.map((entry) => [entry.kind, entry.actions])),
        };
      } catch {
        // The strip stays empty until the next canvas asks again.
      } finally {
        loading.delete(machine.key);
      }
    })();
    loading.set(machine.key, request);
    return request;
  }

  return { actionsFor, load };
});
