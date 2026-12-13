import { BROWSER_ACTIONS } from "./canvas-actions-fixture";
import { flushPromises, mount, type VueWrapper } from "@vue/test-utils";
import { defineComponent, h, KeepAlive, ref } from "vue";
import { createPinia, setActivePinia } from "pinia";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import BrowserCanvas from "@/components/canvas/BrowserCanvas.vue";
import { useAgentBrowserStore } from "@/stores/agent-browser";
import { useAppRunsStore } from "@/stores/app-runs";

/**
 * Characterises the Browser canvas as it is today (canvas-engine piece S0-B): Back / Forward / Reload, the address
 * bar's shorthand, the port picker, open in a new tab, the You / Agent toggle, the strip's Stop and Restart, and the
 * reload on reconnect. Behaviour only; no product change.
 */

const { apiFetchMock, reconnectHandlers } = vi.hoisted(() => ({
  apiFetchMock: vi.fn(),
  reconnectHandlers: [] as Array<() => void>,
}));
vi.mock("@/lib/api-client", () => ({
  apiFetch: apiFetchMock,
  apiFetchOn: (_machine: unknown, ...args: unknown[]) => apiFetchMock(...args),
}));
vi.mock("@/composables/use-weave-socket", () => ({
  onReconnect: (_machine: unknown, handler: () => void) => {
    reconnectHandlers.push(handler);
    return () => {
      reconnectHandlers.splice(reconnectHandlers.indexOf(handler), 1);
    };
  },
}));

const PREVIEW = "http://p1.localhost:41234";

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
}

let ports: number[];
let printedUrls: string[];
let runStatus: string;

function serve(): void {
  apiFetchMock.mockImplementation((path: string) => {
    if (path === "/api/canvas-actions") return Promise.resolve(jsonResponse(BROWSER_ACTIONS));
    if (path.endsWith("/browser/proxy")) return Promise.resolve(jsonResponse({ origin: PREVIEW }));
    if (path.includes("/output")) return Promise.resolve(jsonResponse({ lines: [], next: 0 }));
    return Promise.resolve(jsonResponse({
      id: "app_1", sessionId: "s1", command: "npm run dev", status: runStatus,
      url: "http://localhost:5173/", ports, printedUrls, exitCode: null,
    }));
  });
}

function mountCanvas(props: Record<string, unknown> = {}): VueWrapper {
  return mount(BrowserCanvas, {
    props: { sessionId: "s1", canvasId: "cv_1", url: "http://localhost:5173/", appId: "app_1", ...props },
    attachTo: document.body,
    global: { stubs: { AgentTabView: { name: "AgentTabView", props: ["sessionId", "tabId", "active"], template: "<div data-testid='agent-tab-view' />" } } },
  });
}

function fromPage(wrapper: VueWrapper, data: unknown): void {
  const frame = wrapper.find("iframe").element as HTMLIFrameElement;
  window.dispatchEvent(new MessageEvent("message", { data, origin: PREVIEW, source: frame.contentWindow }));
}

function address(wrapper: VueWrapper): string {
  return (wrapper.find("input[aria-label='Address']").element as HTMLInputElement).value;
}

function proxyBodies(): unknown[] {
  return apiFetchMock.mock.calls
    .filter(([path]) => String(path).endsWith("/browser/proxy"))
    .map(([, init]) => JSON.parse(String((init as RequestInit).body)));
}

describe("Browser canvas (characterisation)", () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    apiFetchMock.mockReset();
    reconnectHandlers.length = 0;
    ports = [5173];
    printedUrls = [];
    runStatus = "running";
    serve();
  });

  afterEach(() => {
    vi.restoreAllMocks();
    document.body.innerHTML = "";
  });

  describe("br-nav: Back, Forward, Reload", () => {
    it("br-nav: Back, Forward and Reload ask a page with the bridge to navigate itself", async () => {
      const wrapper = mountCanvas();
      await flushPromises();
      fromPage(wrapper, { fleet: 1, type: "hello", hmr: "vite", href: `${PREVIEW}/` });
      const frame = wrapper.find("iframe").element as HTMLIFrameElement;
      const post = vi.spyOn(frame.contentWindow!, "postMessage");

      await wrapper.find("button[aria-label='Back']").trigger("click");
      await wrapper.find("button[aria-label='Forward']").trigger("click");
      await wrapper.find("button[aria-label='Reload']").trigger("click");

      expect(post.mock.calls).toEqual([
        [{ fleet: 1, type: "nav", action: "back" }, PREVIEW],
        [{ fleet: 1, type: "nav", action: "forward" }, PREVIEW],
        [{ fleet: 1, type: "nav", action: "reload" }, PREVIEW],
      ]);
      wrapper.unmount();
    });

    it("br-nav: Reload on a page without the bridge sets the frame's address again, Back and Forward do nothing", async () => {
      const wrapper = mountCanvas();
      await flushPromises();
      expect(wrapper.find("iframe").attributes("src")).toBe(`${PREVIEW}/`);

      await wrapper.find("button[aria-label='Back']").trigger("click");
      await wrapper.find("button[aria-label='Forward']").trigger("click");
      expect(wrapper.find("iframe").attributes("src")).toBe(`${PREVIEW}/`);

      (wrapper.find("button[aria-label='Reload']").element as HTMLButtonElement).click();
      await Promise.resolve();
      // The frame is blanked first, then gets its address back on the next tick.
      expect(wrapper.find("iframe").attributes("src")).toBe("about:blank");
      await flushPromises();
      expect(wrapper.find("iframe").attributes("src")).toBe(`${PREVIEW}/`);
      wrapper.unmount();
    });
  });

  describe("br-address: shorthand stays local", () => {
    it("br-address: a bare port becomes http://localhost:<port>/ and is shown through the proxy, not sent as typed", async () => {
      const wrapper = mountCanvas();
      await flushPromises();
      const input = wrapper.find("input[aria-label='Address']");

      await input.setValue("3000");
      await wrapper.find("form").trigger("submit");
      await flushPromises();

      expect(proxyBodies().at(-1)).toEqual({ url: "http://localhost:3000/" });
      expect(address(wrapper)).toBe("http://localhost:3000/");
      expect(wrapper.find("iframe").attributes("src")).toBe(`${PREVIEW}/`);
      // Only the proxy and app endpoints are called: the shorthand itself never reaches the server.
      expect(apiFetchMock.mock.calls.some(([, init]) => String((init as RequestInit | undefined)?.body ?? "") === "3000")).toBe(false);
      wrapper.unmount();
    });

    it("br-address: a host without a scheme gets http://", async () => {
      const wrapper = mountCanvas();
      await flushPromises();

      await wrapper.find("input[aria-label='Address']").setValue("localhost:4000/docs");
      await wrapper.find("form").trigger("submit");
      await flushPromises();

      expect(proxyBodies().at(-1)).toEqual({ url: "http://localhost:4000/docs" });
      expect(wrapper.find("iframe").attributes("src")).toBe(`${PREVIEW}/docs`);
      wrapper.unmount();
    });

    it("br-address: an address with a scheme is used as typed, and one the proxy refuses shows an error", async () => {
      const wrapper = mountCanvas();
      await flushPromises();
      const served = apiFetchMock.getMockImplementation()!;
      apiFetchMock.mockImplementation((path: string, init?: RequestInit) => {
        if (path.endsWith("/browser/proxy")) return Promise.resolve(jsonResponse({ error: "Only loopback addresses." }, 400));
        return served(path, init);
      });

      await wrapper.find("input[aria-label='Address']").setValue("https://example.com/");
      await wrapper.find("form").trigger("submit");
      await flushPromises();

      expect(proxyBodies().at(-1)).toEqual({ url: "https://example.com/" });
      expect(wrapper.find("[role='alert']").text()).toContain("Fleet couldn't show https://example.com: Only loopback addresses.");
      wrapper.unmount();
    });
  });

  describe("br-port: the picker", () => {
    it("br-port: no picker with one port", async () => {
      const wrapper = mountCanvas();
      await flushPromises();
      expect(wrapper.find("select[aria-label='Port']").exists()).toBe(false);
      wrapper.unmount();
    });

    it("br-port: with more than one port the picker lists them, and picking one shows that port's printed address", async () => {
      ports = [5173, 8080];
      printedUrls = ["http://localhost:8080/admin"];
      const wrapper = mountCanvas();
      await flushPromises();

      const picker = wrapper.get("select[aria-label='Port']");
      expect(picker.findAll("option").map((option) => option.text())).toEqual([":5173", ":8080"]);
      expect((picker.element as HTMLSelectElement).value).toBe("5173");

      await picker.setValue("8080");
      await flushPromises();

      expect(proxyBodies().at(-1)).toEqual({ url: "http://localhost:8080/admin" });
      wrapper.unmount();
    });
  });

  describe("br-outside: open in a new tab", () => {
    it("br-outside: opens the page through the preview's origin, not the app's own localhost address", async () => {
      const open = vi.spyOn(window, "open").mockReturnValue(null);
      const wrapper = mountCanvas({ url: "http://localhost:5173/cart?x=1#top" });
      await flushPromises();

      await wrapper.find("button[aria-label='Open in a new tab']").trigger("click");

      expect(open).toHaveBeenCalledWith(`${PREVIEW}/cart?x=1#top`, "_blank", "noopener");
      wrapper.unmount();
    });
  });

  describe("br-agent-view: You / Agent", () => {
    function agentTab(): void {
      useAgentBrowserStore().setFromServer("s1", {
        tabs: [{ id: "t1", url: "http://127.0.0.1:5173/", title: "App", loading: false, canGoBack: false, canGoForward: false, generation: 1 }],
        focusedTabId: "t1",
        steps: [],
      });
    }

    it("br-agent-view: no toggle or banner while the agent has no tab on this app", async () => {
      const wrapper = mountCanvas();
      await flushPromises();
      expect(wrapper.find("[aria-label='Whose view']").exists()).toBe(false);
      expect(wrapper.find("[data-testid='agent-tab-banner']").exists()).toBe(false);
      wrapper.unmount();
    });

    it("br-agent-view: with an agent tab on the same app the toggle and the You banner appear, You pressed", async () => {
      const wrapper = mountCanvas();
      await flushPromises();
      agentTab();
      await flushPromises();

      const toggle = wrapper.get("[aria-label='Whose view']");
      const [you, agent] = toggle.findAll("button");
      expect(you!.attributes("aria-pressed")).toBe("true");
      expect(agent!.attributes("aria-pressed")).toBe("false");
      expect(wrapper.get("[data-testid='agent-tab-banner']").text()).toContain("The agent is trying this page in its own browser.");
      expect(wrapper.find("[data-testid='agent-tab-view']").exists()).toBe(false);
      wrapper.unmount();
    });

    it("br-agent-view: Agent's view swaps the banner for the watch banner and shows AgentTabView on the agent's tab", async () => {
      const wrapper = mountCanvas();
      await flushPromises();
      agentTab();
      await flushPromises();

      await wrapper.get("[data-testid='agent-view-button']").trigger("click");

      expect(wrapper.find("[data-testid='agent-tab-banner']").exists()).toBe(false);
      expect(wrapper.get(".browser-canvas__banner--watch").text()).toContain("Live picture of the agent's tab. You can watch, not click.");
      const view = wrapper.findComponent({ name: "AgentTabView" });
      expect(view.props()).toMatchObject({ sessionId: "s1", tabId: "t1", active: true });
      wrapper.unmount();
    });

    it("br-agent-view: the banner's button switches to Agent's view, and the view falls back to You when the agent's tab goes", async () => {
      const wrapper = mountCanvas();
      await flushPromises();
      agentTab();
      await flushPromises();

      await wrapper.get(".browser-canvas__banner-btn").trigger("click");
      expect(wrapper.find("[data-testid='agent-tab-view']").exists()).toBe(true);

      useAgentBrowserStore().setFromServer("s1", { tabs: [], focusedTabId: null, steps: [] });
      await flushPromises();

      expect(wrapper.find("[aria-label='Whose view']").exists()).toBe(false);
      expect(wrapper.find("[data-testid='agent-tab-view']").exists()).toBe(false);
      expect(wrapper.find("iframe").exists()).toBe(true);
      wrapper.unmount();
    });
  });

  describe("app-strip: Stop and Restart", () => {
    it("app-strip: Restart on a running app posts to the restart endpoint", async () => {
      const wrapper = mountCanvas();
      await flushPromises();
      apiFetchMock.mockClear();

      await wrapper.get("button[aria-label='Restart']").trigger("click");
      await flushPromises();

      expect(apiFetchMock).toHaveBeenCalledWith("/api/sessions/s1/canvases/cv_1/actions/restart", { method: "POST" });
      wrapper.unmount();
    });

    it("app-strip: Stop on a running app posts to the stop endpoint", async () => {
      const wrapper = mountCanvas();
      await flushPromises();
      apiFetchMock.mockClear();

      await wrapper.get("button[aria-label='Stop']").trigger("click");
      await flushPromises();

      expect(apiFetchMock).toHaveBeenCalledWith("/api/sessions/s1/canvases/cv_1/actions/stop", { method: "POST" });
      wrapper.unmount();
    });

    it("app-strip: a stopped app's strip says Start and has no Stop", async () => {
      runStatus = "stopped";
      const wrapper = mountCanvas();
      await flushPromises();

      expect(wrapper.find("[data-testid='browser-canvas-strip'] button[aria-label='Start']").exists()).toBe(true);
      expect(wrapper.find("button[aria-label='Stop']").exists()).toBe(false);
      wrapper.unmount();
    });

    it("app-strip: no strip without an appId", async () => {
      const wrapper = mountCanvas({ appId: undefined });
      await flushPromises();
      expect(wrapper.find("[data-testid='browser-canvas-strip']").exists()).toBe(false);
      wrapper.unmount();
    });

    it("app-strip: a refusal shows under the strip", async () => {
      const wrapper = mountCanvas();
      await flushPromises();
      const served = apiFetchMock.getMockImplementation()!;
      apiFetchMock.mockImplementation((path: string, init?: RequestInit) => {
        if (path.endsWith("/actions/stop")) return Promise.resolve(jsonResponse({ error: "Already stopping." }, 409));
        return served(path, init);
      });

      await wrapper.get("button[aria-label='Stop']").trigger("click");
      await flushPromises();

      expect(wrapper.get(".browser-canvas__action-error").text()).toContain("Already stopping.");
      wrapper.unmount();
    });
  });

  describe("br-reconnect", () => {
    it("br-reconnect: reloads the app's status when the machine's socket reconnects, and stops listening on unmount", async () => {
      const wrapper = mountCanvas();
      await flushPromises();
      expect(reconnectHandlers).toHaveLength(1);
      apiFetchMock.mockClear();
      useAppRunsStore();

      reconnectHandlers[0]!();
      await flushPromises();

      expect(apiFetchMock.mock.calls.map(([path]) => path)).toContain("/api/sessions/s1/apps/app_1");

      wrapper.unmount();
      expect(reconnectHandlers).toHaveLength(0);
    });
  });

  describe("host-keepalive: a Browser tab reloads its app when shown again", () => {
    it("host-keepalive: coming back from another tab loads the app's status again and frames the page again", async () => {
      const shown = ref(true);
      const Wrapper = defineComponent({
        setup: () => () => h(KeepAlive, null, { default: () => (shown.value
          ? h(BrowserCanvas, { sessionId: "s1", canvasId: "cv_1", url: "http://localhost:5173/", appId: "app_1" })
          : h("div", "another tab")) }),
      });
      const wrapper = mount(Wrapper, { attachTo: document.body, global: { stubs: { AgentTabView: true } } });
      await flushPromises();
      const appCalls = () => apiFetchMock.mock.calls.filter(([path]) => path === "/api/sessions/s1/apps/app_1").length;
      const before = appCalls();
      expect(before).toBeGreaterThan(0);

      shown.value = false;
      await flushPromises();
      expect(appCalls()).toBe(before);
      expect(wrapper.find("iframe").exists()).toBe(false);

      shown.value = true;
      await flushPromises();
      expect(appCalls()).toBe(before + 1);
      expect(wrapper.find("iframe").attributes("src")).toBe(`${PREVIEW}/`);
      wrapper.unmount();
    });
  });
});
