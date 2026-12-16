import type { PageTheme } from "@/lib/page-theme-core";

/**
 * Views from MCP tools (MCP Apps, SEP-1865; Settings → Labs). A tool's result can name an HTML view its MCP server
 * ships (`ui://…`); Fleet draws it under the call in a sandboxed frame and talks to it over postMessage with JSON-RPC.
 * The view gets the call's input and result, and may call its own server's tools: Fleet passes each call to the
 * session's harness, which asks the user as it would for the agent. Fleet never answers a call itself.
 */

export const MCP_VIEWS_PREFERENCE_KEY = "McpViews";

/** How tall a view starts under its call; it may ask for more, up to {@link MCP_VIEW_MAX_HEIGHT}, and then scrolls. */
export const MCP_VIEW_HEIGHT = 320;
export const MCP_VIEW_MAX_HEIGHT = 560;
/** The shortest a view that reports its size is drawn. */
const MCP_VIEW_MIN_HEIGHT = 80;

/** The MCP Apps protocol version Fleet speaks. */
export const MCP_APPS_PROTOCOL_VERSION = "2026-01-26";

/**
 * The view a tool call's result names, as harness adapters put it on the call's metadata (`metadata.mcpApp`): the
 * server, its `ui://` resource, and the result the view is given (the server's own content blocks, not the text the
 * agent saw).
 */
export interface McpViewRef {
  server: string;
  uri: string;
  result: McpToolResult;
}

/** An MCP tool result as a view receives it. */
export interface McpToolResult {
  content: unknown[];
  structuredContent?: unknown;
  _meta?: Record<string, unknown>;
  isError?: boolean;
}

function asRecord(value: unknown): Record<string, unknown> | null {
  return value !== null && typeof value === "object" && !Array.isArray(value) ? (value as Record<string, unknown>) : null;
}

/** The view a call's metadata names, or undefined for a call without one. */
export function readMcpViewRef(metadata: Record<string, unknown> | null | undefined): McpViewRef | undefined {
  const app = asRecord(metadata?.mcpApp);
  const server = app?.server;
  const uri = app?.resourceUri;
  if (typeof server !== "string" || !server || typeof uri !== "string" || !uri.startsWith("ui://")) return undefined;
  const meta = asRecord(app?.meta);
  return {
    server,
    uri,
    result: {
      content: Array.isArray(app?.content) ? app.content : [],
      ...(app?.structuredContent === undefined ? {} : { structuredContent: app.structuredContent }),
      ...(meta ? { _meta: meta } : {}),
    },
  };
}

/**
 * The messages with every call's view left out, for when views are off in Labs: a session recorded while they were on
 * then folds and draws exactly as Fleet does without them. The same array when no call has a view.
 */
export function withoutMcpViews<T extends { tools?: readonly object[] }>(messages: T[]): T[] {
  const hasView = (tool: object) => (tool as { mcpView?: McpViewRef }).mcpView !== undefined;
  if (!messages.some((message) => message.tools?.some(hasView))) return messages;
  return messages.map((message) => message.tools?.some(hasView)
    ? { ...message, tools: message.tools.map((tool) => (hasView(tool) ? { ...tool, mcpView: undefined } : tool)) }
    : message);
}

/** A view's reported height as the height of its frame under the call. */
export function inlineViewHeight(reported: number): number {
  return Math.min(MCP_VIEW_MAX_HEIGHT, Math.max(MCP_VIEW_MIN_HEIGHT, Math.ceil(reported)));
}

/** The standard MCP Apps style variables, from Fleet's theme as pages get it (`--fleet-*`). */
export function mcpViewStyleVariables(theme: PageTheme): Record<string, string> {
  const v = theme.variables;
  const pairs: [string, string | undefined][] = [
    ["--color-background-primary", v["--fleet-bg"]],
    ["--color-background-secondary", v["--fleet-surface"]],
    ["--color-text-primary", v["--fleet-text"]],
    ["--color-text-secondary", v["--fleet-muted"]],
    ["--color-text-danger", v["--fleet-danger"]],
    ["--color-border-primary", v["--fleet-border"]],
    ["--color-ring-primary", v["--fleet-accent"]],
    ["--font-sans", v["--fleet-font-sans"]],
    ["--font-mono", v["--fleet-font-mono"]],
    ["--border-radius-md", v["--fleet-radius"]],
  ];
  return Object.fromEntries(pairs.filter((pair): pair is [string, string] => Boolean(pair[1])));
}

/** What the bridge asks of the card that holds the view. */
export interface McpViewHost {
  /** A call of one of the view's server's tools, passed on to the harness. Resolves to MCP's call result. */
  callTool(name: string, args: Record<string, unknown>): Promise<unknown>;
  /** A resource of the view's server, passed on to the harness. Resolves to MCP's read result. */
  readResource(uri: string): Promise<unknown>;
  /** Opens a web address the view links to, outside Fleet. */
  openLink(url: string): void;
  /** The view's own height, for its frame. */
  resize(height: number): void;
  /** What the view is told about Fleet (theme, size); read on each initialize and change. */
  hostContext(): Record<string, unknown>;
}

export interface McpViewBridgeOptions {
  /** Posts a message to the view's frame. */
  send(message: unknown): void;
  host: McpViewHost;
  /** The call's input, which the view gets once it's ready. */
  toolInput: Record<string, unknown>;
  /** The call's result, which the view gets after its input. */
  toolResult: McpToolResult;
  /** A saved view, not live: its requests to the server are refused. */
  readOnly: boolean;
  hostVersion: string;
}

export interface McpViewBridge {
  /** A message from the view's frame (only ever from that frame: the card checks). */
  receive(data: unknown): void;
  /** Fleet's theme changed. */
  contextChanged(): void;
  /** The view is going away: it's told, and nothing more goes to it. */
  teardown(): void;
}

const METHOD_NOT_FOUND = -32601;
const INVALID_PARAMS = -32602;
const REFUSED = -32000;
const MAX_MESSAGE_LENGTH = 256 * 1024;

function size(data: unknown): number {
  try {
    return JSON.stringify(data)?.length ?? 0;
  } catch {
    return Number.POSITIVE_INFINITY;
  }
}

function webAddress(url: unknown): string | null {
  if (typeof url !== "string") return null;
  try {
    const parsed = new URL(url);
    return parsed.protocol === "https:" || parsed.protocol === "http:" ? parsed.href : null;
  } catch {
    return null;
  }
}

/**
 * Fleet's side of the MCP Apps bridge. The view initializes, says it's ready, and gets the call's input then result.
 * After that it may call its server's tools and read its resources (both passed on to the harness), open a link, and
 * report its size. Fleet takes nothing into the agent's context and sends no message for the view.
 */
export function createMcpViewBridge(options: McpViewBridgeOptions): McpViewBridge {
  const { host } = options;
  let phase: "new" | "initializing" | "ready" = "new";
  let ended = false;
  let nextId = 1;

  const post = (message: Record<string, unknown>): void => {
    if (!ended) options.send({ jsonrpc: "2.0", ...message });
  };
  const reply = (id: string | number, result: unknown): void => post({ id, result });
  const fail = (id: string | number, code: number, message: string): void => post({ id, error: { code, message } });
  const notify = (method: string, params: unknown): void => post({ method, params });

  const relay = (id: string | number, pending: Promise<unknown>): void => {
    pending.then(
      (result) => reply(id, result),
      (error: unknown) => fail(id, REFUSED, error instanceof Error ? error.message : String(error)),
    );
  };

  const request = (id: string | number, method: string, params: Record<string, unknown>): void => {
    switch (method) {
      case "ui/initialize":
        // A view the frame loaded again starts over: it gets its input and result again once it's ready.
        phase = "initializing";
        reply(id, {
          protocolVersion: MCP_APPS_PROTOCOL_VERSION,
          hostInfo: { name: "Weave Fleet", version: options.hostVersion },
          hostCapabilities: {
            openLinks: {},
            ...(options.readOnly ? {} : { serverTools: {}, serverResources: {} }),
          },
          hostContext: host.hostContext(),
        });
        return;
      case "ping":
        reply(id, {});
        return;
      case "ui/request-display-mode":
        reply(id, { mode: "inline" });
        return;
      case "tools/call":
      case "resources/read": {
        if (phase !== "ready") return fail(id, REFUSED, "The view hasn't finished starting.");
        if (options.readOnly) return fail(id, REFUSED, "This is a saved view: it can't reach its server.");
        if (method === "tools/call") {
          const name = params.name;
          const args = params.arguments;
          if (typeof name !== "string" || !name || (args !== undefined && (args === null || typeof args !== "object" || Array.isArray(args)))) {
            return fail(id, INVALID_PARAMS, "tools/call needs a tool name and an arguments object.");
          }
          return relay(id, host.callTool(name, (args as Record<string, unknown>) ?? {}));
        }
        if (typeof params.uri !== "string" || !params.uri) return fail(id, INVALID_PARAMS, "resources/read needs a uri.");
        return relay(id, host.readResource(params.uri));
      }
      case "ui/open-link": {
        const url = webAddress(params.url);
        if (!url) return fail(id, INVALID_PARAMS, "Fleet opens only web addresses.");
        host.openLink(url);
        reply(id, {});
        return;
      }
      case "ui/message":
      case "ui/update-model-context":
        fail(id, REFUSED, "Fleet doesn't take messages or context from views.");
        return;
      default:
        fail(id, METHOD_NOT_FOUND, `Fleet doesn't support ${method}.`);
    }
  };

  const notification = (method: string, params: Record<string, unknown>): void => {
    if (method === "ui/notifications/initialized") {
      if (phase !== "initializing") return;
      phase = "ready";
      notify("ui/notifications/tool-input", { arguments: options.toolInput });
      notify("ui/notifications/tool-result", options.toolResult);
      return;
    }
    if (method === "ui/notifications/size-changed") {
      const height = params.height;
      if (typeof height === "number" && Number.isFinite(height) && height >= 0) host.resize(height);
    }
  };

  return {
    receive(data) {
      if (ended || size(data) > MAX_MESSAGE_LENGTH) return;
      const message = asRecord(data);
      if (!message || message.jsonrpc !== "2.0" || typeof message.method !== "string") return;
      const params = asRecord(message.params) ?? {};
      const id = message.id;
      if (typeof id === "string" || typeof id === "number") request(id, message.method, params);
      else if (id === undefined) notification(message.method, params);
    },
    contextChanged() {
      if (phase === "ready") notify("ui/notifications/host-context-changed", host.hostContext());
    },
    teardown() {
      if (ended) return;
      post({ id: `fleet-teardown-${nextId++}`, method: "ui/resource-teardown", params: { reason: "The view was closed." } });
      ended = true;
    },
  };
}
