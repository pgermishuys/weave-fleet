import { flushPromises, mount } from "@vue/test-utils";
import { createPinia, setActivePinia } from "pinia";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import McpViewCard from "@/components/session/McpViewCard.vue";
import type { McpViewRef } from "@/lib/mcp-views";
import { useCanvasesStore } from "@/stores/canvases";

const openMcpView = vi.fn();
vi.mock("@/api/mcp-views", () => ({
  openMcpView: (...args: unknown[]) => openMcpView(...args),
  callMcpViewTool: vi.fn(),
  readMcpViewResource: vi.fn(),
}));

// The view under a call (views from MCP tools). Invented server: harbor-metrics.
const view: McpViewRef = { server: "harbor-metrics", uri: "ui://harbor-metrics/latency", result: { content: [] } };
const live = { viewId: "0123456789abcdef0123456789abcdef", path: "/pages/mcp/0123456789abcdef0123456789abcdef/", server: "harbor-metrics", live: true, kept: true, prefersBorder: false };

let wrapper: { unmount(): void } | undefined;

function card() {
  const mounted = mount(McpViewCard, { props: { sessionId: "ses-1", callId: "call-1", view, toolInput: { service: "harbor-api" } } });
  wrapper = mounted;
  return mounted;
}

beforeEach(() => {
  setActivePinia(createPinia());
  openMcpView.mockReset();
});

afterEach(() => {
  wrapper?.unmount();
  wrapper = undefined;
});

describe("McpViewCard", () => {
  it("draws the server's view sandboxed under the call, named for its server", async () => {
    openMcpView.mockResolvedValue(live);
    const view = card();
    await flushPromises();

    expect(openMcpView).toHaveBeenCalledWith(expect.anything(), "ses-1", "call-1", "harbor-metrics", "ui://harbor-metrics/latency");
    expect(view.text()).toContain("harbor-metrics view");
    const frame = view.get("[data-testid='mcp-view-frame']");
    expect(frame.attributes("sandbox")).toBe("allow-scripts allow-forms");
    expect(frame.attributes("src")).toContain("/pages/mcp/0123456789abcdef0123456789abcdef/");
    expect(frame.attributes("style")).toContain("height: 320px");
    expect(view.find("[data-testid='mcp-view-saved']").exists()).toBe(false);
  });

  it("says why it couldn't show the view, and Try again asks once more", async () => {
    openMcpView.mockRejectedValueOnce(new Error("The harbor-metrics server isn't connected.")).mockResolvedValueOnce(live);
    const view = card();
    await flushPromises();

    const error = view.get("[data-testid='mcp-view-error']");
    expect(error.text()).toContain("Couldn't show the harbor-metrics view.");
    expect(error.text()).toContain("The harbor-metrics server isn't connected.");
    await error.get("button").trigger("click");
    await flushPromises();

    expect(openMcpView).toHaveBeenCalledTimes(2);
    expect(view.find("[data-testid='mcp-view-frame']").exists()).toBe(true);
  });

  it("marks a saved copy as not live", async () => {
    openMcpView.mockResolvedValue({ ...live, live: false });
    const view = card();
    await flushPromises();

    expect(view.get("[data-testid='mcp-view-saved']").text()).toBe("Saved view, not live");
  });

  it("Show text only hides the view, and Open in side panel opens it as a tab", async () => {
    openMcpView.mockResolvedValue(live);
    const view = card();
    await flushPromises();

    await view.get("[data-testid='mcp-view-open-panel']").trigger("click");
    const canvases = useCanvasesStore();
    const tab = canvases.sessionCanvases("ses-1").canvases.find((canvas) => canvas.kind === "mcp-view");
    expect(tab?.mcpView).toMatchObject({ callId: "call-1", title: "harbor-metrics view", toolInput: { service: "harbor-api" } });

    await view.get("[data-testid='mcp-view-toggle']").trigger("click");
    expect(view.find("[data-testid='mcp-view-frame']").exists()).toBe(false);
    expect(view.get("[data-testid='mcp-view-toggle']").text()).toBe("Show view");
  });
});
