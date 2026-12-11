import { shallowRef } from "vue";

/**
 * "Add tag…" asked from outside the header (its ⋯ menu, a session row's right-click menu): the session whose header
 * should open its tag input. The header takes the request when it shows that session, so a row's menu can ask for a
 * session it is about to open.
 */
const requested = shallowRef<string | null>(null);

export function requestAddTag(sessionId: string): void {
  requested.value = sessionId;
}

export function useTagRequest() {
  return {
    requested,
    clear: () => { requested.value = null; },
  };
}
