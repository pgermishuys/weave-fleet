import { describe, expect, test } from "bun:test";
import { callbackAddress, SignInWatch } from "./terminal-sign-in";

// What `claude mcp login` (and /mcp) prints in a terminal 60 columns wide: the sign-in link as an OSC 8 hyperlink,
// then the prompt for the address the browser lands on. Invented values.
const AUTHORIZE =
  "https://mcp.example.com/authorize?response_type=code&client_id=https%3A%2F%2Fclaude.ai%2Foauth%2Fclaude-code-client-metadata" +
  "&code_challenge=abc&code_challenge_method=S256&redirect_uri=http%3A%2F%2Flocalhost%3A45237%2Fcallback&state=st4te-1&scope=read";
const CLAUDE_LOGIN =
  'Starting authentication for "example"…\r\nIf the browser didn\'t open, visit:\r\n' +
  `  \x1b]8;;${AUTHORIZE}\x1b\\${AUTHORIZE}\x1b]8;;\x1b\\\r\n\r\n` +
  "Waiting for authorization… (^C to cancel)\r\nOr paste the redirect URL here: ";

const bytes = (s: string) => Uint8Array.from(Array.from(s, (c) => c.charCodeAt(0) & 0xff));

describe("SignInWatch", () => {
  test("sees Claude Code asking for the address, with the port and attempt the link names", () => {
    const watch = new SignInWatch();
    expect(watch.push(bytes(CLAUDE_LOGIN))).toEqual({ port: 45237, state: "st4te-1" });
  });

  test("finds it however the output is cut into chunks", () => {
    const watch = new SignInWatch();
    const all = bytes(CLAUDE_LOGIN);
    let seen = null;
    for (let i = 0; i < all.length; i += 7) seen = watch.push(all.slice(i, i + 7)) ?? seen;
    expect(seen).toEqual({ port: 45237, state: "st4te-1" });
  });

  test("the prompt drawn with colours between the words still counts", () => {
    const watch = new SignInWatch();
    expect(watch.push(bytes("\x1b[2mOr paste the \x1b[1mredirect URL\x1b[22m here:"))).toEqual({ port: null, state: null });
  });

  test("says nothing for ordinary output", () => {
    const watch = new SignInWatch();
    expect(watch.push(bytes("PS D:\\work> git status\r\nnothing to commit\r\n"))).toBeNull();
  });

  test("an attempt it was told is done isn't offered again when the scrollback comes back", () => {
    const watch = new SignInWatch();
    const hit = watch.push(bytes(CLAUDE_LOGIN))!;
    watch.done(hit);
    watch.reset();
    expect(watch.push(bytes(CLAUDE_LOGIN))).toBeNull();
  });

  test("a new attempt after a finished one is offered", () => {
    const watch = new SignInWatch();
    watch.done(watch.push(bytes(CLAUDE_LOGIN))!);
    expect(watch.push(bytes(CLAUDE_LOGIN.replace("st4te-1", "other-2")))).toEqual({ port: 45237, state: "other-2" });
  });
});

describe("callbackAddress", () => {
  const landed = "http://localhost:45237/callback?code=c0de&state=st4te-1";

  test("takes the address the browser couldn't open", () => {
    expect(callbackAddress(`  ${landed}\n`, { port: 45237, state: "st4te-1" })).toBe(landed);
    expect(callbackAddress("http://127.0.0.1:45237/callback?state=st4te-1&code=c0de", { port: 45237, state: "st4te-1" })).toBe(
      "http://127.0.0.1:45237/callback?state=st4te-1&code=c0de",
    );
  });

  test("without a port or attempt to check, any localhost address with a code will do", () => {
    expect(callbackAddress("http://localhost:5000/cb?code=x", { port: null, state: null })).toBe("http://localhost:5000/cb?code=x");
  });

  test("refuses what isn't the sign-in's address", () => {
    const want = { port: 45237, state: "st4te-1" };
    expect(callbackAddress("", want)).toBeNull();
    expect(callbackAddress("https://mcp.example.com/authorize?code=x", want)).toBeNull();
    expect(callbackAddress("http://localhost:45237/callback?state=st4te-1", want)).toBeNull();
    expect(callbackAddress("http://localhost:9999/callback?code=c0de&state=st4te-1", want)).toBeNull();
    expect(callbackAddress("http://localhost:45237/callback?code=c0de&state=other", want)).toBeNull();
    expect(callbackAddress(`${landed}\nrm -rf ~`, want)).toBeNull();
  });
});
