import { mount } from "@vue/test-utils";
import { describe, expect, it, vi } from "vitest";
import PageCanvas from "@/components/canvas/PageCanvas.vue";
import { MACHINE_TARGET, targetFor } from "@/lib/machine-target";
import type { MachineConnection } from "@/lib/machines";
import type { ShownPage } from "@/lib/server-canvas";

/** page-frame, other machine (canvas-engine piece S0-B): a session on another machine frames that machine's /pages URL. */

const mini: MachineConnection = {
  id: "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
  name: "mini",
  baseUrl: "http://mini.example.test:2113",
  token: "mini-token-0123456789",
  addedAt: "2026-10-08T00:00:00.000Z",
};

const page: ShownPage & { title: string } = {
  pageId: "pg_0123456789abcdef0123456789abcdef",
  entry: "options a.html",
  source: "/tmp/mockups/options a.html",
  files: 1,
  bytes: 10,
  shownAt: "2026-09-28T10:00:00Z",
  warnings: [],
  title: "Options",
};

describe("PageCanvas on another machine (characterisation)", () => {
  it("page-frame: a session on another machine frames that machine's copy of the page, not this one's", () => {
    const wrapper = mount(PageCanvas, {
      props: { sessionId: "s1", page },
      global: { provide: { [MACHINE_TARGET]: () => targetFor(mini) } },
    });

    expect(wrapper.get("iframe").attributes("src")).toContain("http://mini.example.test:2113/pages/pg_0123456789abcdef0123456789abcdef/options%20a.html");
  });

  it("page-frame: Open in a new tab opens that same address", async () => {
    const open = vi.spyOn(window, "open").mockReturnValue(null);
    const wrapper = mount(PageCanvas, {
      props: { sessionId: "s1", page },
      global: { provide: { [MACHINE_TARGET]: () => targetFor(mini) } },
    });
    const framed = wrapper.get("iframe").attributes("src");

    await wrapper.get('button[aria-label="Open in a new tab"], a[aria-label="Open in a new tab"]').trigger("click");

    expect(open).toHaveBeenCalledWith(framed, "_blank", "noopener");
    open.mockRestore();
  });
});
