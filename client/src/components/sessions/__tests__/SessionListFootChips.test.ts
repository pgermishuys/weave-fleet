import { flushPromises, mount } from "@vue/test-utils";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import SessionListFootChips from "@/components/sessions/SessionListFootChips.vue";
import UsageLimitsPopover from "@/components/layout/UsageLimitsPopover.vue";
import { USAGE_LIMITS_CHIP_PREFERENCE_KEY } from "@/lib/usage-providers";
import { usePreferencesStore } from "@/stores/preferences";

// The running-work counter asks Fleet what runs; nothing does here (RunningWorkCounter.test.ts covers it).
vi.mock("@/api/client", () => ({ api: { GET: vi.fn(async () => ({ data: [], response: { ok: true, status: 200 } })) } }));
vi.mock("@tanstack/vue-router", () => ({ useRouter: () => ({ navigate: vi.fn() }), useLocation: () => ({ value: "/" }) }));

describe("the session list's footer chips", () => {
  beforeEach(() => {
    vi.stubGlobal("fetch", vi.fn(async () => new Response("{}", { status: 404 })));
  });
  afterEach(() => vi.unstubAllGlobals());

  it("shows the usage chip unless the Settings switch hides it", async () => {
    const preferences = usePreferencesStore();
    const wrapper = mount(SessionListFootChips);
    await flushPromises();
    expect(wrapper.findComponent(UsageLimitsPopover).exists()).toBe(true);

    preferences.preferences = { [USAGE_LIMITS_CHIP_PREFERENCE_KEY]: "false" };
    await wrapper.vm.$nextTick();
    expect(wrapper.findComponent(UsageLimitsPopover).exists()).toBe(false);
  });
});
