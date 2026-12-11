import { flushPromises, mount } from "@vue/test-utils";
import { createPinia, setActivePinia } from "pinia";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("@/api/client", () => ({
  api: { GET: vi.fn(), POST: vi.fn(), PUT: vi.fn(), DELETE: vi.fn(), PATCH: vi.fn() },
}));

import { api, type SessionListItem } from "@/api/client";
import ContextRing from "@/components/session/ContextRing.vue";
import { _resetSessionContextForTesting, publishSessionContext } from "@/composables/use-session-context";
import { resetHarnessUsageForTests } from "@/composables/use-harness-usage";
import { toContextUsage } from "@/lib/context-usage";
import { useSessionsStore } from "@/stores/sessions";
import { formatWhen } from "@/lib/format";
import { sessionCommands } from "@/lib/session-commands";

const mockApi = vi.mocked(api);

function publish(overrides: Record<string, unknown> = {}): void {
  publishSessionContext("s1", toContextUsage({
    sessionId: "s1",
    used: 76_000,
    limit: 200_000,
    compactsAt: 167_000,
    modelId: "claude-opus-5",
    lastCall: { input: 1_000, cacheRead: 74_500, cacheWrite: 0, output: 500, reasoning: 0, used: 76_000 },
    compacting: false,
    turns: [
      { used: 40_000, limit: 200_000, at: "2026-10-06T10:00:00Z", afterCompaction: false },
      { used: 76_000, limit: 200_000, at: "2026-10-06T10:05:00Z", afterCompaction: false },
    ],
    updatedAt: "2026-10-06T10:05:00Z",
    ...overrides,
  }));
}

function seedSession(capabilities: Record<string, unknown> = {}, totalCost = 1.42, harnessType = "claude-code"): void {
  useSessionsStore().setSessions([{
    harnessType,
    session: { id: "s1", title: "T", time: { created: 1, updated: 2 }, tags: [] },
    totalCost,
    capabilities: { canCompact: true, compactDisabledReason: null, ...capabilities },
  } as unknown as SessionListItem]);
}

function mountRing() {
  return mount(ContextRing, { props: { sessionId: "s1" }, attachTo: document.body, global: { stubs: { teleport: false } } });
}

function popover(): HTMLElement | null {
  return document.querySelector<HTMLElement>('[data-testid="context-popover"]');
}

describe("ContextRing", () => {
  beforeEach(() => {
    _resetSessionContextForTesting();
    resetHarnessUsageForTests();
    mockApi.POST.mockReset();
    mockApi.GET.mockReset();
    mockApi.GET.mockResolvedValue({ data: [], response: { ok: true } } as never);
    seedSession();
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("shows nothing until the session's harness has reported a call", () => {
    const wrapper = mountRing();
    expect(wrapper.find('[data-testid="context-ring"]').exists()).toBe(false);
    wrapper.unmount();
  });

  it("is a quiet ring under three-quarters, and says how full on hover", async () => {
    publish();
    const wrapper = mountRing();
    await flushPromises();

    const ring = wrapper.get('[data-testid="context-ring"]');
    expect(ring.attributes("data-tone")).toBe("ok");
    expect(ring.text()).toBe("38%· 76,000 tokens");
    expect(ring.classes()).not.toContain("context-ring--amber");
    expect(ring.attributes("title")).toBe("Context: 38% of 200k tokens");
    wrapper.unmount();
  });

  it("shows the percentage once it's getting full, in the tone that says so", async () => {
    publish({ used: 182_000 });
    const wrapper = mountRing();
    await flushPromises();

    const ring = wrapper.get('[data-testid="context-ring"]');
    expect(ring.attributes("data-tone")).toBe("danger");
    expect(ring.text()).toBe("91%· 182,000 tokens");
    expect(ring.classes()).toContain("context-ring--amber");
    wrapper.unmount();
  });

  it("opens the details: the size, each turn, the last call and what the session cost", async () => {
    publish();
    const wrapper = mountRing();
    await flushPromises();

    await wrapper.get('[data-testid="context-ring"]').trigger("click");
    await flushPromises();

    const text = popover()?.textContent ?? "";
    expect(text).toContain("38%");
    expect(text).toContain("76,000 of 200,000 tokens · claude-opus-5");
    expect(text).toContain("compacts at ~84%");
    expect(text).toContain("2 turns");
    expect(text).toContain("Read from cache74,500");
    expect(text).toContain("About 2 turns");
    expect(text).toContain("$1.42");
    expect(popover()?.querySelectorAll(".context-card__bar")).toHaveLength(2);
    wrapper.unmount();
  });

  it("shows the call's split by kind for a normal call", async () => {
    publish();
    const wrapper = mountRing();
    await flushPromises();
    await wrapper.get('[data-testid="context-ring"]').trigger("click");
    await flushPromises();

    const text = popover()?.textContent ?? "";
    expect(text).toContain("Read from cache");
    expect(text).toContain("New input");
    expect(text).toContain("Output");
    wrapper.unmount();
  });

  it("leaves out the split when the harness gave only the call's total, but keeps the size", async () => {
    publish({ lastCall: { input: 76_000, cacheRead: 0, cacheWrite: 0, output: 0, reasoning: 0, used: 76_000, totalOnly: true } });
    const wrapper = mountRing();
    await flushPromises();
    await wrapper.get('[data-testid="context-ring"]').trigger("click");
    await flushPromises();

    const text = popover()?.textContent ?? "";
    expect(text).not.toContain("Read from cache");
    expect(text).not.toContain("New input");
    expect(text).toContain("76,000 of 200,000 tokens");
    wrapper.unmount();
  });

  it("compacts now, and says why when Fleet refuses", async () => {
    publish();
    mockApi.POST.mockResolvedValueOnce({ data: undefined, error: undefined, response: new Response(null, { status: 202 }) } as never);
    mockApi.POST.mockResolvedValueOnce({ data: undefined, error: { error: "Wait for the agent to finish its turn, then compact." }, response: new Response(null, { status: 409 }) } as never);
    const wrapper = mountRing();
    await flushPromises();
    await wrapper.get('[data-testid="context-ring"]').trigger("click");
    await flushPromises();

    document.querySelector<HTMLButtonElement>('[data-testid="context-compact"]')!.click();
    await flushPromises();
    expect(mockApi.POST).toHaveBeenCalledWith("/api/sessions/{id}/compact", { params: { path: { id: "s1" } } });
    expect(document.querySelector('[data-testid="context-error"]')).toBeNull();

    document.querySelector<HTMLButtonElement>('[data-testid="context-compact"]')!.click();
    await flushPromises();
    expect(document.querySelector('[data-testid="context-error"]')?.textContent).toContain("Wait for the agent to finish its turn");
    wrapper.unmount();
  });

  it("can't compact when the session says it can't, with its reason", async () => {
    seedSession({ canCompact: false, compactDisabledReason: "Wait for the agent to finish its turn." });
    publish();
    const wrapper = mountRing();
    await flushPromises();
    await wrapper.get('[data-testid="context-ring"]').trigger("click");
    await flushPromises();

    const button = document.querySelector<HTMLButtonElement>('[data-testid="context-compact"]')!;
    expect(button.disabled).toBe(true);
    expect(button.title).toBe("Wait for the agent to finish its turn.");
    wrapper.unmount();
  });

  it("after a compaction, says so until the next call measures it", async () => {
    publish({ used: null, lastCall: null, compactedAt: "2026-10-06T10:06:00Z" });
    const wrapper = mountRing();
    await flushPromises();

    const ring = wrapper.get('[data-testid="context-ring"]');
    expect(ring.attributes("title")).toContain("Context compacted");
    await ring.trigger("click");
    await flushPromises();
    expect(popover()?.textContent).toContain("Compacted");
    expect(popover()?.textContent).toContain("200,000 token window");
    wrapper.unmount();
  });

  it("shows the harness's usage limits under the context, when it reports them", async () => {
    const inTwoHours = new Date(Date.now() + 2 * 3_600_000 + 5 * 60_000);
    mockApi.GET.mockResolvedValue({
      data: [{
        harnessType: "claude-code",
        windows: [
          { window: "seven_day", utilization: 0.63, resetsAt: new Date(Date.now() + 4 * 86_400_000).toISOString(), status: "allowed" },
          { window: "five_hour", utilization: 0.82, resetsAt: inTwoHours.toISOString(), status: "warning" },
        ],
        updatedAt: new Date().toISOString(),
      }],
      response: { ok: true },
    } as never);
    publish();
    const wrapper = mountRing();
    await flushPromises();

    await wrapper.get('[data-testid="context-ring"]').trigger("click");
    await flushPromises();

    expect(mockApi.GET).toHaveBeenCalledWith("/api/harnesses/usage");
    const limits = Array.from(popover()?.querySelectorAll<HTMLElement>('[data-testid="context-limit"]') ?? []);
    expect(limits.map((limit) => limit.querySelector("span")?.textContent)).toEqual(["5-hour limit", "Weekly limit"]);
    const time = formatWhen(inTwoHours);
    expect(limits[0].textContent).toContain(`82% · resets ${time}`);
    expect(limits[0].dataset.tone).toBe("warn");
    expect(limits[1].textContent).toMatch(/63% · resets \w+/);
    expect(limits[1].dataset.tone).toBe("ok");
    wrapper.unmount();
  });

  it("shows no limits for a harness that reports none, as on a gateway", async () => {
    publish();
    const wrapper = mountRing();
    await flushPromises();

    await wrapper.get('[data-testid="context-ring"]').trigger("click");
    await flushPromises();

    expect(popover()?.querySelector('[data-testid="context-limits"]')).toBeNull();
    wrapper.unmount();
  });
});

describe("ContextRing breakdown", () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    _resetSessionContextForTesting();
    resetHarnessUsageForTests();
    mockApi.GET.mockReset();
    seedSession();
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  const breakdown = {
    sessionId: "s1",
    used: 76_000,
    limit: 200_000,
    compactsAt: 167_000,
    free: 124_000,
    parts: [
      { key: "setup", tokens: 40_000, estimated: true },
      { key: "user", tokens: 4_000, estimated: true },
      { key: "agent", tokens: 12_000, estimated: true },
      { key: "tools", tokens: 20_000, estimated: true },
      { key: "summary", tokens: 0, estimated: true },
    ],
  };

  function answer(enabled: boolean, breakdownResponse: unknown = { data: breakdown, response: { ok: true, status: 200 } }): void {
    mockApi.GET.mockImplementation((async (path: string) => {
      if (path === "/api/preferences") return { data: enabled ? { ContextBreakdown: "true" } : {}, response: { ok: true } };
      if (path === "/api/sessions/{id}/context/breakdown") return breakdownResponse;
      return { data: [], response: { ok: true } };
    }) as never);
  }

  async function openPopover() {
    publish();
    const wrapper = mountRing();
    await flushPromises();
    await wrapper.get('[data-testid="context-ring"]').trigger("click");
    await flushPromises();
    return wrapper;
  }

  const breakdownCalls = () => (mockApi.GET.mock.calls as unknown as unknown[][]).filter(([path]) => path === "/api/sessions/{id}/context/breakdown");

  it("splits the context and says which figures are estimates, when the switch is on", async () => {
    answer(true);
    const wrapper = await openPopover();

    const section = popover()?.querySelector('[data-testid="context-breakdown"]');
    expect(section?.textContent).toContain("Setup");
    expect(popover()?.querySelector('[data-testid="context-part-tools"]')?.textContent).toContain("about 20k");
    expect(popover()?.querySelector('[data-testid="context-part-free"]')?.textContent).toContain("124k");
    expect(popover()?.querySelector('[data-testid="context-part-summary"]')).toBeNull();
    expect(section?.textContent).toContain("Figures marked about are Fleet's estimate. The total is the harness's own.");
    expect(breakdownCalls()).toHaveLength(1);
    wrapper.unmount();
  });

  it("is the popover as it was, and asks for nothing, when the switch is off", async () => {
    answer(false);
    const wrapper = await openPopover();

    expect(popover()?.querySelector('[data-testid="context-breakdown"]')).toBeNull();
    expect(breakdownCalls()).toHaveLength(0);
    wrapper.unmount();
  });

  it("says there's no context yet when the server has nothing to split", async () => {
    answer(true, { data: undefined, response: { ok: true, status: 204 } });
    const wrapper = await openPopover();

    expect(popover()?.querySelector('[data-testid="context-breakdown"]')?.textContent).toContain("No context yet");
    wrapper.unmount();
  });

  it("offers Try again when it can't be loaded", async () => {
    answer(true, { data: undefined, response: { ok: false, status: 500 } });
    const wrapper = await openPopover();

    const section = popover()?.querySelector('[data-testid="context-breakdown"]');
    expect(section?.textContent).toContain("Couldn't load what fills the context.");
    expect(section?.textContent).toContain("Try again");
    wrapper.unmount();
  });

  it("shows plain figures and says so when the harness gave every part", async () => {
    answer(true, {
      data: { ...breakdown, parts: breakdown.parts.map((part) => ({ ...part, estimated: false })) },
      response: { ok: true, status: 200 },
    });
    const wrapper = await openPopover();
    seedSession({}, 1.42, "opencode2");
    await flushPromises();

    const section = popover()?.querySelector('[data-testid="context-breakdown"]');
    expect(popover()?.querySelector('[data-testid="context-part-tools"]')?.textContent).toContain("20k");
    expect(popover()?.querySelector('[data-testid="context-part-tools"]')?.textContent).not.toContain("about");
    expect(section?.textContent).toContain("Every part comes from OpenCode 2 itself.");
    wrapper.unmount();
  });

  it("opens Setup into its named rows, and calls the figures it split about", async () => {
    const rows = [
      { name: "System prompt", tokens: 2_900 },
      { name: "System tools", tokens: 8_800 },
      { name: "Skills", tokens: 2_400 },
    ];
    answer(true, {
      data: {
        ...breakdown,
        parts: breakdown.parts.map((part) => (part.key === "setup" ? { ...part, estimated: false, rows } : part)),
      },
      response: { ok: true, status: 200 },
    });
    const wrapper = await openPopover();
    seedSession();
    await flushPromises();

    const setup = popover()!.querySelector<HTMLElement>('[data-testid="context-part-setup"]')!;
    expect(setup.textContent).toContain("40k");
    expect(setup.textContent).not.toContain("about");
    expect(popover()?.querySelector('[data-testid="context-part-tools"]')?.textContent).toContain("about 20k");
    expect(popover()?.querySelector('[data-testid="context-rows-setup"]')).toBeNull();
    expect(popover()?.querySelector('[data-testid="context-breakdown-note"]')?.textContent)
      .toBe("Setup comes from Claude Code. Figures marked about are Fleet's estimate; the total is Claude Code's own.");

    setup.querySelector("button")!.click();
    await flushPromises();
    const list = popover()?.querySelector('[data-testid="context-rows-setup"]');
    expect(list?.textContent).toContain("System prompt");
    expect(list?.textContent).toContain("2.9k");
    expect(list?.querySelectorAll("li")).toHaveLength(3);

    setup.querySelector("button")!.click();
    await flushPromises();
    expect(popover()?.querySelector('[data-testid="context-rows-setup"]')).toBeNull();
    wrapper.unmount();
  });

  it("has no toggle on a part with no named rows", async () => {
    answer(true);
    const wrapper = await openPopover();

    expect(popover()?.querySelector('[data-testid="context-part-setup"] button')).toBeNull();
    wrapper.unmount();
  });

  const withItems = {
    ...breakdown,
    items: [
      { label: "read src/orders/ledger.ts", tokens: 18_000, estimated: true, count: 2, messageId: "m7", toolCallId: "call-ledger" },
      { label: "bash bun test orders", tokens: 3_100, estimated: false, count: 1, messageId: "m9", toolCallId: "call-test" },
    ],
  };

  it("lists the biggest items with their sizes, a count for repeats, and says which are about", async () => {
    answer(true, { data: withItems, response: { ok: true, status: 200 } });
    const wrapper = await openPopover();

    const items = [...popover()!.querySelectorAll('[data-testid="context-item"]')];
    expect(items).toHaveLength(2);
    expect(items[0]!.textContent).toContain("read src/orders/ledger.ts");
    expect(items[0]!.textContent).toContain("×2");
    expect(items[0]!.textContent).toContain("about 18k");
    expect(items[1]!.textContent).toContain("3.1k");
    expect(items[1]!.textContent).not.toContain("about");
    wrapper.unmount();
  });

  it("shows no list when the breakdown has no items", async () => {
    answer(true);
    const wrapper = await openPopover();

    expect(popover()?.querySelector('[data-testid="context-items"]')).toBeNull();
    wrapper.unmount();
  });

  it("picking an item closes the popover and asks this session's conversation to show its tool row", async () => {
    const showMessage = vi.fn();
    const stop = sessionCommands.contribute("test", [{ sessionId: "s1", handlers: { "show-message": showMessage } }]);
    answer(true, { data: withItems, response: { ok: true, status: 200 } });
    const wrapper = await openPopover();

    popover()!.querySelector<HTMLButtonElement>('[data-testid="context-item"]')!.click();
    await flushPromises();

    expect(showMessage).toHaveBeenCalledExactlyOnceWith({ messageId: "m7", toolCallId: "call-ledger" });
    expect(popover()).toBeNull();
    stop();
    wrapper.unmount();
  });
});
