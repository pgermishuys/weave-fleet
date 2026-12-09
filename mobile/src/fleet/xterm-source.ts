// xterm.js and its fit addon as text, for the terminal's WebView page (metro-raw-transformer.js makes these imports
// strings). Only the app's bundle reads this file; tests use terminal-core.ts, which takes the sources as arguments.
import fitAddon from "@xterm/addon-fit/lib/addon-fit.js";
import xterm from "@xterm/xterm/lib/xterm.js";
import { XTERM_CSS } from "./xterm-css";

export const xtermSources = { xterm, fitAddon, css: XTERM_CSS };
