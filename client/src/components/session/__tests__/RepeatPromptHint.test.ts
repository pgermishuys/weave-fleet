import { enableAutoUnmount, flushPromises, mount } from "@vue/test-utils";
import { createPinia, setActivePinia } from "pinia";
import { markRaw } from "vue";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import RepeatPromptHint from "@/components/session/RepeatPromptHint.vue";
import { resetRepeatHints, useRepeatPrompt } from "@/composables/use-repeat-prompt";
import { liveTarget } from "@/lib/machine-target";

const { getMock, putMock, fetchMock } = vi.hoisted(() => ({ getMock: vi.fn(), putMock: vi.fn(), fetchMock: vi.fn() }));

vi.mock("@/api/client", () => ({ api: { GET: getMock, PUT: putMock } }));
vi.mock("@/lib/api-client", () => ({ apiFetchOn: fetchMock }));

enableAutoUnmount(afterEach);

const text = "Review my changes in … for bugs, then run the tests and fix what fails";

async function showMatch(compact = false) {
  const body = JSON.stringify({ match: { sessions: 3, since: "2026-11-28", text, variables: ["src/api"] } });
  fetchMock.mockImplementation(async () => new Response(body, { status: 200, headers: { "Content-Type": "application/json" } }));
  // markRaw: mount() makes props deeply reactive, which would unwrap the composable's refs.
  const repeat = useRepeatPrompt("s3", liveTarget());
  const view = mount(RepeatPromptHint, { props: { repeat: markRaw(repeat), compact }, attachTo: document.body, global: { stubs: { teleport: false } } });
  await flushPromises();
  await repeat.checkSent("Review my changes in src/api for bugs, then run the tests and fix what fails");
  await flushPromises();
  // Says what happened if the line didn't come.
  expect(view.find("[data-testid='repeat-prompt-hint']").exists(), JSON.stringify({
    calls: fetchMock.mock.calls.map(([, path]) => path),
    hint: repeat.hint.value ?? null,
    isOn: repeat.isOn.value,
  })).toBe(true);
  return { view, repeat };
}

function savedStarters(): unknown[] {
  const call = putMock.mock.calls.filter(([, init]) => init.params.path.key === "NewSessionUserStarters").at(-1);
  return call ? JSON.parse(call[1].body.value) : [];
}

describe("RepeatPromptHint", () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    resetRepeatHints();
    getMock.mockReset().mockResolvedValue({ data: {} });
    putMock.mockReset().mockResolvedValue({});
    fetchMock.mockReset();
  });

  it("keeps the prompt as a starter from the dialog, and Undo takes it back", async () => {
    const { view } = await showMatch();
    expect(view.text()).toMatch(/Like 3 earlier prompts \(since .+\)\. Keep it\?/);

    await view.get("[data-testid='repeat-prompt-keep']").trigger("click");
    await flushPromises();
    const label = document.body.querySelector<HTMLInputElement>("[data-testid='starter-dialog-label']")!;
    const box = document.body.querySelector<HTMLTextAreaElement>("[data-testid='starter-dialog-text']")!;
    expect(label.value).toBe("Review my changes in");
    expect(box.value).toBe(text);
    expect(document.body.textContent).toContain("Check there's no secret in it.");

    label.value = "Review and test";
    label.dispatchEvent(new Event("input"));
    await flushPromises();
    document.body.querySelector<HTMLFormElement>("[data-testid='starter-dialog'] form")!.dispatchEvent(new Event("submit", { cancelable: true }));
    await flushPromises();

    expect(savedStarters()).toEqual([{ id: expect.any(String), label: "Review and test", text }]);
    expect(view.text()).toContain("Kept. \"Review and test\" is on the new-session page.");

    await view.get("[data-testid='repeat-prompt-undo']").trigger("click");
    await flushPromises();
    expect(savedStarters()).toEqual([]);
    expect(view.find("[data-testid='repeat-prompt-hint']").exists()).toBe(false);
  });

  it("goes away on ✕, and on the phone has no More menu", async () => {
    const { view } = await showMatch(true);
    expect(view.find("[data-testid='repeat-prompt-more']").exists()).toBe(false);

    await view.get("[data-testid='repeat-prompt-dismiss']").trigger("click");
    expect(view.find("[data-testid='repeat-prompt-hint']").exists()).toBe(false);
  });

  it("after Stop suggesting, says where to turn it back on", async () => {
    const { view, repeat } = await showMatch();
    await repeat.stopSuggesting();
    await flushPromises();
    expect(view.text()).toContain("Settings → General → Suggest prompts to keep brings them back.");
  });
});
