import { describe, expect, it, vi } from "vitest";
import { createMcpViewBridge, inlineViewHeight, readMcpViewRef, withoutMcpViews, type McpViewHost } from "@/lib/mcp-views";

// Views from MCP tools (MCP Apps): the view a call's metadata names, and Fleet's side of the JSON-RPC bridge.
// Invented server: harbor-metrics.

const metadata = {
  mcpApp: {
    server: "harbor-metrics",
    resourceUri: "ui://harbor-metrics/latency",
    content: [{ type: "text", text: "p95 now 212 ms" }],
    structuredContent: { points: [180, 212] },
  },
};

describe("readMcpViewRef", () => {
  it("reads the server, the ui:// resource and the result the view gets", () => {
    expect(readMcpViewRef(metadata)).toEqual({
      server: "harbor-metrics",
      uri: "ui://harbor-metrics/latency",
      result: { content: [{ type: "text", text: "p95 now 212 ms" }], structuredContent: { points: [180, 212] } },
    });
  });

  it("is nothing for a call without a view, or a resource that isn't ui://", () => {
    expect(readMcpViewRef({})).toBeUndefined();
    expect(readMcpViewRef(undefined)).toBeUndefined();
    expect(readMcpViewRef({ mcpApp: { server: "harbor-metrics", resourceUri: "https://evil.example/view" } })).toBeUndefined();
  });
});

describe("withoutMcpViews", () => {
  it("leaves the views out when they're off, and hands back the same messages when there are none", () => {
    const ref = readMcpViewRef(metadata)!;
    const plain = [{ id: "a", tools: [{ id: "t" }] }];
    const withView = [{ id: "a", tools: [{ id: "t", mcpView: ref }, { id: "r" }] }, { id: "b" }];

    expect(withoutMcpViews(plain)).toBe(plain);
    const out = withoutMcpViews(withView);
    expect(out[0]!.tools!.map((tool) => (tool as { mcpView?: unknown }).mcpView)).toEqual([undefined, undefined]);
    expect(out[1]).toBe(withView[1]);
  });
});

describe("inlineViewHeight", () => {
  it("grows to 560 at most and keeps a floor", () => {
    expect(inlineViewHeight(900)).toBe(560);
    expect(inlineViewHeight(410.2)).toBe(411);
    expect(inlineViewHeight(5)).toBe(80);
  });
});

function setup(options: { readOnly?: boolean; host?: Partial<McpViewHost> } = {}) {
  const sent: Record<string, unknown>[] = [];
  const host: McpViewHost = {
    callTool: vi.fn(async (name: string) => ({ content: [{ type: "text", text: `ran ${name}` }] })),
    readResource: vi.fn(async () => ({ contents: [] })),
    openLink: vi.fn(),
    resize: vi.fn(),
    hostContext: () => ({ theme: "dark" }),
    ...options.host,
  };
  const bridge = createMcpViewBridge({
    send: (message) => sent.push(message as Record<string, unknown>),
    host,
    toolInput: { service: "harbor-api" },
    toolResult: { content: [{ type: "text", text: "p95 now 212 ms" }] },
    readOnly: options.readOnly ?? false,
    hostVersion: "1.2.3",
  });
  const ready = () => {
    bridge.receive({ jsonrpc: "2.0", id: 1, method: "ui/initialize", params: {} });
    bridge.receive({ jsonrpc: "2.0", method: "ui/notifications/initialized", params: {} });
  };
  return { bridge, sent, host, ready };
}

const flush = () => new Promise((resolve) => setTimeout(resolve, 0));

describe("createMcpViewBridge", () => {
  it("answers initialize with Fleet and its theme, then gives the view the call's input and result once it's ready", () => {
    const { bridge, sent } = setup();
    bridge.receive({ jsonrpc: "2.0", id: 1, method: "ui/initialize", params: {} });

    expect(sent[0]).toMatchObject({
      id: 1,
      result: { hostInfo: { name: "Weave Fleet", version: "1.2.3" }, hostContext: { theme: "dark" }, hostCapabilities: { serverTools: {} } },
    });
    expect(sent).toHaveLength(1);

    bridge.receive({ jsonrpc: "2.0", method: "ui/notifications/initialized", params: {} });
    expect(sent.slice(1).map((m) => m.method)).toEqual(["ui/notifications/tool-input", "ui/notifications/tool-result"]);
    expect(sent[1]!.params).toEqual({ arguments: { service: "harbor-api" } });
  });

  it("passes the view's tool calls to the harness and its answer back", async () => {
    const { bridge, sent, host, ready } = setup();
    ready();

    bridge.receive({ jsonrpc: "2.0", id: 7, method: "tools/call", params: { name: "get_latency", arguments: { window: "7d" } } });
    await flush();

    expect(host.callTool).toHaveBeenCalledWith("get_latency", { window: "7d" });
    expect(sent.at(-1)).toEqual({ jsonrpc: "2.0", id: 7, result: { content: [{ type: "text", text: "ran get_latency" }] } });
  });

  it("refuses calls before the view is ready, from a saved view, and messages for the agent", async () => {
    const early = setup();
    early.bridge.receive({ jsonrpc: "2.0", id: 2, method: "tools/call", params: { name: "get_latency" } });
    expect(early.sent.at(-1)).toMatchObject({ id: 2, error: { code: -32000 } });

    const saved = setup({ readOnly: true });
    saved.ready();
    saved.bridge.receive({ jsonrpc: "2.0", id: 3, method: "tools/call", params: { name: "get_latency" } });
    saved.bridge.receive({ jsonrpc: "2.0", id: 4, method: "ui/message", params: { role: "user", content: { type: "text", text: "hi" } } });
    await flush();
    expect(saved.host.callTool).not.toHaveBeenCalled();
    expect(saved.sent.find((m) => m.id === 3)).toMatchObject({ error: { message: "This is a saved view: it can't reach its server." } });
    expect(saved.sent.find((m) => m.id === 4)).toMatchObject({ error: { code: -32000 } });
    expect(saved.sent[0]).toMatchObject({ result: { hostCapabilities: { openLinks: {} } } });
    expect((saved.sent[0]!.result as { hostCapabilities: object }).hostCapabilities).not.toHaveProperty("serverTools");
  });

  it("a failed call goes back to the view as an error with the reason", async () => {
    const { bridge, sent, ready } = setup({ host: { callTool: vi.fn(async () => { throw new Error("The session isn't running."); }) } });
    ready();

    bridge.receive({ jsonrpc: "2.0", id: 9, method: "tools/call", params: { name: "set_alert" } });
    await flush();

    expect(sent.at(-1)).toEqual({ jsonrpc: "2.0", id: 9, error: { code: -32000, message: "The session isn't running." } });
  });

  it("opens only web links, reports the view's height and ignores what isn't JSON-RPC", () => {
    const { bridge, sent, host } = setup();

    bridge.receive({ jsonrpc: "2.0", id: 5, method: "ui/open-link", params: { url: "javascript:alert(1)" } });
    bridge.receive({ jsonrpc: "2.0", id: 6, method: "ui/open-link", params: { url: "https://harbor.example/dash" } });
    bridge.receive({ jsonrpc: "2.0", method: "ui/notifications/size-changed", params: { height: 420 } });
    bridge.receive({ type: "fleet:page-reply", text: "not for this bridge" });
    bridge.receive({ jsonrpc: "2.0", id: 8, method: "sampling/createMessage", params: {} });

    expect(host.openLink).toHaveBeenCalledOnce();
    expect(host.openLink).toHaveBeenCalledWith("https://harbor.example/dash");
    expect(host.resize).toHaveBeenCalledWith(420);
    expect(sent.find((m) => m.id === 5)).toMatchObject({ error: { code: -32602 } });
    expect(sent.find((m) => m.id === 8)).toMatchObject({ error: { code: -32601 } });
  });

  it("a view loaded again starts over, and after teardown nothing more goes to it", () => {
    const { bridge, sent, ready } = setup();
    ready();
    ready();
    expect(sent.filter((m) => m.method === "ui/notifications/tool-result")).toHaveLength(2);

    bridge.teardown();
    const count = sent.length;
    expect(sent.at(-1)).toMatchObject({ method: "ui/resource-teardown" });
    bridge.receive({ jsonrpc: "2.0", id: 10, method: "ping" });
    bridge.contextChanged();
    expect(sent).toHaveLength(count);
  });
});
