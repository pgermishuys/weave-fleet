import { describe, expect, test } from "bun:test";
import {
  joinChunks, phoneTerminalTheme, readControl, readPageMessage, shouldReconnect, terminalPage, terminalSocketUrl, toBase64, utf8, withControl,
} from "./terminal-core";

describe("terminalSocketUrl", () => {
  test("swaps http for ws and carries the size", () => {
    expect(terminalSocketUrl("http://100.64.0.2:6262/", "s 1", "t1", { cols: 52.4, rows: 30 }))
      .toBe("ws://100.64.0.2:6262/api/sessions/s%201/terminals/t1/socket?cols=52&rows=30");
    expect(terminalSocketUrl("https://box.tail.ts.net", "s", "t", { cols: 0, rows: 0 })).toBe("wss://box.tail.ts.net/api/sessions/s/terminals/t/socket?cols=2&rows=1");
  });
});

test("readControl reads the socket's text frames", () => {
  expect(readControl('{"type":"ready"}')).toEqual({ type: "ready" });
  expect(readControl('{"type":"exit","exitCode":0}')).toEqual({ type: "exit", exitCode: 0 });
  expect(readControl('{"type":"exit","exitCode":null}')).toEqual({ type: "exit", exitCode: null });
  expect(readControl("nope")).toBeNull();
});

test("shouldReconnect: not after the shell ended or a normal close", () => {
  expect(shouldReconnect(4001, false)).toBe(true);
  expect(shouldReconnect(1001, false)).toBe(true);
  expect(shouldReconnect(1006, false)).toBe(true);
  expect(shouldReconnect(1000, false)).toBe(false);
  expect(shouldReconnect(1006, true)).toBe(false);
});

test("withControl makes a terminal's control characters", () => {
  expect(withControl("c")).toBe("\x03");
  expect(withControl("C")).toBe("\x03");
  expect(withControl("[")).toBe("\x1b");
  expect(withControl(" ")).toBe("\x00");
  expect(withControl("?")).toBe("\x7f");
  expect(withControl("1")).toBe("1");
  expect(withControl("ab")).toBe("ab");
});

test("utf8 and toBase64 agree with the platform's", () => {
  for (const text of ["", "a", "ab", "abc", "ls -la\r", "café ✓ 🚀"]) {
    const bytes = utf8(text);
    expect([...bytes]).toEqual([...new TextEncoder().encode(text)]);
  }
  expect(["", "a", "ab", "abc", "café ✓"].map((t) => toBase64(utf8(t)))).toEqual(["", "YQ==", "YWI=", "YWJj", "Y2Fmw6kg4pyT"]);
});

test("joinChunks joins in order", () => {
  expect([...joinChunks([Uint8Array.from([1, 2]), Uint8Array.from([3])])]).toEqual([1, 2, 3]);
});

test("readPageMessage keeps only the page's messages", () => {
  expect(readPageMessage('{"type":"ready","cols":50,"rows":20}')).toEqual({ type: "ready", cols: 50, rows: 20 });
  expect(readPageMessage('{"type":"input","data":"x"}')).toEqual({ type: "input", data: "x" });
  expect(readPageMessage('{"type":"input"}')).toBeNull();
  expect(readPageMessage("{")).toBeNull();
});

test("the page inlines the scripts safely and uses the theme", () => {
  const theme = phoneTerminalTheme({ panel: "#141418", text: "#e8e8ec", accent: "#6365f1", accentDim: "rgba(99,102,241,0.15)", error: "#ef4444", running: "#22c55e", waiting: "#f59e0b", complete: "#3b82f6", queued: "#8b5cf6" });
  expect(theme.foreground).toBe("#e8e8ec");
  expect(theme.green).toBe("#22c55e");
  const page = terminalPage({ xterm: 'var a="</script>";', fitAddon: "", css: ".x{}", theme, background: "#141418", fontSize: 12 });
  expect(page).not.toContain('"</script>"');
  expect(page).toContain("<\\/script>");
  expect(page).toContain('"fontSize":12');
});
