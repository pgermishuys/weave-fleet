import { flushPromises, mount } from "@vue/test-utils";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { QuestionGoneError } from "@/composables/use-question-answer";
import QuestionCard from "@/components/session/QuestionCard.vue";
import type { AccumulatedToolPart } from "@/lib/client-types";

const questions = [{
  header: "Deploy target",
  question: "Which environment should we deploy to?",
  options: [
    { label: "Staging", description: "Safe to break." },
    { label: "Production", description: "Real users." },
  ],
}];

// Each test asks its own question (a fresh call id), as drafts are kept per ask.
let nextCall = 0;
let currentCall = "call-0";
beforeEach(() => { currentCall = `call-${++nextCall}`; });

function part(state: Record<string, unknown>): AccumulatedToolPart {
  return { partId: "p1", type: "tool", tool: "question", callId: currentCall, state };
}

function mountCard(state: Record<string, unknown>, onSubmit = vi.fn(async () => {}), onDismiss = vi.fn(async () => {})) {
  const wrapper = mount(QuestionCard, {
    props: { part: part(state), sessionId: "s1", onSubmit, onDismiss },
    attachTo: document.body,
  });
  return { wrapper, onSubmit, onDismiss };
}

describe("QuestionCard", () => {
  it("shows a question built from coloured shell output as words, without the codes", () => {
    const esc = String.fromCharCode(27);
    const { wrapper, onSubmit } = mountCard({
      status: "running",
      input: {
        questions: [{
          header: `${esc}[1mBuild${esc}[0m`,
          question: `${esc}[31mTests failed${esc}[0m: retry?`,
          options: [{ label: `${esc}[32mRetry${esc}[0m`, description: `${esc}[2mRuns again${esc}[0m` }],
        }],
      },
    });
    expect(wrapper.text()).toContain("Tests failed: retry?");
    expect(wrapper.text()).toContain("Runs again");
    expect(wrapper.text()).not.toContain("[31m");
    expect(wrapper.text()).not.toContain("[0m");
    expect(wrapper.text()).not.toContain(esc);
    expect(onSubmit).not.toHaveBeenCalled();
    wrapper.unmount();
  });

  it("takes keyboard focus on its first option, and the arrow keys move between options", async () => {
    const { wrapper } = mountCard({ status: "running", input: { questions } });
    expect(document.activeElement).toBe(wrapper.get("[data-testid='question-pill-Staging']").element);

    await wrapper.get("[data-testid='question-pill-Staging']").trigger("keydown", { key: "ArrowDown" });
    expect(document.activeElement).toBe(wrapper.get("[data-testid='question-pill-Production']").element);
    await wrapper.get("[data-testid='question-pill-Production']").trigger("click");
    expect(wrapper.get("[data-testid='question-pill-Production']").attributes("aria-checked")).toBe("true");
    wrapper.unmount();
  });

  it("leaves focus alone while the user types in the composer", () => {
    const box = document.createElement("textarea");
    document.body.append(box);
    box.value = "half a sentence";
    box.focus();
    const { wrapper } = mountCard({ status: "running", input: { questions } });
    expect(document.activeElement).toBe(box);
    wrapper.unmount();
    box.remove();
  });

  it("asks for an answer and marks itself as needing you", () => {
    const { wrapper } = mountCard({ status: "running", input: { questions } });
    const card = wrapper.get("[data-testid='question-card-active']");

    expect(card.text()).toContain("Which environment should we deploy to?");
    expect(card.text()).toContain("Needs you");
    expect(card.text()).toContain("Safe to break.");
    expect(wrapper.get("[data-testid='question-submit-button']").attributes("disabled")).toBeDefined();
  });

  it("sends the picked choice", async () => {
    const { wrapper, onSubmit } = mountCard({ status: "running", input: { questions } });

    await wrapper.get("[data-testid='question-pill-Staging']").trigger("click");
    expect(wrapper.get("[data-testid='question-pill-Staging']").attributes("aria-checked")).toBe("true");
    await wrapper.get("[data-testid='question-submit-button']").trigger("click");

    expect(onSubmit).toHaveBeenCalledWith([["Staging"]]);
  });

  it("lets a multi-select question be sent with nothing ticked, as an answer of none, while a single choice still needs one", async () => {
    const multi = [{ ...questions[0]!, multiple: true }];
    const { wrapper, onSubmit } = mountCard({ status: "running", input: { questions: multi } });
    const send = wrapper.get("[data-testid='question-submit-button']");

    expect(send.attributes("disabled")).toBeUndefined();
    expect(send.text()).toBe("Send none");
    await send.trigger("click");
    expect(onSubmit).toHaveBeenCalledWith([[]]);

    const single = mountCard({ status: "running", input: { questions } });
    expect(single.wrapper.get("[data-testid='question-submit-button']").attributes("disabled")).toBeDefined();
    single.wrapper.unmount();
    wrapper.unmount();
  });

  it("calls the button Send answer once a multi-select has something ticked", async () => {
    const { wrapper } = mountCard({ status: "running", input: { questions: [{ ...questions[0]!, multiple: true }] } });
    await wrapper.get("[data-testid='question-pill-Staging']").trigger("click");
    expect(wrapper.get("[data-testid='question-submit-button']").text()).toBe("Send answer");
    wrapper.unmount();
  });

  it("picks a choice by its number key and sends on Enter", async () => {
    const { wrapper, onSubmit } = mountCard({ status: "running", input: { questions } });
    const card = wrapper.get("[data-testid='question-card-active']");

    await card.trigger("keydown", { key: "2" });
    await card.trigger("keydown", { key: "Enter" });

    expect(onSubmit).toHaveBeenCalledWith([["Production"]]);
  });

  it("sends typed text instead of a choice", async () => {
    const { wrapper, onSubmit } = mountCard({ status: "running", input: { questions } });

    await wrapper.get("[data-testid='question-pill-Staging']").trigger("click");
    const other = wrapper.get<HTMLInputElement>(".qcard__other-input");
    await other.setValue("Both, staging first");
    await other.trigger("input");
    await wrapper.get("[data-testid='question-submit-button']").trigger("click");

    expect(onSubmit).toHaveBeenCalledWith([["Both, staging first"]]);
  });

  it("skips", async () => {
    const { wrapper, onDismiss } = mountCard({ status: "running", input: { questions } });

    await wrapper.get("[data-testid='question-dismiss-button']").trigger("click");

    expect(onDismiss).toHaveBeenCalled();
  });

  it("shrinks to a row with the question and its answer once answered", () => {
    const { wrapper } = mountCard({ status: "completed", input: { questions }, metadata: { answers: [["Staging"]] } });
    const row = wrapper.get("[data-testid='question-card-answered']");

    expect(row.text()).toContain("Asked");
    expect(row.text()).toContain("Which environment should we deploy to?");
    expect(row.text()).toContain("Staging");
    expect(wrapper.find("[data-testid='question-card-active']").exists()).toBe(false);
  });

  it("says when a question was skipped", () => {
    const { wrapper } = mountCard({ status: "error", input: { questions } });

    expect(wrapper.get("[data-testid='question-card-dismissed']").text()).toContain("Skipped");
  });

  it("says the agent isn't waiting and lets the user dismiss the leftover card here, sending nothing", async () => {
    const onSubmit = vi.fn(async () => { throw new QuestionGoneError(); });
    const { wrapper, onDismiss } = mountCard({ status: "running", input: { questions } }, onSubmit);

    await wrapper.get("[data-testid='question-pill-Staging']").trigger("click");
    await wrapper.get("[data-testid='question-submit-button']").trigger("click");
    await flushPromises();

    expect(wrapper.get("[role='alert']").text()).toContain("The agent isn't waiting for this question any more");
    expect(wrapper.get("[data-testid='question-dismiss-button']").text()).toBe("Dismiss");

    await wrapper.get("[data-testid='question-dismiss-button']").trigger("click");

    expect(onDismiss).not.toHaveBeenCalled();
    expect(wrapper.find("[data-testid='question-card-active']").exists()).toBe(false);
  });
});

describe("QuestionCard line breaks", () => {
  it("keeps the line breaks agents put in the question and option descriptions", async () => {
    const { readFileSync } = await import("node:fs");
    const source = readFileSync("src/components/session/QuestionCard.vue", "utf8");
    for (const selector of [".qcard__text", ".qcard__choice-desc"]) {
      const rule = source.match(new RegExp(`^\\${selector} \\{([^}]*)\\}`, "m"))?.[1] ?? "";
      expect(rule, selector).toMatch(/white-space:\s*pre-line/);
    }
  });
});

describe("QuestionCard focus with an empty composer", () => {
  it("still takes focus from an empty composer that autofocused", () => {
    const box = document.createElement("textarea");
    document.body.append(box);
    box.focus();
    const { wrapper } = mountCard({ status: "running", input: { questions } });
    expect(document.activeElement).toBe(wrapper.get("[data-testid='question-pill-Staging']").element);
    wrapper.unmount();
    box.remove();
  });

  describe("a draft survives leaving the session and coming back", () => {
    const two = [
      { header: "Deploy target", question: "Which environment?", options: [{ label: "Staging" }, { label: "Production" }] },
      { header: "Region", question: "Which region?", multiple: true, options: [{ label: "eu" }, { label: "us" }] },
    ];

    it("keeps what you picked and typed, per session and question", async () => {
      const first = mountCard({ status: "running", input: { questions: two } });
      await first.wrapper.get("[data-testid='question-pill-Production']").trigger("click");
      await first.wrapper.get("[data-testid='question-pill-us']").trigger("click");
      const typed = first.wrapper.findAll(".qcard__other-input")[1]!;
      await typed.setValue("ap-south");
      first.wrapper.unmount(); // the conversation unmounts when another session opens

      const back = mountCard({ status: "running", input: { questions: two } });
      expect(back.wrapper.get("[data-testid='question-pill-Production']").attributes("aria-checked")).toBe("true");
      expect(back.wrapper.get("[data-testid='question-pill-us']").attributes("aria-checked")).toBe("true");
      expect((back.wrapper.findAll(".qcard__other-input")[1]!.element as HTMLInputElement).value).toBe("ap-south");
      await back.wrapper.get("[data-testid='question-dismiss-button']").trigger("click"); // a skipped ask drops its draft
      await flushPromises();
      back.wrapper.unmount();
    });

    it("doesn't carry a draft to another session's question, nor after the answer is sent", async () => {
      const a = mountCard({ status: "running", input: { questions: two } });
      await a.wrapper.get("[data-testid='question-pill-Staging']").trigger("click");
      a.wrapper.unmount();
      const other = mount(QuestionCard, {
        props: { part: part({ status: "running", input: { questions: two } }), sessionId: "s2", onSubmit: vi.fn(async () => {}), onDismiss: vi.fn(async () => {}) },
        attachTo: document.body,
      });
      expect(other.get("[data-testid='question-pill-Staging']").attributes("aria-checked")).toBe("false");
      other.unmount();

      const again = mountCard({ status: "running", input: { questions: two } });
      expect(again.wrapper.get("[data-testid='question-pill-Staging']").attributes("aria-checked")).toBe("true");
      await again.wrapper.get("[data-testid='question-submit-button']").trigger("click");
      await flushPromises();
      again.wrapper.unmount();
      const after = mountCard({ status: "running", input: { questions: two } });
      expect(after.wrapper.get("[data-testid='question-pill-Staging']").attributes("aria-checked")).toBe("false");
      after.wrapper.unmount();
    });
  });
});
