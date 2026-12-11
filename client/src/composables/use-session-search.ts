import { onUnmounted, shallowRef, toValue, watch, type MaybeRefOrGetter, type ShallowRef } from "vue";
import type { SessionTreePage, SessionTreeItem } from "@/api/client";
import { apiFetch } from "@/lib/api-client";

/** How long typing settles before the search goes to Fleet. */
export const SESSION_SEARCH_DELAY_MS = 250;
const SEARCH_LIMIT = 50;

export interface SessionSearch {
  /** Fleet's matches for the current query; null with no query, or until the first answer (the loaded rows stand in). */
  results: Readonly<ShallowRef<SessionTreeItem[] | null>>;
  searching: Readonly<ShallowRef<boolean>>;
}

/**
 * The sidebar's filter, asked of Fleet on the live machine: titles across every project, not only the sessions the
 * sidebar has loaded. A query that changes before its answer comes drops that answer.
 */
export function useSessionSearch(query: MaybeRefOrGetter<string>): SessionSearch {
  const results = shallowRef<SessionTreeItem[] | null>(null);
  const searching = shallowRef(false);
  let timer: ReturnType<typeof setTimeout> | null = null;
  let asked = 0;

  async function ask(q: string, id: number): Promise<void> {
    try {
      const response = await apiFetch(`/api/sessions/tree/search?q=${encodeURIComponent(q)}&limit=${SEARCH_LIMIT}`);
      if (id !== asked) return;
      if (!response.ok) {
        results.value = null;
        return;
      }
      const page = (await response.json()) as SessionTreePage;
      if (id === asked) results.value = page.items;
    } catch {
      if (id === asked) results.value = null;
    } finally {
      if (id === asked) searching.value = false;
    }
  }

  watch(() => toValue(query).trim(), (q) => {
    if (timer) clearTimeout(timer);
    const id = ++asked;
    if (!q) {
      results.value = null;
      searching.value = false;
      return;
    }
    searching.value = true;
    timer = setTimeout(() => void ask(q, id), SESSION_SEARCH_DELAY_MS);
  }, { immediate: true });

  onUnmounted(() => {
    if (timer) clearTimeout(timer);
    asked++;
  });

  return { results, searching };
}
