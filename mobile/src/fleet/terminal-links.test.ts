// The terminal's links: the finder the WebView page runs (LINK_SCRIPT, run here as the same text), the page's wiring
// to xterm (with a stand-in Terminal), and where the app sends what the page asks for.
import { describe, expect, test } from "bun:test";
import { LINK_SCRIPT, linkToOpen, pageNavigation, phoneTerminalTheme, readPageMessage, terminalPage } from "./terminal-core";

type Row = { text: string; cells: [number, number][]; wrapped: boolean };
type Found = { url: string; start: { x: number; y: number }; end: { x: number; y: number } };
const fleetLinks = new Function(`${LINK_SCRIPT}; return fleetLinks;`)() as (row: (i: number) => Row | null, count: number, cols: number, y: number) => Found[];

/** A screen of `cols` columns: each string a row, padded to the width; "↵" in front marks a row xterm wrapped onto. */
function screen(cols: number, lines: string[]) {
  const rows: Row[] = lines.map((line) => {
    const wrapped = line.startsWith("↵");
    const text = (wrapped ? line.slice(1) : line).padEnd(cols, " ");
    if (text.length > cols) throw new Error(`row longer than ${cols}: ${text}`);
    return { text, cells: [...text].map((_, x) => [x, 1] as [number, number]), wrapped };
  });
  return (y: number) => fleetLinks((i) => rows[i] ?? null, rows.length, cols, y);
}

/** Splits text into rows of `cols`, the way a program breaks a long line itself (no wrapped flag). */
function broken(text: string, cols: number, indent = "") {
  const out: string[] = [];
  const width = cols - indent.length;
  for (let i = 0; i < text.length; i += width) out.push(indent + text.slice(i, i + width));
  return out;
}

const SIGN_IN = "https://claude.ai/oauth/authorize?code=true&client_id=9d1c250a-e61b-44d9-88ed-5944d1962f5e&response_type=code&redirect_uri=https%3A%2F%2Fconsole.anthropic.com%2Foauth%2Fcode%2Fcallback&scope=org%3Acreate_api_key+user%3Aprofile&state=abc123";

describe("fleetLinks", () => {
  test("finds an address on one row, with the cells it covers", () => {
    const at = screen(40, ["see https://example.com/a for more"]);
    expect(at(0)).toEqual([{ url: "https://example.com/a", start: { x: 4, y: 0 }, end: { x: 24, y: 0 } }]);
  });

  test("leaves the sentence's punctuation off, and a ) the address didn't open", () => {
    const at = screen(100, ["Go to https://example.com/x. (or https://example.com/y) or https://en.wikipedia.org/wiki/A_(b),"]);
    expect(at(0).map((l) => l.url)).toEqual(["https://example.com/x", "https://example.com/y", "https://en.wikipedia.org/wiki/A_(b)"]);
  });

  test("a row with no address has no links, and one past the buffer none either", () => {
    const at = screen(30, ["$ ls", "file.txt"]);
    expect(at(0)).toEqual([]);
    expect(at(5)).toEqual([]);
  });

  test("an address xterm wrapped over several rows is one link, from any of its rows", () => {
    const cols = 40;
    const text = `Open ${SIGN_IN} to sign in`;
    const lines = [];
    for (let i = 0; i < text.length; i += cols) lines.push((i ? "↵" : "") + text.slice(i, i + cols));
    const at = screen(cols, ["$ claude", ...lines, "$ "]);
    for (let y = 1; y <= lines.length; y++) {
      const links = at(y);
      expect(links.length).toBe(1);
      expect(links[0].url).toBe(SIGN_IN);
      expect(links[0].start).toEqual({ x: 5, y: 1 });
    }
    const end = 5 + SIGN_IN.length - 1;
    expect(at(1)[0].end).toEqual({ x: end % cols, y: 1 + Math.floor(end / cols) });
    expect(at(0)).toEqual([]);
    expect(at(lines.length + 1)).toEqual([]);
  });

  test("an address a program broke itself at the terminal's edge is one link", () => {
    const cols = 50;
    const lines = broken(SIGN_IN, cols);
    const at = screen(cols, ["Browser didn't open? Use the url below to sign in:", "", ...lines, "", "Paste code here if prompted >"]);
    for (let y = 2; y < 2 + lines.length; y++) expect(at(y).map((l) => l.url)).toEqual([SIGN_IN]);
    expect(at(2 + lines.length)).toEqual([]);
  });

  test("…and so is one broken under an indent", () => {
    const cols = 50;
    const lines = broken(SIGN_IN, cols, "   ");
    const at = screen(cols, lines);
    const links = at(lines.length - 1);
    expect(links.map((l) => l.url)).toEqual([SIGN_IN]);
    expect(links[0].start).toEqual({ x: 3, y: 0 });
  });

  test("an address that stops short of the edge doesn't take the next row", () => {
    const at = screen(40, ["https://example.com/a", "next"]);
    expect(at(0).map((l) => l.url)).toEqual(["https://example.com/a"]);
    expect(at(1)).toEqual([]);
  });

  test("a word at the edge that isn't an address doesn't join the next row", () => {
    const at = screen(20, ["see the docs: abcdef", "https://example.com"]);
    expect(at(1)).toEqual([{ url: "https://example.com", start: { x: 0, y: 1 }, end: { x: 18, y: 1 } }]);
  });

  test("a wrapped row that ended in a space keeps the words apart", () => {
    const at = screen(20, ["go https://ex.com/a ", "↵next thing"]);
    expect(at(0).map((l) => l.url)).toEqual(["https://ex.com/a"]);
    expect(at(1)).toEqual([]);
  });

  test("wide characters before an address put it on the right cells", () => {
    // "日本" takes four cells; the cells say so.
    const row: Row = { text: "日本 https://x.io".padEnd(20, " "), cells: [], wrapped: false };
    let x = 0;
    for (const ch of row.text) { row.cells.push([x, ch === "日" || ch === "本" ? 2 : 1]); x += ch === "日" || ch === "本" ? 2 : 1; }
    const links = fleetLinks((i) => (i === 0 ? row : null), 1, 22, 0);
    expect(links).toEqual([{ url: "https://x.io", start: { x: 5, y: 0 }, end: { x: 16, y: 0 } }]);
  });
});

describe("where a link goes", () => {
  test("only web addresses open in the phone's browser", () => {
    expect(linkToOpen(SIGN_IN)).toBe(SIGN_IN);
    expect(linkToOpen("HTTP://example.com")).toBe("HTTP://example.com");
    expect(linkToOpen("javascript:alert(1)")).toBeNull();
    expect(linkToOpen("file:///etc/passwd")).toBeNull();
    expect(linkToOpen("https://")).toBeNull();
  });

  test("the WebView loads only its own page", () => {
    expect(pageNavigation("about:blank")).toBe("load");
    expect(pageNavigation("data:text/html,x")).toBe("load");
    expect(pageNavigation("https://example.com")).toBe("browser");
    expect(pageNavigation("intent://x#Intent;end")).toBe("block");
  });

  test("the page's link message", () => {
    expect(readPageMessage('{"type":"link","url":"https://a.b"}')).toEqual({ type: "link", url: "https://a.b" });
    expect(readPageMessage('{"type":"link"}')).toBeNull();
  });
});

describe("the page", () => {
  const theme = phoneTerminalTheme({ panel: "#141418", text: "#e8e8ec", accent: "#6365f1", accentDim: "#222", error: "#ef4444", running: "#22c55e", waiting: "#f59e0b", complete: "#3b82f6", queued: "#8b5cf6" });

  /** Runs the page's scripts against a stand-in xterm whose buffer holds `lines`, and hands back what it set up. */
  function boot(lines: { text: string; wrapped?: boolean }[], cols: number) {
    const html = terminalPage({ xterm: "/*xterm*/", fitAddon: "/*fit*/", css: "", theme, background: "#000", fontSize: 12 });
    const scripts = [...html.matchAll(/<script>([\s\S]*?)<\/script>/g)].map((m) => m[1]);
    const posted: unknown[] = [];
    const made: { options: Record<string, unknown>; providers: { provideLinks: (y: number, done: (links?: unknown[]) => void) => void }[] } = { options: {}, providers: [] };
    class Terminal {
      cols = cols; rows = 10; modes = { applicationCursorKeysMode: false }; textarea = null;
      buffer = {
        active: {
          length: lines.length,
          getLine: (y: number) => {
            const line = lines[y];
            if (!line) return undefined;
            const text = line.text.padEnd(cols, " ");
            return {
              isWrapped: !!line.wrapped, length: cols,
              getCell: (x: number) => ({ getWidth: () => 1, getChars: () => (text[x] === " " ? "" : text[x]) }),
            };
          },
        },
      };
      constructor(options: Record<string, unknown>) { made.options = options; }
      loadAddon() {}
      open() {}
      onData() {}
      registerLinkProvider(p: (typeof made.providers)[number]) { made.providers.push(p); }
    }
    const listeners = () => ({ addEventListener() {} });
    const window = { ...listeners(), ReactNativeWebView: { postMessage: (m: string) => posted.push(JSON.parse(m)) }, FitAddon: { FitAddon: class { fit() {} } } } as Record<string, unknown>;
    const document = { ...listeners(), getElementById: () => ({ ...listeners(), style: {} }) };
    // The first script sets the config on window; give it the same object.
    new Function("window", "document", "Terminal", "atob", scripts.join(";\n"))(window, document, Terminal, atob);
    return { made, posted };
  }

  test("a tapped address, wrapped over rows, asks the app to open all of it", () => {
    const { made, posted } = boot([{ text: "Visit https://example.com/very/" }, { text: "long/path?x=1 now", wrapped: true }], 31);
    expect(made.providers.length).toBe(1);
    let links: { text: string; range: unknown; activate: (e: unknown, t: string) => void }[] = [];
    made.providers[0].provideLinks(2, (l) => { links = (l ?? []) as typeof links; });
    expect(links.map((l) => l.text)).toEqual(["https://example.com/very/long/path?x=1"]);
    // xterm's ranges count from 1, the end cell included.
    expect(links[0].range).toEqual({ start: { x: 7, y: 1 }, end: { x: 13, y: 2 } });
    links[0].activate({}, links[0].text);
    expect(posted.at(-1)).toEqual({ type: "link", url: "https://example.com/very/long/path?x=1" });
  });

  test("a row with no address gives xterm nothing", () => {
    const { made } = boot([{ text: "$ ls" }], 20);
    let got: unknown = "unset";
    made.providers[0].provideLinks(1, (l) => { got = l; });
    expect(got).toBeUndefined();
  });

  test("a link the program marks itself (OSC 8) goes to the app too", () => {
    const { made, posted } = boot([{ text: "" }], 20);
    const handler = made.options.linkHandler as { activate: (e: unknown, uri: string) => void; allowNonHttpProtocols: boolean };
    expect(handler.allowNonHttpProtocols).toBe(false);
    handler.activate({}, "https://docs.example.com");
    expect(posted.at(-1)).toEqual({ type: "link", url: "https://docs.example.com" });
  });
});
