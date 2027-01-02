import { describe, expect, test } from "bun:test";
import {
  BUFFER_TEXT_SCRIPT, joinChunks, phoneTerminalTheme, readControl, readPageMessage, shouldReconnect, terminalPage, terminalSocketUrl, toBase64, utf8, withControl,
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
  expect(readPageMessage('{"type":"selecting","on":true}')).toEqual({ type: "selecting", on: true });
  expect(readPageMessage('{"type":"selecting"}')).toBeNull();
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

describe("bufferText (the page's text for selecting)", () => {
  // The page's own function, run against a buffer shaped like xterm's: each row padded to the terminal's width.
  const bufferText = new Function(`${BUFFER_TEXT_SCRIPT}; return bufferText;`)() as (buffer: unknown) => { text: string; top: number; at: number; rows: number };
  function buffer(rows: (string | [string, "wrapped"])[], viewportY = 0, cols = 10) {
    const lines = rows.map((row) => {
      const [text, wrapped] = typeof row === "string" ? [row, false] : [row[0], true];
      const cells = text.padEnd(cols);
      return { isWrapped: wrapped, translateToString: (trimRight?: boolean) => (trimRight ? cells.replace(/\s+$/, "") : cells) };
    });
    return { length: lines.length, viewportY, getLine: (i: number) => lines[i] };
  }

  test("one line per row, the padding trimmed, blank rows at the end dropped", () => {
    expect(bufferText(buffer(["$ ls", "a  b", "$", "", ""]))).toEqual({ text: "$ ls\na  b\n$", top: 0, at: 0, rows: 0 });
  });

  test("a row xterm wrapped joins the one before it, keeping the spaces at the wrap", () => {
    expect(bufferText(buffer(["$ echo one", [" two", "wrapped"], "one two"])).text).toBe("$ echo one two\none two");
    expect(bufferText(buffer(["$ echo abc", ["defghij   ", "wrapped"], ["x", "wrapped"]])).text).toBe("$ echo abcdefghij   x");
  });

  test("where the view's top row is: the text's line, the character it starts at, and the rows into it", () => {
    const rows = ["1", "22", ["2b", "wrapped"], "333", "4", "5"] as (string | [string, "wrapped"])[];
    // Row 3 ("333") is line 2 and starts after "1\n" and "22        2b\n".
    expect(bufferText(buffer(rows, 3))).toMatchObject({ top: 2, at: 2 + 13, rows: 0 });
    // Row 2 is the second row of line 1.
    expect(bufferText(buffer(rows, 2))).toMatchObject({ top: 1, at: 2, rows: 1 });
    const { text, at } = bufferText(buffer(rows, 3));
    expect(text.slice(at, at + 3)).toBe("333");
  });

  test("blank rows in the view are kept, so the view's top line is still there", () => {
    expect(bufferText(buffer(["a", "", "", ""], 2))).toMatchObject({ text: "a\n\n", top: 2, at: 3 });
  });

  test("an empty terminal gives no text", () => {
    expect(bufferText(buffer(["", ""]))).toEqual({ text: "", top: 0, at: 0, rows: 0 });
  });
});

test("the page carries the selectable text block and the script that fills it", () => {
  const theme = phoneTerminalTheme({ panel: "#141418", text: "#e8e8ec", accent: "#6365f1", accentDim: "rgba(99,102,241,0.15)", error: "#ef4444", running: "#22c55e", waiting: "#f59e0b", complete: "#3b82f6", queued: "#8b5cf6" });
  const page = terminalPage({ xterm: "", fitAddon: "", css: "", theme, background: "#141418", fontSize: 12 });
  expect(page).toContain('<pre id="sel"></pre>');
  expect(page).toMatch(/#sel\{[^}]*user-select:text/);
  expect(page).toContain("function bufferText(buffer)");
  expect(page).toContain('m.type === "select"');
  // The script parses: a slip in the string's escapes would leave the page without a terminal.
  const script = page.split("<script>").pop()!.split("</script>")[0];
  expect(() => new Function(script)).not.toThrow();
});
