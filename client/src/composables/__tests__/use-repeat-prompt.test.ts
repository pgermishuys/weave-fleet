import { flushPromises } from "@vue/test-utils";
import { createPinia, setActivePinia } from "pinia";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { resetRepeatHints, useRepeatPrompt } from "@/composables/use-repeat-prompt";
import { liveTarget } from "@/lib/machine-target";

const { getMock, putMock, fetchMock } = vi.hoisted(() => ({ getMock: vi.fn(), putMock: vi.fn(), fetchMock: vi.fn() }));

vi.mock("@/api/client", () => ({ api: { GET: getMock, PUT: putMock } }));
vi.mock("@/lib/api-client", () => ({ apiFetchOn: fetchMock }));

const match = { sessions: 2, since: "2026-11-28", text: "Review my changes for bugs, then run the tests and fix what fails", variables: [] };

function answer(body: unknown) {
  return new Response(JSON.stringify(body), { status: 200, headers: { "Content-Type": "application/json" } });
}

describe("useRepeatPrompt", () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    resetRepeatHints();
    getMock.mockReset().mockResolvedValue({ data: {} });
    putMock.mockReset().mockResolvedValue({});
    fetchMock.mockReset();
  });

  it("asks after a send and shows the line when the machine finds a match", async () => {
    fetchMock.mockResolvedValue(answer({ match }));
    const repeat = useRepeatPrompt("s3", liveTarget());

    await repeat.checkSent(match.text);

    const [, path, init] = fetchMock.mock.calls[0];
    expect(path).toBe("/api/prompts/repeats/check");
    expect(JSON.parse(init.body)).toEqual({ sessionId: "s3", text: match.text });
    expect(repeat.hint.value).toEqual({ kind: "match", prompt: match.text, match });
  });

  it("asks nothing for a slash command, an empty send or when it's switched off", async () => {
    const repeat = useRepeatPrompt("s3", liveTarget());
    await repeat.checkSent("/review my changes");
    await repeat.checkSent("   ");
    getMock.mockResolvedValue({ data: { RepeatPromptHints: "false" } });
    setActivePinia(createPinia());
    const off = useRepeatPrompt("s3", liveTarget());
    await flushPromises();
    await off.checkSent(match.text);

    expect(fetchMock).not.toHaveBeenCalled();
  });

  it("drops an answer to an older send, and the next send clears the line", async () => {
    let release: (r: Response) => void = () => {};
    fetchMock.mockReturnValueOnce(new Promise<Response>((resolve) => { release = resolve; }));
    fetchMock.mockResolvedValueOnce(answer({ match: null }));
    const repeat = useRepeatPrompt("s3", liveTarget());

    const first = repeat.checkSent(match.text);
    await repeat.checkSent("Something else entirely that is long enough to count as a prompt");
    release(answer({ match }));
    await first;

    expect(repeat.hint.value).toBeUndefined();
  });

  it("Not this one sends the prompt to be muted, and Stop suggesting turns the switch off", async () => {
    fetchMock.mockResolvedValue(answer({ match }));
    const repeat = useRepeatPrompt("s3", liveTarget());
    await repeat.checkSent(match.text);

    await repeat.muteThis();
    expect(fetchMock.mock.calls[1][1]).toBe("/api/prompts/repeats/mute");
    expect(repeat.hint.value).toBeUndefined();

    await repeat.checkSent(match.text);
    await repeat.stopSuggesting();
    expect(repeat.hint.value).toEqual({ kind: "stopped" });
    expect(putMock).toHaveBeenCalledWith("/api/preferences/{key}", { params: { path: { key: "RepeatPromptHints" } }, body: { value: "false" } });
  });
});
