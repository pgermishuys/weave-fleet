import { mount } from "@vue/test-utils";
import { beforeEach, describe, expect, it } from "vitest";
import { createPinia, setActivePinia } from "pinia";
import ToolCard from "@/components/session/ToolCard.vue";
import { useWorkspaceUiStore } from "@/stores/workspace-ui";

describe("ToolCard", () => {
  beforeEach(() => {
    setActivePinia(createPinia());
  });

  it("offers Improve on a finished call that loaded a built-in skill, without opening the row", async () => {
    const wrapper = mount(ToolCard, {
      global: { plugins: [createPinia()] },
      props: { id: "skill-1", title: "fleet-code-review", kind: "skill", status: "Completed", improvable: true, initiallyCollapsed: true },
    });

    const improve = wrapper.get('[data-testid="tool-card-improve"]');
    expect(improve.attributes("aria-label")).toBe("Improve fleet-code-review");
    await improve.trigger("click");

    expect(wrapper.emitted("improve")).toHaveLength(1);
    expect(wrapper.get('[data-testid="tool-card"]').attributes("open")).toBeUndefined();
  });

  it("lets a HydraFusion pass row wrap its facts and keeps a path row to one clipped line", () => {
    const pass = mount(ToolCard, {
      global: { plugins: [createPinia()] },
      props: { id: "p-1", title: "Solver · gpt-5.6-sol · 2.5 s · 5.17 credits", kind: "hydrafusion_pass", status: "Completed" },
    });
    const turn = mount(ToolCard, {
      global: { plugins: [createPinia()] },
      props: { id: "t-1", title: "Cascade · 4.07 credits · 3 requests", kind: "copilot_turn", status: "Completed" },
    });
    const read = mount(ToolCard, {
      global: { plugins: [createPinia()] },
      props: { id: "r-1", title: "…/ledger.ts", kind: "read", status: "Completed" },
    });

    expect(pass.get('[data-testid="tool-card-header"]').classes()).toContain("tool-header--wraps");
    expect(turn.get('[data-testid="tool-card-header"]').classes()).toContain("tool-header--wraps");
    expect(read.get('[data-testid="tool-card-header"]').classes()).not.toContain("tool-header--wraps");
  });

  it("leaves Improve off a skill that isn't Fleet's or hasn't finished loading", () => {
    const other = mount(ToolCard, {
      global: { plugins: [createPinia()] },
      props: { id: "skill-2", title: "my-skill", kind: "skill", status: "Completed" },
    });
    const running = mount(ToolCard, {
      global: { plugins: [createPinia()] },
      props: { id: "skill-3", title: "fleet-run", kind: "skill", status: "Running", improvable: true },
    });

    expect(other.find('[data-testid="tool-card-improve"]').exists()).toBe(false);
    expect(running.find('[data-testid="tool-card-improve"]').exists()).toBe(false);
  });

  it("renders_stable_test_ids_for_summary_output_and_empty_state", async () => {
    const pinia = createPinia();
    const wrapper = mount(ToolCard, {
      global: { plugins: [pinia] },
      props: {
        id: "tool-card-1",
        title: "Bash",
        kind: "bash",
        status: "Completed",
        summary: "Completed command execution",
        output: "line 1\nline 2",
      },
    });

    expect(wrapper.get('[data-testid="tool-card"]').attributes("data-tool-card-id")).toBe("tool-card-1");
    expect(wrapper.find('[data-testid="tool-card-header"]').exists()).toBe(true);
    expect(wrapper.find('[data-testid="tool-card-body"]').exists()).toBe(true);
    expect(wrapper.get('[data-testid="tool-card-summary"]').text()).toBe("Completed command execution");
    expect(wrapper.get('[data-testid="tool-card-output"]').text()).toContain("line 1");
    expect(wrapper.find('[data-testid="tool-card-empty-state"]').exists()).toBe(false);
  });

  it("renders_empty_state_with_stable_selector_when_tool_has_no_content", () => {
    const pinia = createPinia();
    const wrapper = mount(ToolCard, {
      global: { plugins: [pinia] },
      props: {
        id: "tool-card-empty",
        title: "Read",
      },
    });

    expect(wrapper.get('[data-testid="tool-card-empty-state"]').text()).toBe("No output captured");
  });

  it("shows_diff_rows_with_stable_selectors_when_inline_diffs_are_enabled", async () => {
    const pinia = createPinia();
    setActivePinia(pinia);
    useWorkspaceUiStore(pinia).setInlineToolDiffs(true);

    const wrapper = mount(ToolCard, {
      global: { plugins: [pinia] },
      props: {
        id: "tool-card-diff",
        title: "Edit",
        kind: "Tool",
        status: "Completed",
        initiallyCollapsed: true,
        diffLines: [
          { type: "context", content: "@@ -1,2 +1,2 @@" },
          { type: "remove", content: "-old line", oldLineNumber: 1 },
          { type: "add", content: "+new line", newLineNumber: 1 },
        ],
      },
    });

    const diffRows = wrapper.findAll('[data-testid="tool-card-diff-row"]');

    expect(wrapper.find('[data-testid="tool-card-body"]').exists()).toBe(true);
    expect(wrapper.find('[data-testid="tool-card-diff"]').exists()).toBe(true);
    expect(diffRows).toHaveLength(3);
    expect(diffRows[0]?.attributes("data-diff-type")).toBe("context");
    expect(diffRows[1]?.attributes("data-diff-type")).toBe("remove");
    expect(diffRows[2]?.attributes("data-diff-type")).toBe("add");
  });

  it("offers to show the canvas a finished tool opened", async () => {
    const props = { id: "tool-card-app", title: "Shop · http://localhost:5173/", kind: "fleet_app_start", canvasId: "cv_1", initiallyCollapsed: true };
    const running = mount(ToolCard, { props: { ...props, status: "Running" } });
    const done = mount(ToolCard, { props: { ...props, status: "Completed" } });

    expect(running.find('[data-testid="tool-card-show"]').exists()).toBe(false);
    expect(done.get('[data-testid="tool-card-header"]').text()).toContain("Run app");
    await done.get('[data-testid="tool-card-show"]').trigger("click");

    expect(done.emitted("show-canvas")).toEqual([["cv_1"]]);
    expect(done.get('[data-testid="tool-card"]').attributes("open")).toBeUndefined();
  });

  it("says quietly that a retired diagram is gone instead of offering to show it", () => {
    for (const kind of ["fleet_canvas_open", "mcp__fleet__fleet_canvas_patch"]) {
      const card = mount(ToolCard, { props: { id: "tool-card-diagram", title: "Request path", kind, canvasId: "cv_1", status: "Completed", initiallyCollapsed: true } });

      expect(card.find('[data-testid="tool-card-show"]').exists(), kind).toBe(false);
      expect(card.get('[data-testid="tool-card-retired"]').text(), kind).toBe("Diagram retired");
    }
    // The same tool name opens a declared kind (Plan) now: that card is no diagram, and it can show its canvas.
    const plan = mount(ToolCard, {
      props: { id: "tool-card-plan", title: "Release", kind: "fleet_canvas_open", input: { kind: "plan", input: { title: "Release", steps: [] } }, canvasId: "cv_3", status: "Completed" },
    });
    expect(plan.find('[data-testid="tool-card-retired"]').exists()).toBe(false);
    const page = mount(ToolCard, { props: { id: "tool-card-page", title: "Charts", kind: "fleet_page_show", canvasId: "cv_2", status: "Completed" } });
    expect(page.find('[data-testid="tool-card-retired"]').exists()).toBe(false);
  });
});
