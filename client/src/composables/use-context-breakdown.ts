import { onMounted, shallowRef, toValue, type MaybeRefOrGetter } from "vue";
import type { ContextBreakdown } from "@/lib/context-breakdown";
import { useMachineTarget } from "@/lib/machine-target";

/**
 * What fills the session's context, fetched once when the ring's popover opens (it mounts with the popover) and again
 * on `reload`. Nothing is fetched in the background.
 */
export function useContextBreakdown(sessionId: MaybeRefOrGetter<string>) {
  const machine = useMachineTarget();
  const breakdown = shallowRef<ContextBreakdown | null>(null);
  const isLoading = shallowRef(false);
  const error = shallowRef<string | null>(null);

  async function reload(): Promise<void> {
    isLoading.value = true;
    error.value = null;
    try {
      const { data, response } = await machine.api.GET("/api/sessions/{id}/context/breakdown", {
        params: { path: { id: toValue(sessionId) } },
      });
      if (!response.ok) {
        error.value = `It couldn't be loaded (HTTP ${response.status}).`;
      } else {
        breakdown.value = response.status === 204 ? null : ((data ?? null) as ContextBreakdown | null);
      }
    } catch (failure) {
      error.value = failure instanceof Error ? failure.message : "It couldn't be loaded.";
    } finally {
      isLoading.value = false;
    }
  }

  onMounted(() => void reload());

  return { breakdown, isLoading, error, reload };
}
