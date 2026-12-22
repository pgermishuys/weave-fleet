import { describe, expect, test } from "bun:test";
import { whileConnected } from "./reach-core";

function app(connected: boolean) {
  const listeners = new Set<() => void>();
  const state = { connected };
  return {
    state,
    listeners,
    connected: () => state.connected,
    subscribe: (listener: () => void) => {
      listeners.add(listener);
      return () => void listeners.delete(listener);
    },
    change(connected: boolean) {
      state.connected = connected;
      for (const listener of [...listeners]) listener();
    },
  };
}

describe("whileConnected", () => {
  test("is aborted at once when the machine isn't connected", () => {
    const a = app(false);
    const { signal } = whileConnected(a.connected, a.subscribe);
    expect(signal.aborted).toBe(true);
    expect(a.listeners.size).toBe(0);
  });

  test("is aborted when the connection goes, and stops listening", () => {
    const a = app(true);
    const { signal } = whileConnected(a.connected, a.subscribe);
    a.change(true);
    expect(signal.aborted).toBe(false);

    a.change(false);
    expect(signal.aborted).toBe(true);
    expect(a.listeners.size).toBe(0);
  });

  test("done stops listening: a later drop doesn't abort a send that's over", () => {
    const a = app(true);
    const { signal, done } = whileConnected(a.connected, a.subscribe);
    done();
    a.change(false);
    expect(signal.aborted).toBe(false);
    expect(a.listeners.size).toBe(0);
  });
});
