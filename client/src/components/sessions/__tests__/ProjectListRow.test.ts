import { mount } from "@vue/test-utils";
import { describe, expect, it } from "vitest";
import type { ProjectResponse } from "@/api/client";
import ProjectListRow from "../ProjectListRow.vue";

function project(overrides: Partial<ProjectResponse> = {}): ProjectResponse {
  return {
    id: "p-1",
    name: "Lantern Notes",
    description: null,
    type: "project",
    position: 0,
    sessionCount: 9,
    rootCount: 8,
    liveCount: 0,
    waitingCount: 0,
    lastActivityAt: null,
    createdAt: "2026-12-01T00:00:00Z",
    updatedAt: "2026-12-01T00:00:00Z",
    ...overrides,
  };
}

const mountRow = (p: ProjectResponse, picked = false) => mount(ProjectListRow, {
  props: { project: p, picked, dropOver: false },
});

describe("ProjectListRow", () => {
  it("has an empty slot when nothing waits or runs, and the total in the tooltip", () => {
    const wrapper = mountRow(project());

    expect(wrapper.find("[data-testid='project-slot']").exists()).toBe(false);
    const row = wrapper.get("[data-testid='project-list-row']");
    expect(row.text()).toBe("Lantern Notes");
    expect(row.attributes("title")).toContain("8 sessions");
  });

  it("says what runs, with a spoken count", () => {
    const wrapper = mountRow(project({ liveCount: 2 }));

    const slot = wrapper.get("[data-testid='project-slot']");
    expect(slot.attributes("data-slot")).toBe("running");
    expect(slot.text()).toContain("2 running");
  });

  it("puts what waits on you ahead of what runs", () => {
    const wrapper = mountRow(project({ liveCount: 2, waitingCount: 1 }));

    const slot = wrapper.get("[data-testid='project-slot']");
    expect(slot.attributes("data-slot")).toBe("waiting");
    expect(slot.text()).toContain("1 waiting on you");
    expect(slot.text()).not.toContain("running");
  });

  it("marks the picked project and tells the tooltip when it was last active", () => {
    const wrapper = mountRow(project({ lastActivityAt: new Date().toISOString() }), true);

    expect(wrapper.get("[data-testid='project-list-row']").attributes("aria-current")).toBe("true");
    expect(wrapper.get("[data-testid='project-list-row']").attributes("title")).toContain("Last active");
  });

  it("offers ⋯ on a project but not on Scratch", () => {
    expect(mountRow(project()).find("[data-testid='project-row-more']").exists()).toBe(true);
    expect(mountRow(project({ type: "scratch" })).find("[data-testid='project-row-more']").exists()).toBe(false);
  });

  it("selects on click", async () => {
    const wrapper = mountRow(project());
    await wrapper.get("[data-testid='project-list-row']").trigger("click");
    expect(wrapper.emitted("select")).toHaveLength(1);
  });
});
