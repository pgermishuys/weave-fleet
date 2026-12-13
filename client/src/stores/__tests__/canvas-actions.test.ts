import { beforeEach, describe, expect, it, vi } from "vitest";
import { createPinia, setActivePinia } from "pinia";
import { BROWSER_ACTIONS } from "@/components/canvas/__tests__/canvas-actions-fixture";
import { useCanvasActionsStore } from "@/stores/canvas-actions";
import type { MachineTarget } from "@/lib/machine-target";

const { apiFetchMock } = vi.hoisted(() => ({ apiFetchMock: vi.fn() }));
vi.mock("@/lib/api-client", () => ({ apiFetchOn: (_machine: unknown, ...args: unknown[]) => apiFetchMock(...args) }));

const here = { key: "here", connection: null } as unknown as MachineTarget;
const there = { key: "there", connection: { name: "there" } } as unknown as MachineTarget;

function answer(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json" } });
}

describe("canvas actions store", () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    apiFetchMock.mockReset();
  });

  it("has nothing until the machine's declarations load, then each kind's actions in the order declared", async () => {
    apiFetchMock.mockResolvedValue(answer(BROWSER_ACTIONS));
    const store = useCanvasActionsStore();
    expect(store.actionsFor(here, "browser")).toEqual([]);

    await store.load(here);

    expect(store.actionsFor(here, "browser").map((action) => action.name)).toEqual(["start", "restart", "stop", "output"]);
    expect(store.actionsFor(here, "page")).toEqual([]);
  });

  it("asks each machine once, and keeps machines apart", async () => {
    apiFetchMock.mockResolvedValue(answer(BROWSER_ACTIONS));
    const store = useCanvasActionsStore();

    await Promise.all([store.load(here), store.load(here)]);
    await store.load(here);
    expect(apiFetchMock).toHaveBeenCalledTimes(1);

    expect(store.actionsFor(there, "browser")).toEqual([]);
    await store.load(there);
    expect(apiFetchMock).toHaveBeenCalledTimes(2);
  });

  it("stays empty after a failure and asks again the next time", async () => {
    apiFetchMock.mockResolvedValueOnce(answer({ error: "no" }, 500)).mockResolvedValueOnce(answer(BROWSER_ACTIONS));
    const store = useCanvasActionsStore();

    await store.load(here);
    expect(store.actionsFor(here, "browser")).toEqual([]);
    await store.load(here);
    expect(store.actionsFor(here, "browser")).toHaveLength(4);
  });
});
