import { flushPromises, mount } from "@vue/test-utils";
import { createPinia, setActivePinia } from "pinia";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import ModKindCanvas from "@/components/canvas/ModKindCanvas.vue";
import ModKindOff from "@/components/canvas/ModKindOff.vue";
import ModKindPaneCanvas from "@/components/canvas/ModKindPaneCanvas.vue";
import { canvasTypes, contributeDeclaredKinds, contributeOffModKinds, isServerCanvasKind, modCanvasKinds } from "@/lib/canvas-registry";
import type { DeclaredKind } from "@/lib/declared-canvas";

const { fetchMock, setModOn } = vi.hoisted(() => ({ fetchMock: vi.fn(), setModOn: vi.fn() }));
vi.mock("@/lib/api-client", async (importOriginal) => ({ ...(await importOriginal<object>()), apiFetchOn: fetchMock }));
vi.mock("@/lib/mods/kept-api", async (importOriginal) => ({ ...(await importOriginal<object>()), setModOn, fetchMods: vi.fn(async () => ({ safeMode: false, mods: [] })) }));

const frameKind: DeclaredKind = { id: "mod:flaky-tests:board", title: "Flaky tests", icon: "bug", description: "d", mod: "flaky-tests", view: "frame", localId: "board" };
const paneKind: DeclaredKind = { ...frameKind, id: "mod:flaky-tests:list", title: "Flaky list", view: "pane", localId: "list" };
const snapshot = { canvasId: "cv_1", title: "Flaky tests", version: 4, state: { tests: [] }, actor: "agent" } as never;

describe("a mod's canvas kinds in the registry", () => {
  beforeEach(() => setActivePinia(createPinia()));
  afterEach(() => contributeDeclaredKinds([]));

  it("draws a frame kind in the declared frame and a pane kind with the mod's Pane hook", () => {
    contributeDeclaredKinds([frameKind, paneKind, { id: "plan", title: "Plan", icon: "list-checks", description: "d", view: "frame" }]);
    expect(modCanvasKinds.value.map((kind) => kind.id)).toEqual(["mod:flaky-tests:board", "mod:flaky-tests:list"]);

    const frame = canvasTypes.get(frameKind.id)!;
    const tab = frame.fromServer!({ ...(snapshot as object), kind: frameKind.id } as never)!;
    expect(frame.component).toBe(ModKindCanvas);
    expect(frame.props!(tab, "s1")).toMatchObject({ sessionId: "s1", canvasId: "cv_1", kind: frameKind.id, version: 4, mod: "flaky-tests" });

    const pane = canvasTypes.get(paneKind.id)!;
    const paneTab = pane.fromServer!({ ...(snapshot as object), kind: paneKind.id } as never)!;
    expect(pane.component).toBe(ModKindCanvas);
    expect(pane.props!(paneTab, "s1")).toMatchObject({ sessionId: "s1", canvasId: "cv_1", version: 4, mod: "flaky-tests", kind: paneKind.id });
  });

  it("keeps a canvas of a mod that is off as a tab that says so, and drops the stub once the kind is declared again", () => {
    contributeDeclaredKinds([{ id: "plan", title: "Plan", icon: "list-checks", description: "d", view: "frame" }]);
    expect(isServerCanvasKind(frameKind.id)).toBe(false);

    contributeOffModKinds([{ kind: frameKind.id }, { kind: "plan" }, { kind: "page" }]);
    expect(isServerCanvasKind(frameKind.id)).toBe(true);
    expect(canvasTypes.get(frameKind.id)?.component).toBe(ModKindCanvas);
    const tab = canvasTypes.get(frameKind.id)!.fromServer!({ ...(snapshot as object), kind: frameKind.id } as never)!;
    expect(canvasTypes.get(frameKind.id)!.props!(tab, "s1")).toMatchObject({ mod: "flaky-tests" });
    expect(modCanvasKinds.value).toEqual([]);

    contributeDeclaredKinds([frameKind]);
    expect(modCanvasKinds.value.map((kind) => kind.id)).toEqual([frameKind.id]);
  });

  it("turns a kind whose mod goes off into the stub in the same step, so an open tab never meets an unregistered kind", () => {
    contributeDeclaredKinds([{ id: "plan", title: "Plan", icon: "list-checks", description: "d", view: "frame" }, frameKind]);
    expect(modCanvasKinds.value).toHaveLength(1);

    contributeDeclaredKinds([{ id: "plan", title: "Plan", icon: "list-checks", description: "d", view: "frame" }]);
    // The type stays (the tab isn't torn down); the component says the mod is off because nothing declares the kind now.
    expect(isServerCanvasKind(frameKind.id)).toBe(true);
    expect(modCanvasKinds.value).toEqual([]);
  });

  it("shows no mod canvas at all while Canvas kinds is off", () => {
    contributeDeclaredKinds([]);
    contributeOffModKinds([{ kind: frameKind.id }]);
    expect(isServerCanvasKind(frameKind.id)).toBe(false);
    expect(modCanvasKinds.value).toEqual([]);
  });
});

describe("ModKindCanvas", () => {
  beforeEach(() => setActivePinia(createPinia()));
  afterEach(() => contributeDeclaredKinds([]));
  const data = { state: { tests: [] }, title: "Flaky tests", by: null } as never;
  const props = { sessionId: "s1", canvasId: "cv_1", kind: frameKind.id, mod: "flaky-tests", version: 1, data };

  it("draws the mod's frame, then says the mod is off when nothing declares the kind, in the same mounted tab", async () => {
    contributeDeclaredKinds([{ id: "plan", title: "Plan", icon: "list-checks", description: "d", view: "frame" }, frameKind]);
    const wrapper = mount(ModKindCanvas, { props });
    expect(wrapper.find("[data-testid=declared-canvas-frame]").exists()).toBe(true);

    contributeDeclaredKinds([{ id: "plan", title: "Plan", icon: "list-checks", description: "d", view: "frame" }]);
    await flushPromises();
    expect(wrapper.find("[data-testid=declared-canvas-frame]").exists()).toBe(false);
    expect(wrapper.get("[data-testid=mod-kind-off]").text()).toContain("flaky-tests is off");

    contributeDeclaredKinds([{ id: "plan", title: "Plan", icon: "list-checks", description: "d", view: "frame" }, frameKind]);
    await flushPromises();
    expect(wrapper.find("[data-testid=declared-canvas-frame]").exists()).toBe(true);
  });
});

describe("ModKindOff", () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    setModOn.mockReset().mockResolvedValue({ name: "flaky-tests", off: null, versions: [] });
  });

  it("says the mod is off and turns it on with the Settings switch", async () => {
    const wrapper = mount(ModKindOff, { props: { sessionId: "s1", mod: "flaky-tests", title: "Flaky tests" } });
    expect(wrapper.get("[data-testid=mod-pane-off]").text()).toContain("flaky-tests is off");
    expect(wrapper.text()).toContain("This canvas is drawn by the flaky-tests mod.");
    await wrapper.get("[data-testid=mod-pane-turn-on]").trigger("click");
    expect(setModOn).toHaveBeenCalledWith("flaky-tests", true, null);
  });
});

describe("ModKindPaneCanvas", () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    fetchMock.mockReset();
  });

  it("asks the mod's Pane hook to draw it with the canvas's state, and again when the version changes", async () => {
    fetchMock.mockImplementation(async () => new Response(JSON.stringify({ tree: { type: "Text", text: "2 flaky" }, mods: [] })));
    const wrapper = mount(ModKindPaneCanvas, {
      props: { sessionId: "s1", canvasId: "cv_1", mod: "flaky-tests", kind: "list", title: "Flaky tests", version: 1, state: { tests: ["a", "b"] } },
    });
    await flushPromises();

    const [, path, init] = fetchMock.mock.calls[0]!;
    expect(path).toBe("/api/sessions/s1/mods/render");
    expect(JSON.parse(init.body)).toEqual({
      site: "Pane",
      requestId: "cv_1",
      mod: "flaky-tests",
      props: { title: "Flaky tests", kind: "list", canvasId: "cv_1", version: 1, state: { tests: ["a", "b"] } },
    });
    expect(wrapper.find("[data-testid=mod-kind-pane-empty]").exists()).toBe(false);

    await wrapper.setProps({ version: 2, state: { tests: ["a"] } });
    await flushPromises();
    expect(fetchMock).toHaveBeenCalledTimes(2);
    expect(JSON.parse(fetchMock.mock.calls[1]![2].body).props.version).toBe(2);
  });

  it("says it's waiting while the mod hasn't drawn it", async () => {
    fetchMock.mockImplementation(async () => new Response(JSON.stringify({ tree: null, mods: [] })));
    const wrapper = mount(ModKindPaneCanvas, {
      props: { sessionId: "s1", canvasId: "cv_1", mod: "flaky-tests", kind: "list", title: "Flaky tests", version: 1, state: {} },
    });
    await flushPromises();
    expect(wrapper.get("[data-testid=mod-kind-pane-empty]").text()).toContain("Nothing to show here yet");
  });
});
