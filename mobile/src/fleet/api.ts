// Fleet's REST API on one machine, with that machine's device key. No React Native in here.
import type { CreateSessionResponse, HarnessCatalog, HarnessInfo, RepositoryScanResponse, RepositoryWorktreesResponse, SessionListItem } from "@fleet/api/client";
import type { NewSessionRequest } from "@fleet/lib/new-session-request";
import type { PermissionAsk } from "@fleet/composables/use-session-permissions";
import type { ServerCanvasSnapshot } from "@fleet/lib/server-canvas";
import type { ContextBreakdown } from "@fleet/lib/context-breakdown";
import type { AttachedFile } from "@fleet/lib/attached-files";
import type { TerminalSummary } from "./terminal-core";
import type { Machine } from "~/fleet/machines-core";
import type { Grant, ListedMachine } from "~/fleet/your-fleet-core";
import type { ProjectSummary } from "~/fleet/projects-core";
import { PROBE_TIMEOUT_MS, REQUEST_TIMEOUT_MS } from "~/fleet/reach-core";

export type { SessionListItem, PermissionAsk };

export class FleetError extends Error {
  constructor(message: string, readonly status: number) {
    super(message);
  }
}

const id = encodeURIComponent;

/** `fetch`, called off by `signal` or after `timeoutMs` (0: never): a machine gone quiet doesn't hold it for ever. */
export async function fetchWithin(url: string, init: RequestInit, timeoutMs: number): Promise<Response> {
  const controller = new AbortController();
  const outer = init.signal;
  if (outer?.aborted) throw new Error("aborted");
  const onAbort = () => controller.abort();
  outer?.addEventListener("abort", onAbort);
  const timer = timeoutMs > 0 ? setTimeout(() => controller.abort(), timeoutMs) : null;
  try {
    return await fetch(url, { ...init, signal: controller.signal });
  } finally {
    if (timer) clearTimeout(timer);
    outer?.removeEventListener("abort", onAbort);
  }
}

/**
 * `onSignedOut` runs on a 401: the machine removed this phone, so the machine reads "signed out" instead of every call
 * failing loudly. `onUnreachable` runs when a read can't reach the machine: it picks again among the machine's
 * addresses (changing `machine.baseUrl`) and says whether it moved, and the read then goes once more.
 */
export function machineApi(machine: Pick<Machine, "baseUrl" | "token">, onSignedOut: () => void = () => {}, onUnreachable: () => Promise<boolean> = async () => false) {
  /**
   * `timeoutMs` (REQUEST_TIMEOUT_MS unless given; 0 for none) is how long the answer may take: a send that may rightly
   * take longer (a prompt held for a turn, a session being started) passes 0 and a `signal` that probes the machine.
   */
  async function request<T>(path: string, init: RequestInit & { timeoutMs?: number } = {}): Promise<T> {
    const { timeoutMs = REQUEST_TIMEOUT_MS, ...rest } = init;
    const send = () => fetchWithin(machine.baseUrl + path, {
      ...rest,
      headers: { Authorization: `Bearer ${machine.token}`, "Content-Type": "application/json", ...(rest.headers ?? {}) },
    }, timeoutMs);
    let response: Response;
    try {
      response = await send().catch(async (error: unknown) => {
        // Only reads go again: a write that never arrived can't be told from one whose answer was lost.
        if ((rest.method ?? "GET") !== "GET" || rest.signal?.aborted || !(await onUnreachable())) throw error;
        return send();
      });
    } catch {
      throw new FleetError("Fleet didn't answer.", 0);
    }
    if (response.status === 401) {
      onSignedOut();
      throw new FleetError("The machine removed this phone.", 401);
    }
    if (!response.ok) {
      const body = (await response.json().catch(() => null)) as { error?: string } | null;
      throw new FleetError(body?.error ?? `Fleet answered ${response.status}.`, response.status);
    }
    // Some answers (a question's, a permission's) are 200 with no body.
    const text = await response.text();
    return (text ? JSON.parse(text) : undefined) as T;
  }
  const post = <T>(path: string, body: unknown) => request<T>(path, { method: "POST", body: JSON.stringify(body) });

  return {
    /** Whether the machine answers at all, within PROBE_TIMEOUT_MS: any answer counts, no answer doesn't. */
    ping: async (): Promise<boolean> => {
      try {
        await fetchWithin(`${machine.baseUrl}/api/version`, {}, PROBE_TIMEOUT_MS);
        return true;
      } catch {
        return false;
      }
    },
    sessions: () => request<SessionListItem[]>("/api/sessions?limit=100&offset=0"),
    /** One project's sessions, newest first: the project screen reads more of them than the newest 100 across projects. */
    projectSessions: (projectId: string) => request<SessionListItem[]>(`/api/sessions?limit=300&offset=0&projectId=${id(projectId)}`),
    /** The machine's projects, which name and order the Projects screen's rows. */
    projects: () => request<ProjectSummary[]>("/api/projects"),
    /**
     * A new project on this machine, as the desktop's New project makes one; it has no sessions yet. `signal` calls it
     * off (the machine's connection dropped): it fails as "Fleet didn't answer.", and may or may not have arrived.
     */
    createProject: (name: string, description?: string, signal?: AbortSignal) =>
      request<ProjectSummary>("/api/projects", { method: "POST", body: JSON.stringify({ name, ...(description ? { description } : {}) }), signal }),
    /**
     * `correlationId` names the message: the machine takes a message sent again under the same one once.
     * `attachments` are pictures, base64, as the desktop sends a pasted image. `steer` sends it into a running turn (only
     * for a harness that steers), and as a turn of its own when there's none.
     */
    prompt: (
      sessionId: string,
      text: string,
      correlationId = `phone-${Date.now().toString(36)}`,
      attachments?: { mime: string; filename: string; data: string }[],
      delivery?: "steer",
      signal?: AbortSignal,
    ) =>
      request<{ correlationId: string; messageId?: string | null }>(`/api/sessions/${id(sessionId)}/prompt`, {
        method: "POST",
        body: JSON.stringify({
          text, agent: null, model: null, attachments: attachments?.length ? attachments : null, userMessageId: null, effort: null, correlationId,
          ...(delivery ? { delivery } : {}),
        }),
        signal,
        // Held for a whole turn when it isn't steered: `signal` calls it off if the machine goes instead.
        timeoutMs: 0,
      }),
    /**
     * Saves a file in the session's folder for the agent to read (the desktop's upload): the file's bytes are the body.
     * The machine refuses one over 25 MB, or once the session's files reach 100 MB, and says why.
     */
    uploadAttachment: async (sessionId: string, file: { uri: string; name: string; mime: string }) => {
      const body = await (await fetch(file.uri)).blob();
      return request<AttachedFile>(`/api/sessions/${id(sessionId)}/attachments?name=${id(file.name)}`, {
        method: "POST", headers: { "Content-Type": file.mime || "application/octet-stream" }, body, timeoutMs: 0,
      });
    },
    /** What the New session screen reads: the folders Fleet found, a repository's worktrees, the harnesses and what one offers in a folder. */
    repositories: () => request<RepositoryScanResponse>("/api/repositories"),
    worktrees: (path: string) => request<RepositoryWorktreesResponse>(`/api/repositories/worktrees?path=${id(path)}`),
    harnesses: () => request<HarnessInfo[]>("/api/harnesses"),
    catalog: (harnessType: string, directory?: string) =>
      request<HarnessCatalog>(`/api/harnesses/${id(harnessType)}/catalog${directory ? `?directory=${id(directory)}` : ""}`),
    /** Starts a session from the desktop's request builder's answer; the first message goes along as `initialPrompt`. */
    createSession: ({ directory, options }: NewSessionRequest, signal?: AbortSignal) =>
      // Making a worktree can take a while: `signal` calls it off if the machine goes instead.
      request<CreateSessionResponse>("/api/sessions", { method: "POST", body: JSON.stringify({ directory: directory ?? null, ...options }), signal, timeoutMs: 0 }),
    /** The session's long-press actions, as the desktop's session menu does them. Pinned goes at the end of Pinned. */
    pin: (sessionId: string) => request(`/api/sessions/${id(sessionId)}/pin`, { method: "PUT", body: JSON.stringify({ beforeSessionId: null }) }),
    unpin: (sessionId: string) => request(`/api/sessions/${id(sessionId)}/pin`, { method: "DELETE" }),
    rename: (sessionId: string, title: string) => request(`/api/sessions/${id(sessionId)}`, { method: "PATCH", body: JSON.stringify({ title }) }),
    /** Out of the lists; Fleet on the machine can restore it from Archived. */
    archive: (sessionId: string) => request(`/api/sessions/${id(sessionId)}/retention`, { method: "PATCH", body: JSON.stringify({ retentionStatus: "archived" }) }),
    /** Stops the turn the agent is on, as the desktop's Stop turn does; a page waiting for a pick ends unpicked. */
    abort: (sessionId: string) => post(`/api/sessions/${id(sessionId)}/abort`, {}),
    permissions: (sessionId: string) => request<PermissionAsk[]>(`/api/sessions/${id(sessionId)}/permissions`),
    replyPermission: (sessionId: string, requestId: string, reply: "once" | "always" | "reject") =>
      post(`/api/sessions/${id(sessionId)}/permissions/${id(requestId)}`, { reply }),
    answerQuestion: (sessionId: string, requestId: string, answers: string[][]) =>
      post(`/api/sessions/${id(sessionId)}/questions/${id(requestId)}/answer`, { answers }),
    /** What fills the context; null when the machine can't say (a Fleet from before it could, or nothing in it yet). */
    contextBreakdown: (sessionId: string) =>
      request<ContextBreakdown | undefined>(`/api/sessions/${id(sessionId)}/context/breakdown`).then((b) => b ?? null).catch(() => null),
    /** The session's terminals, oldest first; "Terminals are turned off." (404) when the machine has them off. */
    terminals: (sessionId: string) => request<TerminalSummary[]>(`/api/sessions/${id(sessionId)}/terminals`),
    /** Starts a shell in the session's folder, sized for the phone. */
    openTerminal: (sessionId: string, cols: number, rows: number) => post<TerminalSummary>(`/api/sessions/${id(sessionId)}/terminals`, { cols, rows }),
    /** Ends the shell and deletes its scrollback, on every screen that shows it. */
    closeTerminal: (sessionId: string, terminalId: string) => request(`/api/sessions/${id(sessionId)}/terminals/${id(terminalId)}`, { method: "DELETE" }),
    canvases: (sessionId: string) => request<ServerCanvasSnapshot[]>(`/api/sessions/${id(sessionId)}/canvases`),
    /** Sends the pick made on a waiting page, as the desktop's bar under the page does. */
    sendPageChoice: (sessionId: string, callId: string, value: string, summary: string) =>
      post(`/api/sessions/${id(sessionId)}/page-choices/${id(callId)}/send`, { value, summary }),
    /** After a restart cut a turn off: carry on, drop the card, or stop Fleet continuing sessions by itself. */
    continueInterrupted: (sessionId: string) => post(`/api/sessions/${id(sessionId)}/interruption/continue`, {}),
    dismissInterruption: (sessionId: string) => request(`/api/sessions/${id(sessionId)}/interruption`, { method: "DELETE" }),
    stopAutomatic: () => post("/api/sessions/interruptions/stop-automatic", {}),
    /** Where the machine says it answers now: its Tailscale name and IP, its local network addresses, its host name. */
    machine: () => request<{ id: string; addresses?: { url: string; kind: string }[] | null }>("/api/machine"),
    /** The machines this one is home to, each with its addresses in the owner's order. */
    machines: () => request<{ machines: ListedMachine[] }>("/api/machines"),
    /** Machines waiting to be added (they ran `fleet node pair`), as this machine sees them on Tailscale and its network. */
    found: () => request<{ machines: { machineId: string; name: string }[] }>("/api/machines/found"),
    /** The machine's switches (Settings → Labs among them), for Your Fleet. */
    /** The phone's own key on another machine in this machine's list: this machine makes it there and hands it over. */
    deviceGrant: (machineId: string) => request<Grant>(`/api/machines/${id(machineId)}/device-grant`, { method: "POST" }),
    /** Saves a machine's addresses in a new order on its home (every one of them, as home lists them). */
    reorderAddresses: (machineId: string, urls: string[]) => request(`/api/machines/${id(machineId)}`, { method: "PUT", body: JSON.stringify({ addresses: urls }) }),
    skipPageChoice: (sessionId: string, callId: string) => post(`/api/sessions/${id(sessionId)}/page-choices/${id(callId)}/skip`, {}),
  };
}

export type MachineApi = ReturnType<typeof machineApi>;
