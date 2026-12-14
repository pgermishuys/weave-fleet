import { shallowRef } from "vue";
import { liveTarget, type MachineTarget } from "@/lib/machine-target";

/**
 * Declared canvas kinds (Plan): a package describes a kind, the server keeps its JSON state with a version, and the tab
 * draws it in a sandboxed frame the package ships. The frame talks to the tab through the canvas SDK, by postMessage:
 * the tab reads only messages from its own frame (`readCanvasMessage`) and answers with the state or a write's result.
 */

/** A kind the server declares: `GET /api/canvas-kinds`. */
export interface DeclaredKind {
  id: string;
  title: string;
  icon: string;
  description: string;
  /** The mod that declares it (`mod.json`); absent for a kind Fleet ships. */
  mod?: string;
  /** `frame`: the package's page in a sandboxed frame. `pane`: the mod's `Pane` hook draws it. */
  view: "frame" | "pane";
  /** The id the mod gave it: the `kind` its hooks see. */
  localId?: string;
  /** A draft's kind, offered only in the session that wrote it. */
  draft?: boolean;
}

/** What a declared canvas's tab holds: the state the server has, and who made the version that's showing. */
export interface DeclaredCanvasData {
  state: unknown;
  title: string;
  /** "you" for the user's own change, "agent" for the agent's, as the frame hears it. */
  by: "you" | "agent" | null;
}

/** Where the server serves a kind's frame (the package's index page). */
export function declaredFrameAddress(kind: string): string {
  return `/pages/kinds/${encodeURIComponent(kind)}/`;
}

export type CanvasFrameMessage =
  | { type: "fleet:canvas-hello" }
  | { type: "fleet:canvas-write"; id: number; patch: unknown[]; ifVersion: number }
  | { type: "fleet:canvas-reply"; text: string }
  | { type: "fleet:canvas-attention"; label: string };

const MAX_PATCH_LENGTH = 256 * 1024;
const MAX_REPLY_LENGTH = 64 * 1024;

/** The message in `data` if it's one the canvas SDK sends and is well formed; null for anything else. */
export function readCanvasMessage(data: unknown): CanvasFrameMessage | null {
  if (data === null || typeof data !== "object") return null;
  const message = data as Record<string, unknown>;

  switch (message.type) {
    case "fleet:canvas-hello":
      return { type: "fleet:canvas-hello" };
    case "fleet:canvas-write": {
      const { id, patch, ifVersion } = message;
      if (typeof id !== "number" || !Number.isInteger(id) || !Array.isArray(patch) || typeof ifVersion !== "number" || !Number.isInteger(ifVersion)) {
        return null;
      }
      try {
        if (JSON.stringify(patch).length > MAX_PATCH_LENGTH) return null;
      } catch {
        return null;
      }
      return { type: "fleet:canvas-write", id, patch, ifVersion };
    }
    case "fleet:canvas-reply":
      return typeof message.text === "string" && message.text.trim() && message.text.length <= MAX_REPLY_LENGTH
        ? { type: "fleet:canvas-reply", text: message.text }
        : null;
    case "fleet:canvas-attention":
      return { type: "fleet:canvas-attention", label: typeof message.label === "string" ? message.label.slice(0, 80) : "" };
    default:
      return null;
  }
}

export function canvasStateMessage(state: unknown, version: number, by: DeclaredCanvasData["by"], canWrite: boolean) {
  return { type: "fleet:canvas-state", state, version, by, canWrite };
}

export type WriteResult =
  | { ok: true; version: number; state: unknown }
  | { ok: false; stale: boolean; version?: number; state?: unknown; error: string };

export function writeResultMessage(id: number, result: WriteResult) {
  return { type: "fleet:canvas-write-result", id, ...result };
}

/** The user's change to a declared canvas: a JSON Patch at the version the frame drew. A 409 says it moved on, with where it is now. */
export async function writeDeclaredCanvas(
  target: MachineTarget,
  sessionId: string,
  canvasId: string,
  patch: unknown[],
  ifVersion: number,
): Promise<WriteResult> {
  try {
    const { data, error, response } = await target.api.PATCH("/api/sessions/{id}/canvases/{canvasId}/state", {
      params: { path: { id: sessionId, canvasId } },
      body: { patch: patch as never, ifVersion },
    });
    if (data) return { ok: true, version: Number(data.version), state: data.state };
    if (response.status === 409 && error && "version" in error) {
      return { ok: false, stale: true, version: Number(error.version), state: error.state, error: error.error };
    }
    const reason = error && "error" in error && typeof error.error === "string" ? error.error : "";
    return { ok: false, stale: false, error: reason || "Couldn't save that change." };
  } catch {
    return { ok: false, stale: false, error: "Couldn't reach Fleet." };
  }
}

// The kinds the server declared, once per page load and only with Labs → Canvas kinds on; the canvas registry gets one
// generic contribution for each (lib/canvas-registry.ts), so a new package needs no client code.
let kinds: { sessionId: string; list: Promise<DeclaredKind[]> } | null = null;

/** The kinds the server declares for the session (a draft mod's are the session's own). */
export function loadDeclaredKinds(sessionId = ""): Promise<DeclaredKind[]> {
  if (kinds?.sessionId !== sessionId) {
    kinds = {
      sessionId,
      list: liveTarget().api.GET("/api/canvas-kinds", { params: { query: sessionId ? { sessionId } : {} } }).then(
        ({ data }) => (data ?? []).map((kind): DeclaredKind => ({
          id: kind.id,
          title: kind.title,
          icon: kind.icon,
          description: kind.description,
          ...(kind.mod ? { mod: kind.mod } : {}),
          view: kind.view === "pane" ? "pane" : "frame",
          ...(kind.localId ? { localId: kind.localId } : {}),
          ...(kind.draft ? { draft: true } : {}),
        })),
        () => [],
      ),
    };
  }
  return kinds.list;
}

/** Forgets what was loaded, for the next load (the switch changed, or a test). */
export function forgetDeclaredKinds(): void {
  kinds = null;
}

// A dot on a declared canvas's tab, from `fleetCanvas.attention(label)`: the label by tab id, until the user opens the tab.
export const declaredAttention = shallowRef<Readonly<Record<string, string>>>({});

export function noteAttention(tabId: string, label: string): void {
  declaredAttention.value = { ...declaredAttention.value, [tabId]: label || "Needs attention" };
}

export function clearAttention(tabId: string): void {
  if (!(tabId in declaredAttention.value)) return;
  const rest = { ...declaredAttention.value };
  delete rest[tabId];
  declaredAttention.value = rest;
}
