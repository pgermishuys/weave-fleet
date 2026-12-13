import { flushPromises, mount } from "@vue/test-utils";
import { createPinia, setActivePinia } from "pinia";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { defineComponent, h } from "vue";
import BrowserOpenDialog from "@/components/canvas/BrowserOpenDialog.vue";
import { serverCanvasTabId, useCanvasesStore } from "@/stores/canvases";

/**
 * launch-browser-dialog (canvas-engine piece S0-B): the + menu's Browser… dialog. An address goes to
 * POST /browser, a command to POST /apps; either way the new tab is loaded and activated.
 */

const { apiFetchMock } = vi.hoisted(() => ({ apiFetchMock: vi.fn() }));
vi.mock("@/lib/api-client", () => ({
  apiFetch: apiFetchMock,
  apiFetchOn: (_machine: unknown, ...args: unknown[]) => apiFetchMock(...args),
}));

// The real dialog renders through reka-ui's portal; pass-through shells keep the content in the wrapper.
vi.mock("@/components/ui/dialog", () => {
  const shell = (name: string) => defineComponent({ name, setup: (_, { slots }) => () => h("div", slots.default?.()) });
  return {
    Dialog: defineComponent({ name: "UiDialogStub", props: { open: Boolean }, setup: (props, { slots }) => () => (props.open ? h("div", slots.default?.()) : null) }),
    DialogContent: shell("DialogContent"),
    DialogDescription: shell("DialogDescription"),
    DialogFooter: shell("DialogFooter"),
    DialogHeader: shell("DialogHeader"),
    DialogTitle: shell("DialogTitle"),
  };
});

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
}

let known: { apps: unknown[]; previewCommand: string | null };

function serve(): void {
  apiFetchMock.mockImplementation((path: string, init?: RequestInit) => {
    if (path === "/api/sessions/s1/apps" && !init?.method) return Promise.resolve(json(known));
    if (path === "/api/sessions/s1/apps" && init?.method === "POST") {
      return Promise.resolve(json({ canvasId: "cv_app", app: { id: "app_1", command: "npm run dev", status: "starting", ports: [], url: null, exitCode: null } }));
    }
    if (path === "/api/sessions/s1/browser") return Promise.resolve(json({ canvasId: "cv_addr" }));
    if (path === "/api/sessions/s1/canvases") {
      return Promise.resolve(json([{ canvasId: "cv_app", kind: "browser", title: "Browser", version: 1, state: { url: "http://localhost:5173/" } }, { canvasId: "cv_addr", kind: "browser", title: "Browser", version: 1, state: { url: "http://localhost:5199/" } }]));
    }
    return Promise.resolve(json({}, 404));
  });
}

async function openDialog() {
  const wrapper = mount(BrowserOpenDialog, { props: { sessionId: "s1", open: false }, attachTo: document.body });
  await wrapper.setProps({ open: true });
  await flushPromises();
  return wrapper;
}

const bodiesTo = (path: string, method: string) =>
  apiFetchMock.mock.calls
    .filter(([p, init]) => p === path && (init as RequestInit | undefined)?.method === method)
    .map(([, init]) => JSON.parse(String((init as RequestInit).body)));

describe("BrowserOpenDialog (characterisation)", () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    apiFetchMock.mockReset();
    known = { apps: [], previewCommand: null };
    serve();
  });

  it("launch-browser-dialog: an address is shown through POST /browser, then the tab is loaded, activated and the dialog closes", async () => {
    const wrapper = await openDialog();

    await wrapper.get("[data-testid='browser-open-input']").setValue("5199");
    expect(wrapper.get(".browser-open__hint").text()).toBe("Shows http://localhost:5199/ through Fleet.");
    expect(wrapper.get("[data-testid='browser-open-submit']").text()).toBe("Open");
    await wrapper.get("form").trigger("submit");
    await flushPromises();

    expect(bodiesTo("/api/sessions/s1/browser", "POST")).toEqual([{ url: "http://localhost:5199/" }]);
    expect(bodiesTo("/api/sessions/s1/apps", "POST")).toEqual([]);
    const canvases = useCanvasesStore();
    expect(canvases.sessionCanvases("s1").activeId).toBe(serverCanvasTabId("cv_addr"));
    expect(wrapper.emitted("update:open")).toEqual([[false]]);
    wrapper.unmount();
  });

  it("launch-browser-dialog: a command is run through POST /apps in the session's folder, then its tab is activated", async () => {
    const wrapper = await openDialog();

    await wrapper.get("[data-testid='browser-open-input']").setValue("npm run dev");
    expect(wrapper.get(".browser-open__hint").text()).toBe("Runs it in this session's folder and shows the page it serves.");
    expect(wrapper.get("[data-testid='browser-open-submit']").text()).toBe("Run");
    await wrapper.get("form").trigger("submit");
    await flushPromises();

    expect(bodiesTo("/api/sessions/s1/apps", "POST")).toEqual([{ command: "npm run dev" }]);
    expect(bodiesTo("/api/sessions/s1/browser", "POST")).toEqual([]);
    expect(useCanvasesStore().sessionCanvases("s1").activeId).toBe(serverCanvasTabId("cv_app"));
    expect(wrapper.emitted("update:open")).toEqual([[false]]);
    wrapper.unmount();
  });

  it("launch-browser-dialog: nothing typed can't be submitted", async () => {
    const wrapper = await openDialog();
    expect(wrapper.get("[data-testid='browser-open-submit']").attributes("disabled")).toBeDefined();

    await wrapper.get("form").trigger("submit");
    await flushPromises();

    expect(apiFetchMock.mock.calls.filter(([, init]) => (init as RequestInit | undefined)?.method === "POST")).toEqual([]);
    wrapper.unmount();
  });

  it("launch-browser-dialog: starts with the command that last served a page here, and offers earlier ones to pick", async () => {
    known = {
      previewCommand: "npm run dev",
      apps: [{ id: "a1", sessionId: "s1", command: "bun run start", status: "stopped", ports: [], url: null, exitCode: null }],
    };
    const wrapper = await openDialog();

    expect((wrapper.get("[data-testid='browser-open-input']").element as HTMLInputElement).value).toBe("npm run dev");
    const suggestions = wrapper.findAll(".browser-open__suggestion");
    expect(suggestions.map((s) => s.text())).toEqual(["npm run dev", "bun run start"]);

    await suggestions[1]!.trigger("click");
    expect((wrapper.get("[data-testid='browser-open-input']").element as HTMLInputElement).value).toBe("bun run start");
    wrapper.unmount();
  });

  it("launch-browser-dialog: a refusal shows in the dialog, which stays open", async () => {
    const served = apiFetchMock.getMockImplementation()!;
    apiFetchMock.mockImplementation((path: string, init?: RequestInit) => {
      if (path === "/api/sessions/s1/browser") return Promise.resolve(json({ error: "Only loopback addresses." }, 400));
      return served(path, init);
    });
    const wrapper = await openDialog();

    await wrapper.get("[data-testid='browser-open-input']").setValue("http://example.com/");
    await wrapper.get("form").trigger("submit");
    await flushPromises();

    expect(wrapper.get("[role='alert']").text()).toContain("Only loopback addresses.");
    expect(wrapper.emitted("update:open")).toBeUndefined();
    wrapper.unmount();
  });
});
