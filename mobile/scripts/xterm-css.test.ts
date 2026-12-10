import { expect, test } from "bun:test";
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { XTERM_CSS } from "../src/fleet/xterm-css";

test("the kept stylesheet is the installed xterm's", () => {
  const installed = readFileSync(join(import.meta.dir, "../node_modules/@xterm/xterm/css/xterm.css"), "utf8");
  expect(XTERM_CSS).toBe(installed);
});
