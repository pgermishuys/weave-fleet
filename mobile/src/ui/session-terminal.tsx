// A session's Terminal view: the same shells as the desktop's terminal drawer, in the session's folder. xterm.js draws
// in a WebView; the app holds the socket (with the phone's token), hands output to the page and sends what's typed.
// A web address in the output opens in the phone's browser when tapped; the WebView itself never leaves its page.
// A shell has one size: the phone sizes it when it attaches and when you type here, the desktop when you type there.
import { useCallback, useEffect, useMemo, useRef, useState, type ComponentType, type Ref } from "react";
import { Alert, AppState, Linking, View, type StyleProp, type ViewStyle } from "react-native";
import { WebView, type WebViewMessageEvent } from "react-native-webview";
import * as Clipboard from "expo-clipboard";
import { manager, useResource, useSession } from "~/fleet/hooks";
import { errorText } from "~/fleet/resource";
import {
  joinChunks, linkToOpen, pageNavigation, phoneTerminalTheme, readControl, readPageMessage, shouldReconnect, terminalPage, terminalSocketUrl, toBase64, utf8,
  withControl, type AppMessage, type TerminalKey,
} from "~/fleet/terminal-core";
import { callbackAddress, SignInWatch, type SignInWait } from "~/fleet/terminal-sign-in";
import { xtermSources } from "~/fleet/xterm-source";
import { Button, EmptyState, Text, TerminalKeys, TerminalSignIn, TerminalTabs } from "~/kit";
import { useTheme } from "~/theme";

// react-native-webview's props type comes out as never with this React Native's types (see the page screen).
const TermWebView = WebView as unknown as ComponentType<{
  ref?: Ref<WebView>; testID?: string; source: { html: string; baseUrl?: string }; onMessage: (event: WebViewMessageEvent) => void;
  onShouldStartLoadWithRequest: (request: { url: string }) => boolean;
  originWhitelist: string[]; setSupportMultipleWindows: boolean; textZoom?: number; overScrollMode?: string;
  keyboardDisplayRequiresUserAction?: boolean; hideKeyboardAccessoryView?: boolean; style?: StyleProp<ViewStyle>;
}>;

const FONT_SIZES = [10, 11, 12, 13, 14, 16, 18];

/** Out to the phone's browser (web addresses only). */
function openInBrowser(url: string) {
  const link = linkToOpen(url);
  if (link) Linking.openURL(link).catch(() => {});
}

/** The WebView stays on its own page: a link that would load in it goes to the phone's browser instead. */
function onNavigate({ url }: { url: string }): boolean {
  const where = pageNavigation(url);
  if (where === "browser") openInBrowser(url);
  return where === "load";
}
const DEFAULT_FONT = 2;

export function SessionTerminal({ machineId, sessionId }: { machineId: string; sessionId: string }) {
  // The session's store keeps its shells, live from `terminal.opened` and `terminal.closed`.
  const { terminals, store } = useSession(machineId, sessionId);
  useResource(store.terminals);
  const tabs = terminals.value ?? null;
  const [picked, setPicked] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  // The one you picked while it's there, else the newest.
  const active = tabs?.some((t) => t.id === picked) ? picked : tabs?.[tabs.length - 1]?.id ?? null;
  // 404 is a machine with terminals off (or a session it doesn't have): it says which.
  const off = tabs === null && terminals.error ? terminals.error : null;

  async function open() {
    setBusy(true);
    setError(null);
    try {
      // The page sizes it to the phone as soon as it attaches; this is only the size it starts at.
      setPicked((await store.openTerminal(60, 30)).id);
    } catch (e) {
      setError(errorText(e));
    } finally {
      setBusy(false);
    }
  }

  function close() {
    const tab = tabs?.find((t) => t.id === active);
    if (!tab) return;
    Alert.alert(`Close ${tab.title}?`, "This ends the shell and what it's running, on the desktop too.", [
      { text: "Cancel", style: "cancel" },
      { text: "Close terminal", style: "destructive", onPress: () => void store.closeTerminal(tab.id).catch((e: unknown) => setError(errorText(e))) },
    ]);
  }

  if (off) return <View style={{ flex: 1, justifyContent: "center" }}><EmptyState title="Terminals aren't available" body={off} /></View>;
  if (tabs === null && !terminals.error) return <View style={{ flex: 1, justifyContent: "center" }}><Text tone="muted" style={{ textAlign: "center" }}>Loading…</Text></View>;
  if (!tabs || tabs.length === 0) {
    return (
      <View testID="terminal-empty" style={{ flex: 1, justifyContent: "center" }}>
        <EmptyState
          title="No terminal open"
          body="A shell in this session's folder, the same one the desktop's terminal drawer shows."
          action={{ label: busy ? "Opening…" : "Open a terminal", onPress: () => void open() }}
        />
        {error ? <Text tone="error" size={13} style={{ textAlign: "center", paddingHorizontal: 24 }}>{error}</Text> : null}
      </View>
    );
  }

  return (
    <View style={{ flex: 1 }} testID="terminal">
      <TerminalTabs tabs={tabs} value={active} onChange={setPicked} onNew={() => void open()} onClose={close} busy={busy} />
      {error ? <Text tone="error" size={13} style={{ paddingHorizontal: 12, paddingBottom: 6 }}>{error}</Text> : null}
      {active ? <TerminalPane key={active} machineId={machineId} sessionId={sessionId} terminalId={active} onEnded={() => void store.terminals.load()} /> : null}
    </View>
  );
}

type Link = "connecting" | "open" | "reconnecting" | "ended";

function TerminalPane({ machineId, sessionId, terminalId, onEnded }: { machineId: string; sessionId: string; terminalId: string; onEnded: () => void }) {
  const { color } = useTheme();
  const web = useRef<WebView>(null);
  const socket = useRef<WebSocket | null>(null);
  const size = useRef<{ cols: number; rows: number } | null>(null);
  const chunks = useRef<Uint8Array[]>([]);
  const flushTimer = useRef<ReturnType<typeof setTimeout> | null>(null);
  const retryTimer = useRef<ReturnType<typeof setTimeout> | null>(null);
  const exited = useRef(false);
  const gone = useRef(false);
  const ctrlRef = useRef(false);
  const [ctrl, setCtrl] = useState(false);
  const [link, setLink] = useState<Link>("connecting");
  const [font, setFont] = useState(DEFAULT_FONT);
  // Selecting text to copy: the page shows the terminal's text as plain text the phone can select (see terminal-core).
  const [selecting, setSelecting] = useState(false);
  // A program waiting for a sign-in's address (see terminal-sign-in.ts), and the offer to paste it.
  const watch = useRef(new SignInWatch());
  const [signIn, setSignIn] = useState<SignInWait | null>(null);
  const [signInError, setSignInError] = useState<string | null>(null);

  const theme = useMemo(() => phoneTerminalTheme(color), [color]);
  // The page is made once per shell; later theme and size changes go in as messages, so the scrollback stays.
  const html = useMemo(() => terminalPage({ ...xtermSources, theme, background: color.panel, fontSize: FONT_SIZES[DEFAULT_FONT] }), []); // eslint-disable-line react-hooks/exhaustive-deps

  const toPage = useCallback((message: AppMessage) => web.current?.postMessage(JSON.stringify(message)), []);
  useEffect(() => toPage({ type: "theme", theme }), [theme, toPage]);

  const flush = useCallback(() => {
    flushTimer.current = null;
    if (!chunks.current.length) return;
    const data = toBase64(joinChunks(chunks.current));
    chunks.current = [];
    toPage({ type: "output", data });
  }, [toPage]);

  const connect = useCallback(() => {
    const route = manager.routeOf(machineId);
    if (!route || !size.current || gone.current) return;
    socket.current?.close();
    chunks.current = [];
    // The scrollback comes again on every attach, so the page starts clean.
    toPage({ type: "reset" });
    watch.current.reset();
    const RNWebSocket = WebSocket as unknown as new (url: string, protocols: undefined, options: { headers: Record<string, string> }) => WebSocket;
    const ws = new RNWebSocket(terminalSocketUrl(route.baseUrl, sessionId, terminalId, size.current), undefined, { headers: { Authorization: `Bearer ${route.token}` } });
    ws.binaryType = "arraybuffer";
    socket.current = ws;
    ws.onmessage = (event: MessageEvent) => {
      if (typeof event.data === "string") {
        const control = readControl(event.data);
        if (control?.type === "ready") setLink("open");
        else if (control?.type === "cleared") { flush(); toPage({ type: "clear" }); }
        else if (control?.type === "exit") { exited.current = true; setLink("ended"); }
        return;
      }
      const chunk = new Uint8Array(event.data as ArrayBuffer);
      chunks.current.push(chunk);
      const waiting = watch.current.push(chunk);
      if (waiting) { setSignIn(waiting); setSignInError(null); }
      flushTimer.current ??= setTimeout(flush, 16);
    };
    ws.onclose = (event: CloseEvent) => {
      if (socket.current !== ws || gone.current) return;
      socket.current = null;
      flush();
      if (shouldReconnect(event.code, exited.current)) {
        setLink("reconnecting");
        retryTimer.current = setTimeout(connect, 1500);
      } else {
        setLink("ended");
      }
    };
  }, [flush, machineId, sessionId, terminalId, toPage]);

  const send = useCallback((data: string) => {
    const ws = socket.current;
    if (!ws || ws.readyState !== WebSocket.OPEN) return;
    let text = data;
    if (ctrlRef.current) {
      text = withControl(data);
      ctrlRef.current = false;
      setCtrl(false);
    }
    const bytes = utf8(text);
    ws.send(bytes.buffer.slice(bytes.byteOffset, bytes.byteOffset + bytes.byteLength) as ArrayBuffer);
  }, []);

  function onMessage(event: WebViewMessageEvent) {
    const message = readPageMessage(event.nativeEvent.data);
    if (!message) return;
    if (message.type === "input") return send(message.data);
    if (message.type === "selecting") return setSelecting(message.on);
    if (message.type === "link") return openInBrowser(message.url);
    size.current = { cols: message.cols, rows: message.rows };
    if (message.type === "ready") {
      if (!socket.current) connect();
    } else if (socket.current?.readyState === WebSocket.OPEN) {
      socket.current.send(JSON.stringify({ type: "resize", cols: message.cols, rows: message.rows }));
    }
  }

  // Back from the background: a socket the phone dropped meanwhile comes back at once.
  useEffect(() => {
    const sub = AppState.addEventListener("change", (state) => {
      if (state === "active" && !socket.current && !exited.current && size.current) {
        if (retryTimer.current) clearTimeout(retryTimer.current);
        connect();
      }
    });
    return () => sub.remove();
  }, [connect]);

  useEffect(() => () => {
    gone.current = true;
    if (retryTimer.current) clearTimeout(retryTimer.current);
    if (flushTimer.current) clearTimeout(flushTimer.current);
    socket.current?.close(1000);
  }, []);

  async function readClipboard(): Promise<string> {
    try {
      return await Clipboard.getStringAsync();
    } catch {
      return "";
    }
  }

  async function paste() {
    const text = await readClipboard();
    if (text) toPage({ type: "paste", text });
    toPage({ type: "focus" });
  }

  // Only the sign-in's own address goes in, with Return, so a stray clipboard never runs in the shell.
  async function finishSignIn() {
    if (!signIn) return;
    const address = callbackAddress(await readClipboard(), signIn);
    if (!address) {
      const start = signIn.port ? `http://localhost:${signIn.port}/` : "http://localhost:";
      setSignInError(`The clipboard doesn't hold the sign-in's address. Copy the whole address from the browser: it starts ${start}`);
      return;
    }
    toPage({ type: "paste", text: address, enter: true });
    watch.current.done(signIn);
    setSignIn(null);
    setSignInError(null);
  }

  function dismissSignIn() {
    if (signIn) watch.current.done(signIn);
    setSignIn(null);
    setSignInError(null);
  }

  const changeFont = (step: number) => {
    const next = Math.max(0, Math.min(FONT_SIZES.length - 1, font + step));
    setFont(next);
    toPage({ type: "font", size: FONT_SIZES[next] });
  };

  return (
    <View style={{ flex: 1 }}>
      {link === "reconnecting" ? <Text tone="muted" size={12} style={{ paddingHorizontal: 12, paddingBottom: 4 }}>Connecting again…</Text> : null}
      <View style={{ flex: 1, backgroundColor: color.panel }}>
        <TermWebView
          ref={web} testID="terminal-web" source={{ html, baseUrl: "about:blank" }} onMessage={onMessage} onShouldStartLoadWithRequest={onNavigate} originWhitelist={["*"]}
          setSupportMultipleWindows={false} textZoom={100} overScrollMode="never" keyboardDisplayRequiresUserAction={false}
          hideKeyboardAccessoryView style={{ flex: 1, backgroundColor: color.panel }}
        />
      </View>
      {signIn && link !== "ended" && !selecting ? <TerminalSignIn onPaste={() => void finishSignIn()} onDismiss={dismissSignIn} error={signInError} /> : null}
      {selecting ? (
        <View testID="terminal-selecting" style={{ flexDirection: "row", alignItems: "center", gap: 10, paddingHorizontal: 12, paddingVertical: 6, borderTopWidth: 1, borderTopColor: color.border }}>
          <Text tone="muted" size={13} style={{ flex: 1 }}>Hold a word to select it, drag the handles, then Copy.</Text>
          <Button label="Done" size="sm" testID="terminal-select-done" onPress={() => toPage({ type: "select", on: false })} />
        </View>
      ) : link === "ended" ? (
        <View style={{ flexDirection: "row", alignItems: "center", gap: 10, padding: 10, borderTopWidth: 1, borderTopColor: color.border }}>
          <Text tone="muted" size={13} style={{ flex: 1 }}>The shell ended.</Text>
          <Button label="Done" size="sm" onPress={onEnded} />
        </View>
      ) : (
        <TerminalKeys
          ctrl={ctrl}
          onCtrl={() => { ctrlRef.current = !ctrlRef.current; setCtrl(ctrlRef.current); toPage({ type: "focus" }); }}
          onKey={(key: TerminalKey) => toPage({ type: "key", key })}
          onSelect={() => toPage({ type: "select", on: true })}
          onPaste={() => void paste()}
          onSmaller={() => changeFont(-1)}
          onLarger={() => changeFont(1)}
        />
      )}
    </View>
  );
}
