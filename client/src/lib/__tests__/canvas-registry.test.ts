import { createPinia, setActivePinia } from "pinia";
import { beforeEach, describe, expect, it } from "vitest";
import { canvasIcon, canvasTitle, canvasType, canvasTypes, pickableCanvasTypes, fileIcon } from "@/lib/canvas-registry";
import { getVisualRenderer } from "@/lib/visual-renderer-registry";
import { useCanvasesStore, type CanvasInstance } from "@/stores/canvases";

describe("canvas kinds", () => {
  it("has these kinds, each with its own label", () => {
    expect(canvasTypes.items.value.map((type) => type.kind)).toEqual([
      "changes", "files", "context", "progress", "turns", "agents", "visual", "browser", "page", "file", "mcp-view", "mod",
    ]);
    expect(canvasTypes.items.value.map((type) => type.label)).toEqual([
      "Changes", "Files", "Context", "Progress", "Turns", "Agents", "Document", "Browser", "Page", "File", "View", "Mod",
    ]);
    for (const type of canvasTypes.items.value) {
      expect(type.component).toBeTruthy();
      expect(type.icon).toBeTruthy();
    }
  });

  it("offers these in the + menu, in this order", () => {
    expect(pickableCanvasTypes().map((type) => type.kind)).toEqual(["context", "progress", "changes", "files", "turns", "agents"]);
  });

  it("titles a canvas by its file, page, browser, payload, or kind", () => {
    const base = { id: "x", kind: "changes" } as CanvasInstance;
    expect(canvasTitle(base)).toBe("Changes");
    expect(canvasTitle({ ...base, kind: "file", file: { path: "src/a/b.ts", preview: false, view: "edit" } })).toBe("b.ts");
    expect(canvasTitle({ ...base, kind: "page", page: { title: "Options" } as never })).toBe("Options");
    expect(canvasTitle({ ...base, kind: "browser", browser: { url: "http://x", title: "Tab" } })).toBe("Tab");
    expect(canvasTitle({ ...base, kind: "visual", payload: { $type: "markdown", content: "# Notes", title: "Notes" } })).toBe("Notes");
  });

  it("icons a canvas by its file, payload or kind", () => {
    const base = { id: "x", kind: "files" } as CanvasInstance;
    expect(canvasIcon(base)).toBe(canvasType("files").icon);
    expect(canvasIcon({ ...base, kind: "file", file: { path: "a.json", preview: false, view: "edit" } })).toBe(fileIcon("a.json"));
    expect(canvasIcon({ ...base, kind: "visual", payload: { $type: "html", content: "<p/>" } })).not.toBe(canvasType("visual").icon);
  });

  it("throws for a kind nobody registered", () => {
    expect(() => canvasTitle({ id: "x", kind: "mystery" as never })).toThrow(TypeError);
  });
});

describe("a server canvas of a kind the client does not know", () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    localStorage.clear();
  });

  it("is left out of the session's canvases", () => {
    const store = useCanvasesStore();
    store.setServerCanvases("s1", [
      { canvasId: "cv_new", kind: "hologram", title: "From the future", version: 1, state: {} },
      { canvasId: "cv_seq", kind: "sequence", title: "Calls", version: 1, state: { source: "sequenceDiagram" } },
      { canvasId: "cv_dia", kind: "diagram", title: "Flow", version: 1, state: { nodes: [], edges: [] } },
      { canvasId: "cv_page", kind: "page", title: "Options", version: 1, state: { pageId: "pg_1", entry: "a.html" } },
    ]);

    expect(store.sessionCanvases("s1").canvases.map((canvas) => canvas.id)).toEqual(["changes", "files", "canvas:cv_page"]);
  });
});

describe("visual renderers", () => {
  it("has a different renderer for each payload type", () => {
    const all = ["html", "markdown"].map((type) => getVisualRenderer(type));
    expect(all.every(Boolean)).toBe(true);
    expect(new Set(all).size).toBe(2);
  });

  it("has none for a type nobody handles", () => {
    expect(getVisualRenderer("visual/flow")).toBeNull();
    expect(getVisualRenderer("")).toBeNull();
  });
});
