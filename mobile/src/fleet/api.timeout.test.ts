import { afterEach, describe, expect, test } from "bun:test";
import { FleetError, fetchWithin, machineApi } from "./api";

const realFetch = globalThis.fetch;
afterEach(() => { globalThis.fetch = realFetch; });

/** A machine that never answers: the request hangs until it's called off. */
function silentMachine() {
  let calls = 0;
  globalThis.fetch = ((_url: string, init?: RequestInit) => {
    calls++;
    return new Promise((_resolve, reject) => init?.signal?.addEventListener("abort", () => reject(new Error("aborted"))));
  }) as typeof fetch;
  return { calls: () => calls };
}

describe("calls to a machine that doesn't answer", () => {
  test("fetchWithin gives up after its timeout", async () => {
    silentMachine();
    const started = Date.now();
    await expect(fetchWithin("http://m/api/x", {}, 30)).rejects.toThrow();
    expect(Date.now() - started).toBeLessThan(1000);
  });

  test("fetchWithin is called off by the caller's signal, and by a signal already aborted without a call", async () => {
    const machine = silentMachine();
    const controller = new AbortController();
    const pending = fetchWithin("http://m/api/x", { signal: controller.signal }, 0);
    controller.abort();
    await expect(pending).rejects.toThrow();
    const before = machine.calls();
    await expect(fetchWithin("http://m/api/x", { signal: controller.signal }, 0)).rejects.toThrow();
    expect(machine.calls()).toBe(before);
  });

  test("a call called off is \"Fleet didn't answer.\" (status 0), which the queues read as unreachable", async () => {
    silentMachine();
    const controller = new AbortController();
    const pending = machineApi({ baseUrl: "http://m", token: "k" }).createProject("Test", undefined, controller.signal);
    controller.abort();
    const error = await pending.catch((e: unknown) => e);
    expect(error).toBeInstanceOf(FleetError);
    expect((error as FleetError).status).toBe(0);
  });

  test("ping is false when the machine doesn't answer, true for any answer", async () => {
    globalThis.fetch = (async () => { throw new Error("no route"); }) as unknown as typeof fetch;
    expect(await machineApi({ baseUrl: "http://m", token: "k" }).ping()).toBe(false);
    globalThis.fetch = (async () => new Response("nope", { status: 404 })) as unknown as typeof fetch;
    expect(await machineApi({ baseUrl: "http://m", token: "k" }).ping()).toBe(true);
  });
});
