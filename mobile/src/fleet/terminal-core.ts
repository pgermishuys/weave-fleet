// The phone's terminal, without React: where its socket goes, what the key row sends, the bytes between the socket and
// the WebView page, and the page itself. The page runs xterm.js; the app holds the WebSocket (it carries the phone's
// token, which a page can't put on a socket) and passes output in and typing out as messages.
import type { ITheme } from "@xterm/xterm";
import { terminalTheme } from "@fleet/lib/terminal-theme";

/** A terminal in a session, as `GET /api/sessions/{id}/terminals` lists it. */
export interface TerminalSummary {
  id: string;
  title: string;
  status: "running" | "stopped";
  createdAt: string;
}

/** Attach: the scrollback, then live output. The size goes along so the shell fits the phone while it's looking. */
export function terminalSocketUrl(baseUrl: string, sessionId: string, terminalId: string, size: { cols: number; rows: number }): string {
  const base = baseUrl.replace(/\/+$/, "").replace(/^http/i, "ws");
  const q = `cols=${Math.max(2, Math.round(size.cols))}&rows=${Math.max(1, Math.round(size.rows))}`;
  return `${base}/api/sessions/${encodeURIComponent(sessionId)}/terminals/${encodeURIComponent(terminalId)}/socket?${q}`;
}

/** What the socket's text frames say (binary frames are output). */
export type TerminalControl = { type: "ready" } | { type: "cleared" } | { type: "exit"; exitCode: number | null };

export function readControl(text: string): TerminalControl | null {
  try {
    const value = JSON.parse(text) as { type?: unknown; exitCode?: unknown };
    if (value.type === "ready" || value.type === "cleared") return { type: value.type };
    if (value.type === "exit") return { type: "exit", exitCode: typeof value.exitCode === "number" ? value.exitCode : null };
  } catch {
    // Not a control message.
  }
  return null;
}

/**
 * After a close: go again, or stop. 1000 follows an exit or a detach (the shell ended, or the tab was closed
 * elsewhere); 4001 (fell behind) and 1001 (Fleet stopping) come back with the scrollback; anything else is a dropped
 * connection.
 */
export function shouldReconnect(code: number, exited: boolean): boolean {
  return !exited && code !== 1000;
}

/** The key row's keys. The page turns the arrows into what the running program expects (vim's cursor mode, say). */
export type TerminalKey = "esc" | "tab" | "up" | "down" | "left" | "right";

export const KEY_LABEL: Record<TerminalKey, string> = { esc: "Esc", tab: "Tab", up: "↑", down: "↓", left: "←", right: "→" };

/**
 * Ctrl held from the key row, then a key typed on the phone's keyboard: the control character, as a terminal's Ctrl
 * makes it (Ctrl C is \x03, Ctrl [ is Esc, Ctrl Space is NUL). Anything else goes as typed.
 */
export function withControl(data: string): string {
  if (data.length !== 1) return data;
  const code = data.charCodeAt(0);
  if (code >= 97 && code <= 122) return String.fromCharCode(code - 96);
  if (code >= 64 && code <= 95) return String.fromCharCode(code - 64);
  if (data === " ") return "\x00";
  if (data === "?") return "\x7f";
  return data;
}

/** The typed text as UTF-8, for the socket's binary frames. */
export function utf8(text: string): Uint8Array {
  const out: number[] = [];
  for (const ch of text) {
    const c = ch.codePointAt(0)!;
    if (c < 0x80) out.push(c);
    else if (c < 0x800) out.push(0xc0 | (c >> 6), 0x80 | (c & 63));
    else if (c < 0x10000) out.push(0xe0 | (c >> 12), 0x80 | ((c >> 6) & 63), 0x80 | (c & 63));
    else out.push(0xf0 | (c >> 18), 0x80 | ((c >> 12) & 63), 0x80 | ((c >> 6) & 63), 0x80 | (c & 63));
  }
  return Uint8Array.from(out);
}

const B64 = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

/** Output bytes as base64, the form they cross into the page in. */
export function toBase64(bytes: Uint8Array): string {
  let out = "";
  let i = 0;
  for (; i + 2 < bytes.length; i += 3) {
    const n = (bytes[i] << 16) | (bytes[i + 1] << 8) | bytes[i + 2];
    out += B64[n >> 18] + B64[(n >> 12) & 63] + B64[(n >> 6) & 63] + B64[n & 63];
  }
  if (i < bytes.length) {
    const n = (bytes[i] << 16) | ((bytes[i + 1] ?? 0) << 8);
    out += B64[n >> 18] + B64[(n >> 12) & 63] + (i + 1 < bytes.length ? B64[(n >> 6) & 63] : "=") + "=";
  }
  return out;
}

/** Joins the output that arrived since the last hand-over into one piece. */
export function joinChunks(chunks: readonly Uint8Array[]): Uint8Array {
  if (chunks.length === 1) return chunks[0];
  const out = new Uint8Array(chunks.reduce((n, c) => n + c.length, 0));
  let at = 0;
  for (const c of chunks) {
    out.set(c, at);
    at += c.length;
  }
  return out;
}

/** The phone's theme colours, under the CSS variable names the web client's terminal theme reads. */
export interface TerminalColors {
  panel: string; text: string; accent: string; accentDim: string; error: string; running: string; waiting: string;
  complete: string; queued: string;
}

export function phoneTerminalTheme(c: TerminalColors): ITheme {
  const vars: Record<string, string> = {
    "--panel-bg": c.panel, "--text": c.text, "--accent": c.accent, "--accent-dim": c.accentDim, "--error": c.error,
    "--running": c.running, "--idle": c.waiting, "--complete": c.complete, "--queued": c.queued,
  };
  return terminalTheme((name) => vars[name] ?? "");
}

/** What the page tells the app. */
export type PageMessage =
  | { type: "ready"; cols: number; rows: number }
  | { type: "size"; cols: number; rows: number }
  | { type: "input"; data: string };

export function readPageMessage(text: string): PageMessage | null {
  try {
    const m = JSON.parse(text) as Partial<PageMessage> & { cols?: unknown; rows?: unknown; data?: unknown };
    if ((m.type === "ready" || m.type === "size") && typeof m.cols === "number" && typeof m.rows === "number") return { type: m.type, cols: m.cols, rows: m.rows };
    if (m.type === "input" && typeof m.data === "string") return { type: "input", data: m.data };
  } catch {
    // Not one of ours.
  }
  return null;
}

/** What the app tells the page. */
export type AppMessage =
  | { type: "output"; data: string }
  | { type: "reset" }
  | { type: "clear" }
  | { type: "key"; key: TerminalKey }
  | { type: "focus" }
  | { type: "font"; size: number }
  | { type: "theme"; theme: ITheme }
  // Text from the clipboard, as a paste (bracketed when the program asked for that); `enter` presses Return after it.
  | { type: "paste"; text: string; enter?: boolean };

/** The page's own script. Plain ES5 in a string: it runs in the WebView, and Hermes can't print a function's source. */
const PAGE_SCRIPT = String.raw`(function () {
  var cfg = window.__FLEET_TERMINAL__;
  var post = function (m) { window.ReactNativeWebView.postMessage(JSON.stringify(m)); };
  var Fit = window.FitAddon && (window.FitAddon.FitAddon || window.FitAddon);
  var term = new Terminal({
    fontSize: cfg.fontSize, fontFamily: cfg.fontFamily, theme: cfg.theme, cursorBlink: true, scrollback: 5000,
    allowTransparency: true, macOptionIsMeta: true
  });
  var fit = new Fit();
  term.loadAddon(fit);
  var box = document.getElementById("t");
  term.open(box);
  var last = "";
  function size() {
    try { fit.fit(); } catch (e) {}
    var s = term.cols + "x" + term.rows;
    if (s !== last) { last = s; post({ type: "size", cols: term.cols, rows: term.rows }); }
  }
  function decode(b64) {
    var s = atob(b64), a = new Uint8Array(s.length);
    for (var i = 0; i < s.length; i++) a[i] = s.charCodeAt(i);
    return a;
  }
  var KEYS = { esc: "\x1b", tab: "\t" };
  function arrow(key) {
    var c = { up: "A", down: "B", right: "C", left: "D" }[key];
    return (term.modes.applicationCursorKeysMode ? "\x1bO" : "\x1b[") + c;
  }
  function onMessage(e) {
    var m;
    try { m = JSON.parse(e.data); } catch (x) { return; }
    if (m.type === "output") term.write(decode(m.data));
    else if (m.type === "reset") term.reset();
    else if (m.type === "clear") term.clear();
    else if (m.type === "focus") term.focus();
    else if (m.type === "theme") term.options.theme = m.theme;
    else if (m.type === "font") { term.options.fontSize = m.size; size(); }
    else if (m.type === "key") post({ type: "input", data: KEYS[m.key] || arrow(m.key) });
    else if (m.type === "paste") { term.paste(m.text); if (m.enter) post({ type: "input", data: "\r" }); }
  }
  document.addEventListener("message", onMessage);
  window.addEventListener("message", onMessage);
  term.onData(function (d) { post({ type: "input", data: d }); });
  // As on the desktop: whoever takes the keyboard takes the shell's size back.
  if (term.textarea) term.textarea.addEventListener("focus", function () { post({ type: "size", cols: term.cols, rows: term.rows }); });
  window.addEventListener("resize", size);
  if (window.ResizeObserver) new ResizeObserver(size).observe(box);
  size();
  post({ type: "ready", cols: term.cols, rows: term.rows });
})();`;

/** A script's text made safe to sit inside a <script> element. */
function inline(source: string): string {
  return source.replace(/<\/script/gi, "<\\/script");
}

export interface TerminalPageOptions {
  xterm: string;
  fitAddon: string;
  css: string;
  theme: ITheme;
  background: string;
  fontSize: number;
}

/** The WebView's page: xterm's stylesheet and scripts, the theme, and the script above. */
export function terminalPage(o: TerminalPageOptions): string {
  const config = { theme: o.theme, fontSize: o.fontSize, fontFamily: '"JetBrains Mono", "Roboto Mono", "DejaVu Sans Mono", monospace' };
  return `<!doctype html><html><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no">
<style>${o.css}
html,body{margin:0;height:100%;overflow:hidden;background:${o.background}}
#t{position:absolute;top:4px;left:6px;right:2px;bottom:0}
.xterm .xterm-viewport{background:transparent!important}</style></head>
<body><div id="t"></div>
<script>window.__FLEET_TERMINAL__=${inline(JSON.stringify(config))};</script>
<script>${inline(o.xterm)}</script>
<script>${inline(o.fitAddon)}</script>
<script>${PAGE_SCRIPT}</script>
</body></html>`;
}
