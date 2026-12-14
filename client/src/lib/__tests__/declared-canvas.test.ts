import { afterEach, describe, expect, it, vi } from "vitest";
import { canvasTypes, contributeDeclaredKinds, isDeclaredKind, isServerCanvasKind } from "@/lib/canvas-registry";
import { readCanvasMessage, writeDeclaredCanvas } from "@/lib/declared-canvas";
import type { MachineTarget } from "@/lib/machine-target";

describe("readCanvasMessage", () => {
  it("reads the four messages the SDK sends", () => {
    expect(readCanvasMessage({ type: "fleet:canvas-hello" })).toEqual({ type: "fleet:canvas-hello" });
    expect(readCanvasMessage({ type: "fleet:canvas-write", id: 1, patch: [{ op: "add" }], ifVersion: 2 }))
      .toEqual({ type: "fleet:canvas-write", id: 1, patch: [{ op: "add" }], ifVersion: 2 });
    expect(readCanvasMessage({ type: "fleet:canvas-reply", text: "hi" })).toEqual({ type: "fleet:canvas-reply", text: "hi" });
    expect(readCanvasMessage({ type: "fleet:canvas-attention", label: "x" })).toEqual({ type: "fleet:canvas-attention", label: "x" });
  });

  it.each([
    null,
    "text",
    { type: "fleet:page-reply", text: "x" },
    { type: "fleet:canvas-write", id: 1, patch: "not a list", ifVersion: 2 },
    { type: "fleet:canvas-write", id: 1.5, patch: [], ifVersion: 2 },
    { type: "fleet:canvas-write", id: 1, patch: [], ifVersion: "2" },
    { type: "fleet:canvas-write", id: 1, patch: [{ v: "x".repeat(300_000) }], ifVersion: 2 },
    { type: "fleet:canvas-reply", text: "   " },
  ])("refuses %j", (data) => {
    expect(readCanvasMessage(data)).toBeNull();
  });
});

describe("writeDeclaredCanvas", () => {
  const target = (result: unknown) => ({ api: { PATCH: vi.fn().mockResolvedValue(result) } }) as unknown as MachineTarget & { api: { PATCH: ReturnType<typeof vi.fn> } };

  it("sends the patch at the version it names and gives back the new state", async () => {
    const machine = target({ data: { version: 4, state: { a: 1 } }, response: { status: 200 } });

    const result = await writeDeclaredCanvas(machine, "s1", "cv_1", [{ op: "add" }], 3);

    expect(machine.api.PATCH).toHaveBeenCalledWith("/api/sessions/{id}/canvases/{canvasId}/state", {
      params: { path: { id: "s1", canvasId: "cv_1" } },
      body: { patch: [{ op: "add" }], ifVersion: 3 },
    });
    expect(result).toEqual({ ok: true, version: 4, state: { a: 1 } });
  });

  it("reads a 409 as stale, with the canvas as it is now", async () => {
    const result = await writeDeclaredCanvas(
      target({ error: { error: "moved", canvasId: "cv_1", version: 5, state: { a: 2 } }, response: { status: 409 } }), "s1", "cv_1", [], 3);

    expect(result).toEqual({ ok: false, stale: true, version: 5, state: { a: 2 }, error: "moved" });
  });

  it("says why any other refusal happened, and survives a network failure", async () => {
    expect(await writeDeclaredCanvas(target({ error: { error: "bad patch" }, response: { status: 422 } }), "s1", "cv_1", [], 3))
      .toEqual({ ok: false, stale: false, error: "bad patch" });
    const down = { api: { PATCH: vi.fn().mockRejectedValue(new Error("offline")) } } as unknown as MachineTarget;
    expect(await writeDeclaredCanvas(down, "s1", "cv_1", [], 3)).toMatchObject({ ok: false, stale: false });
  });
});

describe("contributeDeclaredKinds", () => {
  afterEach(() => contributeDeclaredKinds([]));

  it("adds a kind with a tab the server's snapshot fills in, and takes it away again", () => {
    expect(isServerCanvasKind("plan")).toBe(false);

    contributeDeclaredKinds([{ id: "plan", title: "Plan", icon: "list-checks", description: "d", view: "frame" }]);

    expect(isServerCanvasKind("plan")).toBe(true);
    expect(isDeclaredKind("plan")).toBe(true);
    expect(isDeclaredKind("page")).toBe(false);
    const type = canvasTypes.get("plan")!;
    expect(type.pickable).toBeUndefined();
    const tab = type.fromServer!({ canvasId: "cv_1", kind: "plan", title: "Ship it", version: 3, state: { steps: [] }, actor: "user" } as never);
    expect(tab).toMatchObject({ id: "canvas:cv_1", kind: "plan", server: { canvasId: "cv_1", kind: "plan", version: 3 }, declared: { title: "Ship it", by: "you" } });
    expect(type.props!(tab!, "s1")).toMatchObject({ sessionId: "s1", canvasId: "cv_1", kind: "plan", version: 3 });

    contributeDeclaredKinds([]);
    expect(isServerCanvasKind("plan")).toBe(false);
  });
});
