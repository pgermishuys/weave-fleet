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
  | { type: "input"; data: string }
  | { type: "selecting"; on: boolean };

export function readPageMessage(text: string): PageMessage | null {
  try {
    const m = JSON.parse(text) as Partial<PageMessage> & { cols?: unknown; rows?: unknown; data?: unknown };
    if ((m.type === "ready" || m.type === "size") && typeof m.cols === "number" && typeof m.rows === "number") return { type: m.type, cols: m.cols, rows: m.rows };
    if (m.type === "input" && typeof m.data === "string") return { type: "input", data: m.data };
    if (m.type === "selecting" && typeof (m as { on?: unknown }).on === "boolean") return { type: "selecting", on: (m as { on: boolean }).on };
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
  | { type: "select"; on: boolean };

/**
 * The terminal's text for selecting: each line of the buffer, a line xterm wrapped joined back to the one before it (so
 * a long command copies as one line), trailing blank lines dropped. Plain ES5 in a string, like the page's script, so
 * the test runs the very code the page does. `bufferText(buffer)` gives { text, top, at, rows }: the text's line holding
 * the row at the top of the terminal's view is line `top`, starting at character `at`, and that row is `rows` rows
 * into it (a wrapped line spans several). That's where the selectable text starts scrolled to.
 */
export const BUFFER_TEXT_SCRIPT = String.raw`function bufferText(buffer) {
  var lines = [], top = 0, at = 0, rows = 0, start = 0, first = 0;
  for (var i = 0; i < buffer.length; i++) {
    var line = buffer.getLine(i);
    if (!line) continue;
    var next = buffer.getLine(i + 1);
    var text = line.translateToString(!(next && next.isWrapped));
    if (line.isWrapped && lines.length) lines[lines.length - 1] += text;
    else {
      if (lines.length) start += lines[lines.length - 1].length + 1;
      lines.push(text);
      first = i;
    }
    if (i === buffer.viewportY) { top = lines.length - 1; at = start; rows = i - first; }
  }
  while (lines.length > top + 1 && lines[lines.length - 1] === "") lines.pop();
  return { text: lines.join("\n"), top: top, at: at, rows: rows };
}`;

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
  // Selecting: xterm keeps its rows out of the platform's selection, so the text goes into a plain block over it, laid
  // out cell for cell like the terminal, where the phone's own long-press, handles and Copy work. Holding a finger
  // still on the terminal opens it too. Output that comes meanwhile goes to the terminal under it.
  ${BUFFER_TEXT_SCRIPT}
  var sel = document.getElementById("sel");
  var selecting = false;
  function select(on, x, y) {
    if (on === selecting) return;
    selecting = on;
    if (on) {
      var screen = term.element.querySelector(".xterm-screen") || box;
      var rowHeight = screen.clientHeight / term.rows;
      var got = bufferText(term.buffer.active);
      sel.textContent = got.text + "\n";
      var node = sel.firstChild;
      sel.style.fontSize = term.options.fontSize + "px";
      sel.style.lineHeight = rowHeight + "px";
      sel.style.width = screen.clientWidth + "px";
      sel.style.color = (term.options.theme && term.options.theme.foreground) || "";
      if (term.textarea) term.textarea.blur();
      box.style.visibility = "hidden";
      sel.style.paddingBottom = "0";
      sel.style.display = "block";
      // Scrolled to where the terminal's view was, so nothing moves: the top line found where it landed (the lines above
      // may wrap a little differently), with room below the text when it's short.
      var want = 0;
      if (node && got.at > 0) {
        var range = document.createRange();
        range.setStart(node, got.at);
        range.setEnd(node, Math.min(got.at + 1, node.length));
        want = range.getBoundingClientRect().top - sel.getBoundingClientRect().top;
      }
      want += got.rows * rowHeight;
      var room = want + sel.clientHeight - sel.scrollHeight;
      if (room > 0) sel.style.paddingBottom = room + "px";
      sel.scrollTop = want;
      if (x !== undefined) selectWordAt(x, y);
    } else {
      var s = window.getSelection();
      if (s) s.removeAllRanges();
      sel.style.display = "none";
      sel.textContent = "";
      box.style.visibility = "";
    }
    post({ type: "selecting", on: on });
  }
  function selectWordAt(x, y) {
    var r = document.caretRangeFromPoint && document.caretRangeFromPoint(x, y);
    if (!r || r.startContainer.nodeType !== 3) return;
    var t = r.startContainer.data, a = r.startOffset, b = a;
    while (a > 0 && !/\s/.test(t.charAt(a - 1))) a--;
    while (b < t.length && !/\s/.test(t.charAt(b))) b++;
    if (a === b) return;
    var range = document.createRange();
    range.setStart(r.startContainer, a);
    range.setEnd(r.startContainer, b);
    var s = window.getSelection();
    s.removeAllRanges();
    s.addRange(range);
  }
  var hold = null, holdX = 0, holdY = 0;
  function cancelHold() { if (hold) { clearTimeout(hold); hold = null; } }
  box.addEventListener("touchstart", function (e) {
    cancelHold();
    if (e.touches.length !== 1) return;
    holdX = e.touches[0].clientX; holdY = e.touches[0].clientY;
    hold = setTimeout(function () { hold = null; select(true, holdX, holdY); }, 450);
  }, { passive: true });
  box.addEventListener("touchmove", function (e) {
    var t = e.touches[0];
    if (!t || Math.abs(t.clientX - holdX) > 8 || Math.abs(t.clientY - holdY) > 8) cancelHold();
  }, { passive: true });
  box.addEventListener("touchend", cancelHold, { passive: true });
  box.addEventListener("touchcancel", cancelHold, { passive: true });
  function onMessage(e) {
    var m;
    try { m = JSON.parse(e.data); } catch (x) { return; }
    if (m.type === "output") term.write(decode(m.data));
    else if (m.type === "reset") term.reset();
    else if (m.type === "clear") term.clear();
    else if (m.type === "focus") { select(false); term.focus(); }
    else if (m.type === "theme") term.options.theme = m.theme;
    else if (m.type === "font") { term.options.fontSize = m.size; size(); }
    else if (m.type === "key") post({ type: "input", data: KEYS[m.key] || arrow(m.key) });
    else if (m.type === "select") select(!!m.on);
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
#sel{display:none;position:absolute;top:4px;left:6px;bottom:0;margin:0;overflow-y:auto;overflow-x:hidden;
white-space:pre-wrap;word-break:break-all;font-family:${config.fontFamily.replace(/"/g, "'")};
-webkit-user-select:text;user-select:text;-webkit-touch-callout:default}
.xterm .xterm-viewport{background:transparent!important}</style></head>
<body><div id="t"></div><pre id="sel"></pre>
<script>window.__FLEET_TERMINAL__=${inline(JSON.stringify(config))};</script>
<script>${inline(o.xterm)}</script>
<script>${inline(o.fitAddon)}</script>
<script>${PAGE_SCRIPT}</script>
</body></html>`;
}
