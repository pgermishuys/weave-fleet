import { BROWSER_ACTIONS } from "./canvas-actions-fixture";
import { flushPromises, mount, type VueWrapper } from "@vue/test-utils";
import { createPinia, setActivePinia } from "pinia";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import BrowserCanvas from "@/components/canvas/BrowserCanvas.vue";
import type { AppRunStatus } from "@/lib/domain-events";
import { RESTART_MARKER, useAppRunsStore } from "@/stores/app-runs";
import { serverCanvasTabId, useCanvasesStore } from "@/stores/canvases";
import { MACHINE_TARGET, targetFor } from "@/lib/machine-target";
import type { MachineConnection } from "@/lib/machines";

const { apiFetchMock } = vi.hoisted(() => ({ apiFetchMock: vi.fn() }));
vi.mock("@/lib/api-client", () => ({
  apiFetch: apiFetchMock,
  apiFetchOn: (_machine: unknown, ...args: unknown[]) => apiFetchMock(...args),
}));
vi.mock("@/composables/use-weave-socket", () => ({ onReconnect: () => () => {} }));

const PREVIEW = "http://p1.localhost:41234";
const TAB = serverCanvasTabId("cv_1");

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
}

let app: { status: AppRunStatus; url: string | null; exitCode: number | null };
let output: string[];

function serve(): void {
  apiFetchMock.mockImplementation((path: string) => {
    if (path === "/api/canvas-actions") return Promise.resolve(jsonResponse(BROWSER_ACTIONS));
    if (path.endsWith("/browser/proxy")) return Promise.resolve(jsonResponse({ origin: PREVIEW }));
    if (path.includes("/output")) return Promise.resolve(jsonResponse({ lines: output, next: output.length }));
    if (path.includes("/actions/")) {
      app = { status: "starting", url: null, exitCode: null };
      return Promise.resolve(jsonResponse({ summary: "Started.", app: { id: "app_1", command: "npm run dev", ports: [], ...app } }));
    }
    return Promise.resolve(jsonResponse({ id: "app_1", command: "npm run dev", ports: [5173], ...app }));
  });
}

function mountCanvas(url = "http://localhost:5173/"): VueWrapper {
  return mount(BrowserCanvas, { props: { sessionId: "s1", canvasId: "cv_1", url, appId: "app_1" }, attachTo: document.body });
}

function fromPage(wrapper: VueWrapper, data: unknown, origin = PREVIEW): void {
  const frame = wrapper.find("iframe").element as HTMLIFrameElement;
  window.dispatchEvent(new MessageEvent("message", { data, origin, source: frame.contentWindow }));
}

function setStatus(status: AppRunStatus, url: string | null = null, exitCode: number | null = null): void {
  useAppRunsStore().applyEvent({
    type: "app.updated",
    payload: { sessionId: "s1", appId: "app_1", command: "npm run dev", status, url, ports: [], exitCode, reason: "ready" },
  });
}

describe("BrowserCanvas", () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    apiFetchMock.mockReset();
    app = { status: "running", url: "http://localhost:5173/", exitCode: null };
    output = [];
    serve();
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("frames the page through its preview and shows where the page is", async () => {
    const wrapper = mountCanvas();
    await flushPromises();

    expect(wrapper.find("iframe").attributes("src")).toBe(`${PREVIEW}/`);
    fromPage(wrapper, { fleet: 1, type: "hello", hmr: "vite", href: `${PREVIEW}/`, title: "Shop" });
    fromPage(wrapper, { fleet: 1, type: "location", href: `${PREVIEW}/cart`, title: "Cart" });
    await flushPromises();

    expect((wrapper.find("input[aria-label='Address']").element as HTMLInputElement).value).toBe("http://localhost:5173/cart");
    expect(wrapper.find("[data-testid='browser-canvas-strip']").text()).toContain("running");
    wrapper.unmount();
  });

  it("ignores messages from other origins and old bridges", async () => {
    const wrapper = mountCanvas();
    await flushPromises();

    fromPage(wrapper, { fleet: 1, type: "location", href: "http://evil.test/" }, "http://evil.test");
    fromPage(wrapper, { type: "fleet-browser:location", href: `${PREVIEW}/old` });
    await flushPromises();

    expect((wrapper.find("input[aria-label='Address']").element as HTMLInputElement).value).toBe("http://localhost:5173/");
    wrapper.unmount();
  });

  it("pulses its tab when the page hot-updates or reloads itself, not when the canvas reloads it", async () => {
    const wrapper = mountCanvas();
    const canvases = useCanvasesStore();
    await flushPromises();

    fromPage(wrapper, { fleet: 1, type: "hello", hmr: "vite", href: `${PREVIEW}/` });
    expect(canvases.updatedAt[TAB]).toBeUndefined();

    fromPage(wrapper, { fleet: 1, type: "update" });
    const hotUpdate = canvases.updatedAt[TAB];
    expect(hotUpdate).toBeTypeOf("number");

    await wrapper.find("button[aria-label='Reload']").trigger("click");
    fromPage(wrapper, { fleet: 1, type: "hello", hmr: "vite", href: `${PREVIEW}/` });
    expect(canvases.updatedAt[TAB]).toBe(hotUpdate);

    vi.spyOn(Date, "now").mockReturnValue(hotUpdate + 5000);
    fromPage(wrapper, { fleet: 1, type: "hello", hmr: "vite", href: `${PREVIEW}/` });
    expect(canvases.updatedAt[TAB]).toBe(hotUpdate + 5000);
    vi.restoreAllMocks();
    wrapper.unmount();
  });

  it("opens a link to another port on Fleet's machine in a new tab through Fleet, not in the frame", async () => {
    const wrapper = mountCanvas();
    await flushPromises();
    const served = apiFetchMock.getMockImplementation()!;
    apiFetchMock.mockImplementation((path: string, init?: RequestInit) => {
      if (path.endsWith("/browser")) return Promise.resolve(jsonResponse({ canvasId: "cv_2" }));
      if (path.endsWith("/canvases")) return Promise.resolve(jsonResponse([]));
      return served(path, init);
    });

    fromPage(wrapper, { fleet: 1, type: "open", href: "http://localhost:5199/", newTab: true });
    await flushPromises();

    const opened = apiFetchMock.mock.calls.find(([path]) => String(path).endsWith("/browser"));
    expect(JSON.parse(String((opened![1] as RequestInit).body))).toEqual({ url: "http://localhost:5199/" });
    expect(apiFetchMock.mock.calls.some(([path]) => String(path).endsWith("/canvases"))).toBe(true);
    expect(wrapper.find("iframe").attributes("src")).toBe(`${PREVIEW}/`);
    wrapper.unmount();
  });

  it("follows a link meant for this tab through the preview of its address", async () => {
    const wrapper = mountCanvas();
    await flushPromises();

    fromPage(wrapper, { fleet: 1, type: "open", href: "http://localhost:5199/shop", newTab: false });
    await flushPromises();

    const proxied = apiFetchMock.mock.calls.filter(([path]) => String(path).endsWith("/browser/proxy"));
    expect(JSON.parse(String((proxied.at(-1)![1] as RequestInit).body))).toEqual({ url: "http://localhost:5199/shop" });
    expect(wrapper.find("iframe").attributes("src")).toBe(`${PREVIEW}/shop`);
    expect((wrapper.find("input[aria-label='Address']").element as HTMLInputElement).value).toBe("http://localhost:5199/shop");
    wrapper.unmount();
  });

  it("offers Start for a stopped app, and shows the current run's output while it starts", async () => {
    app = { status: "stopped", url: null, exitCode: null };
    output = ["old run", "Error: crashed", RESTART_MARKER, "$ npm run dev", "> vite"];
    const wrapper = mountCanvas();
    await flushPromises();

    const panel = wrapper.find("[data-testid='browser-canvas-panel']");
    expect(panel.text()).toContain("The app is stopped");
    expect(wrapper.find("iframe").exists()).toBe(false);

    await panel.find("button").trigger("click");
    await flushPromises();

    expect(apiFetchMock).toHaveBeenCalledWith("/api/sessions/s1/canvases/cv_1/actions/start", { method: "POST" });
    const starting = wrapper.find("[data-testid='browser-canvas-panel']").text();
    expect(starting).toContain("Starting");
    expect(starting).toContain("> vite");
    expect(starting).not.toContain("crashed");
    wrapper.unmount();
  });

  it("keeps its Stop/Restart strip when the tab shows a deeper page of the app", async () => {
    const wrapper = mountCanvas("http://localhost:5173/?doc=a&mode=2d");
    await flushPromises();

    expect(wrapper.find("[data-testid='browser-canvas-strip']").exists()).toBe(true);
    wrapper.unmount();
  });

  it("draws the strip's buttons from the kind's declared actions, in the order it declares them", async () => {
    const served = apiFetchMock.getMockImplementation()!;
    const declared = BROWSER_ACTIONS[0]!.actions;
    apiFetchMock.mockImplementation((path: string, init?: RequestInit) => path === "/api/canvas-actions"
      ? Promise.resolve(jsonResponse([{ kind: "browser", actions: [declared[3], declared[2]] }]))
      : served(path, init));
    const wrapper = mountCanvas();
    await flushPromises();

    const labels = wrapper.findAll("[data-testid='browser-canvas-strip'] button").map((button) => button.attributes("aria-label"));
    expect(labels).toEqual(["Output", "Stop"]);
    wrapper.unmount();
  });

  it("draws the declared buttons that apply to the app: Restart and Stop while it runs, Start once it stopped", async () => {
    let wrapper = mountCanvas();
    await flushPromises();
    const buttons = () => wrapper.findAll("[data-testid='browser-canvas-strip'] button").map((button) => button.attributes("aria-label"));
    expect(buttons()).toEqual(["Restart", "Stop", "Output"]);
    wrapper.unmount();

    setActivePinia(createPinia());
    app = { status: "stopped", url: null, exitCode: null };
    wrapper = mountCanvas();
    await flushPromises();
    expect(buttons()).toEqual(["Start", "Output"]);
    wrapper.unmount();
  });

  it("shows why an app exited and its last output", async () => {
    app = { status: "exited", url: null, exitCode: 1 };
    output = ["Error: Cannot find module './routes'"];
    const wrapper = mountCanvas();
    await flushPromises();

    const panel = wrapper.find("[data-testid='browser-canvas-panel']").text();
    expect(panel).toContain("The app exited with code 1");
    expect(panel).toContain("Cannot find module");
    expect(wrapper.find("[data-testid='browser-canvas-strip']").text()).toContain("exited (1)");
    wrapper.unmount();
  });

  it("opens the output when a build fails", async () => {
    output = ["[vite] Internal server error: Unexpected token"];
    const wrapper = mountCanvas();
    await flushPromises();

    setStatus("build-failed", "http://localhost:5173/");
    await flushPromises();

    expect(wrapper.find("[data-testid='browser-canvas-strip']").text()).toContain("build failed");
    expect(wrapper.find("pre[aria-label='Output']").text()).toContain("Internal server error");
    wrapper.unmount();
  });

  it("follows its app's page when the tab has none of its own (started from the + menu)", async () => {
    app = { status: "starting", url: null, exitCode: null };
    const wrapper = mountCanvas("");
    await flushPromises();
    expect(wrapper.find("[data-testid='browser-canvas-panel']").text()).toContain("Starting");

    setStatus("running", "http://localhost:5173/");
    await flushPromises();

    expect(apiFetchMock).toHaveBeenCalledWith("/api/sessions/s1/browser/proxy", expect.objectContaining({ body: JSON.stringify({ url: "http://localhost:5173/" }) }));
    expect(wrapper.find("iframe").attributes("src")).toBe(`${PREVIEW}/`);
    wrapper.unmount();
  });
});

describe("BrowserCanvas of a session on another machine", () => {
  const mini: MachineConnection = {
    id: "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
    name: "mini",
    baseUrl: "http://mini.example.test:2113",
    token: "mini-token-0123456789",
    addedAt: "2026-10-08T00:00:00.000Z",
  };

  function mountOnMini(webApp: boolean): VueWrapper {
    vi.stubGlobal("fetch", vi.fn(async () => jsonResponse({ id: mini.id, name: "mini", webApp })));
    return mount(BrowserCanvas, {
      props: { sessionId: "s1", canvasId: "cv_1", url: "http://localhost:5173/", appId: "app_1" },
      global: { provide: { [MACHINE_TARGET]: () => targetFor(mini) } },
    });
  }

  beforeEach(() => {
    app = { status: "running", url: "http://localhost:5173/", exitCode: null };
    output = [];
    apiFetchMock.mockReset();
    serve();
  });

  afterEach(() => vi.unstubAllGlobals());

  it("says the app opens on its machine and links there, instead of a frame that can't load", async () => {
    const wrapper = mountOnMini(true);
    await flushPromises();

    expect(wrapper.get("[data-testid='browser-canvas-elsewhere']").text()).toContain("This app runs on mini. Its preview opens there.");
    expect(wrapper.get("[data-testid='browser-canvas-open-there']").attributes("href")).toBe(`${mini.baseUrl}/sessions/s1`);
    expect(wrapper.find("iframe").exists()).toBe(false);
    expect(apiFetchMock.mock.calls.map(([path]) => path)).not.toContain("/api/sessions/s1/browser/proxy");
    wrapper.unmount();
  });

  it("says plainly that a machine without the web app can't open its previews from here", async () => {
    const wrapper = mountOnMini(false);
    await flushPromises();

    expect(wrapper.find("[data-testid='browser-canvas-open-there']").exists()).toBe(false);
    expect(wrapper.get("[data-testid='browser-canvas-elsewhere']").text()).toContain("mini has no web app of its own, so its previews can't open from here yet.");
    wrapper.unmount();
  });
});
