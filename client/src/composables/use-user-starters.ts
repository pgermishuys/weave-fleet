import { computed } from "vue";
import { randomId } from "@/lib/random-id";
import { parseUserStarters, USER_STARTERS_PREFERENCE_KEY, type UserStarter } from "@/lib/starters";
import { usePreferencesStore } from "@/stores/preferences";

/** The starters the person kept, saved per user in the machine's preferences. Plain text: every harness reads them the same. */
export function useUserStarters() {
  const preferences = usePreferencesStore();
  preferences.ensureLoaded();

  const starters = computed(() => parseUserStarters(preferences.get(USER_STARTERS_PREFERENCE_KEY, "[]")));

  function save(next: UserStarter[]): Promise<void> {
    return preferences.set(USER_STARTERS_PREFERENCE_KEY, JSON.stringify(next));
  }

  async function add(label: string, text: string): Promise<UserStarter> {
    const starter: UserStarter = { id: randomId(), label: label.trim(), text: text.trim() };
    await save([...starters.value, starter]);
    return starter;
  }

  function update(id: string, label: string, text: string): Promise<void> {
    return save(starters.value.map((s) => (s.id === id ? { ...s, label: label.trim(), text: text.trim() } : s)));
  }

  function remove(id: string): Promise<void> {
    return save(starters.value.filter((s) => s.id !== id));
  }

  return { starters, add, update, remove };
}
