import { mount } from "@vue/test-utils";
import { describe, expect, it, vi } from "vitest";
import { defineComponent, h } from "vue";
import VisualCanvas from "@/components/canvas/VisualCanvas.vue";
import { provideCanvasAnnotate } from "@/composables/use-canvas-annotation";
import type { VisualPayload } from "@/lib/visual-payload";

/** visual-render (canvas-engine piece S0-B): the canvas that draws the agent's markdown and HTML documents. */

const Renderer = (name: string) => defineComponent({
  name,
  props: { content: String, annotatable: Boolean },
  emits: ["annotate"],
  setup: (props, { emit }) => () => h("div", { class: `renderer-${name}`, "data-annotatable": String(props.annotatable), onClick: () => emit("annotate", { kind: "selection" }, { x: 1, y: 2 }) }, props.content),
});

vi.mock("@/lib/visual-renderer-registry", () => ({
  getVisualRenderer: (type: string) => (type === "markdown" ? Renderer("Markdown") : type === "html" ? Renderer("Html") : null),
}));

function show(payload: VisualPayload, handler = vi.fn()) {
  const Parent = defineComponent({
    setup() {
      provideCanvasAnnotate(handler);
      return () => h(VisualCanvas, { payload });
    },
  });
  return { wrapper: mount(Parent), handler };
}

describe("VisualCanvas (characterisation)", () => {
  it("visual-render: a markdown document is labelled Document, drawn by the markdown renderer, and can be annotated", () => {
    const { wrapper } = show({ $type: "markdown", title: "Plan", content: "# Plan" });

    expect(wrapper.get(".visual-canvas__title").text()).toBe("Plan");
    expect(wrapper.get(".visual-canvas__kind").text()).toBe("Document");
    expect(wrapper.get(".renderer-Markdown").text()).toBe("# Plan");
    expect(wrapper.get(".renderer-Markdown").attributes("data-annotatable")).toBe("true");
    expect(wrapper.get(".visual-canvas__content").classes()).toContain("visual-canvas__content--document");
  });

  it("visual-render: an HTML page is labelled HTML, drawn by the HTML renderer, and can't be annotated", () => {
    const { wrapper } = show({ $type: "html", title: "Mock", content: "<p>hi</p>" });

    expect(wrapper.get(".visual-canvas__kind").text()).toBe("HTML");
    expect(wrapper.get(".renderer-Html").text()).toBe("<p>hi</p>");
    expect(wrapper.get(".renderer-Html").attributes("data-annotatable")).toBe("false");
    expect(wrapper.get(".visual-canvas__content").classes()).not.toContain("visual-canvas__content--document");
  });

  it("visual-render: without a title the file name is the title, and without either it's Document", () => {
    expect(show({ $type: "markdown", content: "x", sourceFilePath: "docs/notes/plan.md" }).wrapper.get(".visual-canvas__title").text()).toBe("plan.md");
    expect(show({ $type: "markdown", content: "x" }).wrapper.get(".visual-canvas__title").text()).toBe("Document");
  });

  it("visual-render: annotating hands the selection to the panel with the source file, or the title when there's none", async () => {
    const withFile = show({ $type: "markdown", title: "Plan", content: "x", sourceFilePath: "docs/plan.md" });
    await withFile.wrapper.get(".renderer-Markdown").trigger("click");
    expect(withFile.handler).toHaveBeenCalledWith({ kind: "selection" }, { x: 1, y: 2 }, "docs/plan.md");

    const withoutFile = show({ $type: "markdown", title: "Plan", content: "x" });
    await withoutFile.wrapper.get(".renderer-Markdown").trigger("click");
    expect(withoutFile.handler).toHaveBeenCalledWith({ kind: "selection" }, { x: 1, y: 2 }, "Plan");
  });
});
