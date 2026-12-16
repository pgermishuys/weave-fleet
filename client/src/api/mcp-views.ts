import type { MachineTarget } from "@/lib/machine-target";
import { apiFetchOn } from "@/lib/api-client";

/** A view Fleet serves for a call: where, whether it's live (its session runs), and whether Fleet kept a copy. */
export interface McpViewInfo {
  viewId: string;
  path: string;
  server: string;
  live: boolean;
  kept: boolean;
  prefersBorder: boolean;
}

async function post<T>(machine: MachineTarget, path: string, body: unknown): Promise<T> {
  const response = await apiFetchOn(machine.connection, path, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body),
  });
  if (!response.ok) {
    let reason = "";
    try {
      reason = ((await response.json()) as { error?: string })?.error ?? "";
    } catch {
      // No reason in the body.
    }
    throw new Error(reason || `Fleet couldn't reach the view (${response.status}).`);
  }
  return (await response.json()) as T;
}

/** The view under the session's call: the copy Fleet kept, or the server's, fetched now. Throws with the reason it can't. */
export function openMcpView(machine: MachineTarget, sessionId: string, callId: string, server: string, uri: string): Promise<McpViewInfo> {
  return post(machine, `/api/sessions/${encodeURIComponent(sessionId)}/mcp-views`, { callId, server, uri });
}

/** A tool call from the view, passed on to the harness, which asks the user first. Resolves to MCP's call result. */
export function callMcpViewTool(machine: MachineTarget, sessionId: string, viewId: string, name: string, args: Record<string, unknown>): Promise<unknown> {
  return post(machine, `/api/sessions/${encodeURIComponent(sessionId)}/mcp-views/${encodeURIComponent(viewId)}/call`, { name, arguments: args });
}

/** A resource the view reads from its server, passed on to the harness. Resolves to MCP's read result. */
export function readMcpViewResource(machine: MachineTarget, sessionId: string, viewId: string, uri: string): Promise<unknown> {
  return post(machine, `/api/sessions/${encodeURIComponent(sessionId)}/mcp-views/${encodeURIComponent(viewId)}/read`, { uri });
}
