// Signing in from the phone's terminal. A program that signs in with OAuth (Claude Code's `claude mcp login` and /mcp)
// asks the browser to come back to a server it runs on the machine, at http://localhost:<port>/callback. The phone's
// browser has no such server, so after the sign-in it says it can't connect. The address it couldn't open carries the
// code, and Claude Code asks for it ("Or paste the redirect URL here:"): the app watches for that prompt and offers to
// paste the address from the clipboard.

/** A sign-in the terminal is waiting on: the port it listens on and the attempt's state, when the link named them. */
export interface SignInWait {
  port: number | null;
  state: string | null;
}

const PROMPT = /paste the redirect url/i;
// The sign-in link, as the terminal got it: its redirect_uri and state, still percent-encoded.
const REDIRECT = /redirect_uri=http%3A%2F%2F(?:localhost|127\.0\.0\.1)%3A(\d+)/gi;
const LINK = /\x1b\]8;[^;\x07\x1b]*;([^\x07\x1b]*redirect_uri=[^\x07\x1b]*)/g;
const STATE =/[?&]state=([A-Za-z0-9._~-]+)/g;
const ESCAPES = /\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)|\x1b\[[0-9;?]*[ -\/]*[@-~]|\x1b[@-_]/g;
const KEEP = 6000;

function lastMatch(re: RegExp, text: string): string | null {
  let found: string | null = null;
  re.lastIndex = 0;
  for (let m = re.exec(text); m; m = re.exec(text)) found = m[1];
  return found;
}

/**
 * Reads the terminal's output as it comes and says when a program starts waiting for the sign-in's address. Only
 * the text matters, all ASCII, so the bytes go in as they are.
 */
export class SignInWatch {
  private tail = "";
  private finished = new Set<string>();

  /** The output that just came. Gives the sign-in it now waits on, once per prompt, else null. */
  push(chunk: Uint8Array): SignInWait | null {
    let text = "";
    for (let i = 0; i < chunk.length; i++) text += String.fromCharCode(chunk[i]);
    this.tail = (this.tail + text).slice(-KEEP);
    const plain = this.tail.replace(ESCAPES, "");
    if (!PROMPT.test(plain)) return null;
    // The link whole, as a hyperlink's target, names the attempt; the text printed under it may be broken at the edge.
    const link = lastMatch(LINK, this.tail);
    const port = link ? lastMatch(REDIRECT, link) : lastMatch(REDIRECT, plain);
    const wait: SignInWait = { port: port ? Number(port) : null, state: link && port ? lastMatch(STATE, link) : null };
    // Seen: what's before the prompt is spent.
    this.tail = "";
    return this.finished.has(key(wait)) ? null : wait;
  }

  /** The address went in (or the offer was put away): the same attempt isn't offered again, even from scrollback. */
  done(wait: SignInWait) {
    if (wait.state) this.finished.add(key(wait));
  }

  /** The scrollback is coming again. */
  reset() {
    this.tail = "";
  }
}

function key(wait: SignInWait): string {
  return `${wait.port ?? ""}|${wait.state ?? ""}`;
}

/**
 * The clipboard's text, if it's the address the browser couldn't open for this sign-in: one http://localhost (or
 * 127.0.0.1) address with a code, on the port and for the attempt the link named. Anything else is null, so what goes
 * into the shell is never more than that address.
 */
export function callbackAddress(clipboard: string, wait: SignInWait): string | null {
  const text = clipboard.trim();
  const m = /^http:\/\/(?:localhost|127\.0\.0\.1):(\d+)\/[^\s]*\?([^\s#]*)$/i.exec(text);
  if (!m) return null;
  if (wait.port !== null && Number(m[1]) !== wait.port) return null;
  const query = `&${m[2]}`;
  if (!/&code=[^&]+/.test(query)) return null;
  if (wait.state !== null && lastMatch(/&state=([^&]*)/g, query) !== wait.state) return null;
  return text;
}
