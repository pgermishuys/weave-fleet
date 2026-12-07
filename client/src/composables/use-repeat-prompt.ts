import { computed, reactive } from "vue";
import { apiFetchOn } from "@/lib/api-client";
import type { MachineTarget } from "@/lib/machine-target";
import type { RepeatPromptMatch } from "@/lib/repeat-prompts";
import { REPEAT_HINT_PREFERENCE_KEY } from "@/lib/starters";
import { usePreferencesStore } from "@/stores/preferences";

/** What the line under a session's conversation says, if anything. */
export type RepeatHint =
  | { kind: "match"; prompt: string; match: RepeatPromptMatch }
  | { kind: "kept"; starterId: string; label: string }
  | { kind: "stopped" };

const hints = reactive<Record<string, RepeatHint | undefined>>({});
// Each send asks again; an answer to an older send is dropped.
const asked: Record<string, number> = {};

async function post(target: MachineTarget, path: string, body: unknown): Promise<Response | null> {
  try {
    return await apiFetchOn(target.connection, path, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(body),
    });
  } catch {
    return null;
  }
}

/**
 * After a send, asks the session's machine whether the person has sent a prompt like it before (3 sessions, 2 days).
 * Fleet compares its own saved messages: nothing goes to the agent and no model is asked. The line never blocks: it goes
 * away on typing, ✕ or the next send.
 */
export function useRepeatPrompt(sessionId: string, target: MachineTarget) {
  const preferences = usePreferencesStore();
  preferences.ensureLoaded();
  const isOn = computed(() => preferences.get(REPEAT_HINT_PREFERENCE_KEY, "true") !== "false");
  const hint = computed(() => hints[sessionId]);

  async function checkSent(prompt: string): Promise<void> {
    const ask = (asked[sessionId] ?? 0) + 1;
    asked[sessionId] = ask;
    hints[sessionId] = undefined;
    if (!isOn.value || !prompt.trim() || prompt.trim().startsWith("/")) return;

    const response = await post(target, "/api/prompts/repeats/check", { sessionId, text: prompt });
    if (!response?.ok || asked[sessionId] !== ask) return;
    const body = (await response.json().catch(() => null)) as { match?: RepeatPromptMatch | null } | null;
    if (body?.match && asked[sessionId] === ask) hints[sessionId] = { kind: "match", prompt, match: body.match };
  }

  /** ✕, typing, or a send: the line goes. */
  function dismiss(): void {
    hints[sessionId] = undefined;
  }

  /** "Not this one": prompts like it aren't suggested again. The machine keeps hashes of it, never the text. */
  async function muteThis(): Promise<void> {
    const current = hints[sessionId];
    hints[sessionId] = undefined;
    if (current?.kind === "match") await post(target, "/api/prompts/repeats/mute", { text: current.prompt });
  }

  /** "Stop suggesting": the switch in Settings → General goes off, and the line says where it is. */
  async function stopSuggesting(): Promise<void> {
    hints[sessionId] = { kind: "stopped" };
    await preferences.set(REPEAT_HINT_PREFERENCE_KEY, "false");
  }

  function kept(starterId: string, label: string): void {
    hints[sessionId] = { kind: "kept", starterId, label };
  }

  return { hint, isOn, checkSent, dismiss, muteThis, stopSuggesting, kept };
}

/** For tests: forget every line. */
export function resetRepeatHints(): void {
  for (const key of Object.keys(hints)) delete hints[key];
  for (const key of Object.keys(asked)) delete asked[key];
}
