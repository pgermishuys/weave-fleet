import { mount } from "@vue/test-utils";
import { afterEach, describe, expect, it, vi } from "vitest";
import DeclaredCanvas from "@/components/canvas/DeclaredCanvas.vue";
import { useDraftState } from "@/composables/use-draft-state";
import { declaredAttention } from "@/lib/declared-canvas";

const writeDeclaredCanvas = vi.hoisted(() => vi.fn());

vi.mock("@/lib/api-client", () => ({
  apiUrl: (path: string) => `http://fleet.test${path}`,
  apiUrlOn: (_machine: unknown, path: string) => `http://fleet.test${path}`,
}));
vi.mock("@/lib/declared-canvas", async (importActual) => ({
  ...(await importActual<typeof import("@/lib/declared-canvas")>()),
  writeDeclaredCanvas,
}));

const data = { state: { title: "Ship it", steps: [{ text: "Write", done: false }] }, title: "Ship it", by: null } as const;
const props = { sessionId: "s-plan", canvasId: "cv_1", kind: "plan", version: 3, data };

describe("DeclaredCanvas", () => {
  afterEach(() => {
    document.body.innerHTML = "";
    declaredAttention.value = {};
    writeDeclaredCanvas.mockReset();
  });

  function mountAttached(extra: Partial<typeof props> = {}) {
    const wrapper = mount(DeclaredCanvas, { props: { ...props, ...extra }, attachTo: document.body });
    const win = (wrapper.get("iframe").element as HTMLIFrameElement).contentWindow!;
    const sent = vi.spyOn(win, "postMessage");
    return { wrapper, win, sent };
  }

  function post(source: Window | null, data: unknown, origin = "null"): Promise<void> {
    window.dispatchEvent(new MessageEvent("message", { data, origin, source }));
    return Promise.resolve();
  }

  it("frames the package's page in a sandbox without Fleet's origin", () => {
    const { wrapper } = mountAttached();

    const frame = wrapper.get("iframe");
    expect(frame.attributes("src")).toBe("http://fleet.test/pages/kinds/plan/");
    expect(frame.attributes("sandbox")).toContain("allow-scripts");
    expect(frame.attributes("sandbox")).not.toContain("allow-same-origin");
    expect(frame.attributes("name")).toMatch(/^fleet:/);
    wrapper.unmount();
  });

  it("answers hello with the state and version, and sends each change after it", async () => {
    const { wrapper, win, sent } = mountAttached();

    await post(win, { type: "fleet:canvas-hello" });
    expect(sent).toHaveBeenCalledWith({ type: "fleet:canvas-state", state: data.state, version: 3, by: null, canWrite: true }, "*");

    sent.mockClear();
    const changed = { ...data, state: { title: "Ship it", steps: [{ text: "Write", done: true }] }, by: "agent" as const };
    await wrapper.setProps({ version: 4, data: changed });
    expect(sent).toHaveBeenCalledWith({ type: "fleet:canvas-state", state: changed.state, version: 4, by: "agent", canWrite: true }, "*");
    wrapper.unmount();
  });

  it("sends nothing before the frame has said hello", async () => {
    const { wrapper, sent } = mountAttached();

    await wrapper.setProps({ version: 4 });

    expect(sent.mock.calls.filter(([message]) => (message as { type: string }).type === "fleet:canvas-state")).toEqual([]);
    wrapper.unmount();
  });

  it("writes the frame's patch as the user at the version it names, and tells the frame how it went", async () => {
    const patch = [{ op: "replace", path: "/steps/0/done", value: true }];
    writeDeclaredCanvas.mockResolvedValue({ ok: true, version: 4, state: { done: true } });
    const { wrapper, win, sent } = mountAttached();

    await post(win, { type: "fleet:canvas-write", id: 7, patch, ifVersion: 3 });
    await vi.waitFor(() => expect(sent).toHaveBeenCalled());

    expect(writeDeclaredCanvas).toHaveBeenCalledWith(expect.anything(), "s-plan", "cv_1", patch, 3);
    expect(sent).toHaveBeenCalledWith({ type: "fleet:canvas-write-result", id: 7, ok: true, version: 4, state: { done: true } }, "*");
    wrapper.unmount();
  });

  it("passes a refusal on as stale, with where the canvas is now", async () => {
    writeDeclaredCanvas.mockResolvedValue({ ok: false, stale: true, version: 5, state: { s: 1 }, error: "moved on" });
    const { wrapper, win, sent } = mountAttached();

    await post(win, { type: "fleet:canvas-write", id: 2, patch: [{ op: "add", path: "/x", value: 1 }], ifVersion: 3 });
    await vi.waitFor(() => expect(sent).toHaveBeenCalled());

    expect(sent).toHaveBeenCalledWith({ type: "fleet:canvas-write-result", id: 2, ok: false, stale: true, version: 5, state: { s: 1 }, error: "moved on" }, "*");
    wrapper.unmount();
  });

  it("puts a reply in the composer and marks the tab for attention", async () => {
    const { wrapper, win } = mountAttached();

    await post(win, { type: "fleet:canvas-reply", text: "Step 2 needs a decision" });
    await post(win, { type: "fleet:canvas-attention", label: "Needs you" });

    expect(useDraftState("s-plan", { agentId: "a", modelId: "m" }).draft.text).toBe("Step 2 needs a decision");
    expect(declaredAttention.value).toEqual({ "canvas:cv_1": "Needs you" });
    wrapper.unmount();
  });

  it("ignores any other window or origin, and a message the SDK doesn't send", async () => {
    const { wrapper, win, sent } = mountAttached();
    const write = { type: "fleet:canvas-write", id: 1, patch: [], ifVersion: 3 };

    await post(window, write);
    await post(null, write);
    await post(win, write, "http://fleet.test");
    await post(win, { type: "fleet:canvas-write", id: "x", patch: [], ifVersion: 3 });
    await post(win, { type: "fleet:page-reply", text: "page protocol" });

    expect(writeDeclaredCanvas).not.toHaveBeenCalled();
    expect(sent).not.toHaveBeenCalled();
    wrapper.unmount();
  });
});
