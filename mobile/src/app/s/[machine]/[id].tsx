// One session, with its own bottom bar in place of the app's tabs. Chat: the conversation (the web client's reducer +
// the phone's folded tool rows), and a dock that is the composer, or the agent's pending ask (permission, question, or
// a pick on a page) when there is one. Canvas: the pages the agent showed. Terminal: the session's shells. Usage: what
// it cost and what fills its context. Sessions: what it started and runs.
import { router, useLocalSearchParams } from "expo-router";
import { memo, useCallback, useEffect, useMemo, useRef, useState } from "react";
import { ActivityIndicator, FlatList, Keyboard, KeyboardAvoidingView, Platform, Pressable, ScrollView, View } from "react-native";
import { useSafeAreaInsets } from "react-native-safe-area-context";
import { isStreamWorking } from "@fleet/lib/domain-event-reducer";
import { chooseDock, pendingQuestion } from "@fleet/lib/phone/dock-state";
import { hasNewer, holdNewest } from "~/fleet/chat-hold";
import { catchingUp } from "~/fleet/session-store";
import { foldMessages, groupTools, stepDetail, stepRow, type FoldedStep, type PhoneItem } from "@fleet/lib/phone/fold-steps";
import { headerStatus, type HeaderTone } from "@fleet/lib/phone/session-status";
import { formatElapsedSince, formatRelative, formatTimestamp } from "@fleet/lib/format";
import { dontAskAgainWording, permissionHeading } from "@fleet/lib/tools/permission-wording";
import { manager, outbox, useFleet, useQueued, useSessionActivity, useSession, useSessionInterruption } from "~/fleet/hooks";
import { againstConversation, type QueuedMessage } from "~/fleet/outbox-core";
import { deliveryOf } from "~/fleet/outbox";
import { conversationPages, waitingPage, type SessionPage } from "~/fleet/pages";
import { drafts } from "~/fleet/drafts";
import { addPhotos, MAX_PHOTOS, promptAttachments, type Photo } from "~/fleet/photos-core";
import { addFiles, fileChip, messageWithFiles, type DraftFile } from "~/fleet/files-core";
import { fileExtensionLabel, parseAttachedNote } from "@fleet/lib/attached-files";
import * as DocumentPicker from "expo-document-picker";
import * as ImagePicker from "expo-image-picker";
import { isPageNew, pagesSeen, usePagesSeen } from "~/fleet/pages-seen";
import {
  Button, Composer, EmptyState, Icon, InterruptedCard, LoadingLine, OptionRow, Panel, Markdown, PageCard, PagePickCard, PageRow, PermissionCard, QuestionCard, QueuedMessageSheet, SectionHeader,
  SessionTabBar, Sheet, StatusGlyph, Text, ToolBox, ToolRow, UserBubble, type GlyphStatus, type SessionTab,
} from "~/kit";
import { runningCount, SessionLineage } from "~/ui/session-lineage";
import { SessionTerminal } from "~/ui/session-terminal";
import { SessionUsage } from "~/ui/session-usage";
import { useTheme } from "~/theme";
import { Ticking } from "~/ui/clock";

const GLYPH: Record<HeaderTone, GlyphStatus> = { working: "working", "needs-you": "needs-you", finished: "done", error: "error", unreachable: "idle", idle: "idle" };
const TOOL = { read: "read", edit: "edit", run: "bash", search: "search", other: "other" } as const;
/** The session's views, in the bar's order. */
type View_ = "chat" | "canvas" | "terminal" | "usage" | "sessions";

/** How close to the newest message the conversation still follows new ones (the web client's SCROLL_BOTTOM_THRESHOLD). */
const FOLLOW_THRESHOLD = 80;

/** A row of the conversation: what the session holds, or a message still in the phone's queue (at the newest end). */
type Row = PhoneItem | { kind: "queued"; key: string; message: QueuedMessage };

export default function Session() {
  const { machine, id } = useLocalSearchParams<{ machine: string; id: string }>();
  const { color } = useTheme();
  const insets = useSafeAreaInsets();
  const { machines } = useFleet();
  const machineName = machines.find((m) => m.machineId === machine)?.machineName ?? "";
  const api = manager.apiFor(machine);
  const list = useRef<FlatList<Row>>(null);
  const [draft, setDraftText] = useState("");
  // What was typed before the app was killed or reloaded comes back (kept per machine and session, cleared on send).
  const draftLoaded = useRef(false);
  useEffect(() => {
    draftLoaded.current = false;
    let current = true;
    void drafts.read(machine, id).then((kept) => {
      if (!current) return;
      draftLoaded.current = true;
      if (kept) setDraftText((typed) => typed || kept);
    });
    return () => { current = false; };
  }, [machine, id]);
  const setDraft = useCallback((text: string) => {
    setDraftText(text);
    if (draftLoaded.current) void drafts.write(machine, id, text);
  }, [machine, id]);
  const [error, setError] = useState<string | null>(null);
  // Pictures held for the next message: the paperclip offers the library or the camera.
  const [photos, setPhotos] = useState<Photo[]>([]);
  const [files, setFiles] = useState<DraftFile[]>([]);
  const [attachOpen, setAttachOpen] = useState(false);
  const [sending, setSending] = useState(false);
  const [view, setView] = useState<View_>("chat");
  // The bar steps aside while the keyboard is up: you don't switch views mid-sentence, and the composer gets the room.
  const [typing, setTyping] = useState(false);
  useEffect(() => {
    const shown = Keyboard.addListener(Platform.OS === "ios" ? "keyboardWillShow" : "keyboardDidShow", () => setTyping(true));
    const hidden = Keyboard.addListener(Platform.OS === "ios" ? "keyboardWillHide" : "keyboardDidHide", () => setTyping(false));
    return () => { shown.remove(); hidden.remove(); };
  }, []);
  // A page is new until the phone opens it (kept on the phone, as the list's "N new pages" reads it); the page screen
  // marks each page it shows. Nothing is new until that's been read.
  usePagesSeen();
  const seen = pagesSeen.get(machine, id);
  const isNew = (page: SessionPage) => seen !== undefined && isPageNew(page, seen, pagesSeen.since);

  // The session's store keeps the conversation, the pages and the asks live (and reads the asks again on each status
  // change and permission event); answering one reads them again at once.
  const { stream: state, title, pages, permissions, older, current, store } = useSession(machine, id);
  // Opened on what the phone had (its copy, or what it showed last time): until the machine's snapshot comes, a line
  // where new messages land says they may be on their way, so the conversation moving then is expected.
  const checking = catchingUp({ stream: state, current }, machines.find((m) => m.machineId === machine)?.state);
  const refreshAsks = () => void store.permissions.load();
  const streamStatus = state?.sessionStatus ?? null;

  const messages = useMemo(() => state?.messages ?? [], [state]);
  const interruption = useSessionInterruption(machine, id);
  const [resolving, setResolving] = useState(false);
  // Messages a mod (Fleet after a restart, say) sent rather than you: "Sent by …" under the bubble.
  const sentBy = useMemo(() => new Map(messages.flatMap((m) => (m.role === "user" && m.mod?.kind === "sent" ? [[m.messageId, m.mod.name] as const] : []))), [messages]);
  // Newest first, for a list drawn upside down: it opens on the latest message, and older ones are up the screen.
  const items = useMemo(() => groupTools(foldMessages(messages)).reverse(), [messages]);
  // As the web client's conversation: within 80 px of the newest message it follows new ones, further up it keeps your
  // place while they arrive. The list holds still the first item on screen from minIndexForVisible on; following, that
  // may be the newest message, and its growing doesn't move it, so the view follows. Scrolled up, it must skip the
  // newest message, or a sliver of a streaming reply on screen would carry the view along with it.
  const [following, setFollowing] = useState(true);
  const keepPlace = useMemo(() => ({ minIndexForVisible: following ? 0 : 1, autoscrollToTopThreshold: FOLLOW_THRESHOLD }), [following]);
  // At the newest message, a new one keeps you there, however many arrive at once (a snapshot after the app comes
  // back): keepPlace alone would hold on to the one that was newest.
  // The list getting shorter or taller (the box below it grows a Working line as a turn starts) moves what's on screen
  // by as much, the list being drawn from the bottom. Reading back, the scroll moves with it, so the words you're on stay.
  const scrollY = useRef(0);
  const listHeight = useRef(0);
  const onListLayout = (height: number) => {
    const shrunk = listHeight.current - height;
    listHeight.current = height;
    if (shrunk !== 0 && height > 0 && !following && scrollY.current > FOLLOW_THRESHOLD) {
      list.current?.scrollToOffset({ offset: Math.max(0, scrollY.current + shrunk), animated: false });
    }
  };
  // What you sent from the phone waits in the outbox until the conversation shows it.
  const queued = useQueued(machine, id);
  const newestKey = items[0]?.key;
  const newestQueued = queued.at(-1)?.id;
  useEffect(() => {
    if (following && (newestKey || newestQueued)) list.current?.scrollToOffset({ offset: 0, animated: false });
  }, [newestKey, newestQueued]);
  const working = state ? isStreamWorking(state.sessionStatus) : false;
  // Stop turn: the button holds its spinner from the tap until the live status says the turn ended (or 10 s pass,
  // so a harness that ignores the stop doesn't leave it stuck).
  const [stopping, setStopping] = useState(false);
  useEffect(() => {
    if (!working) setStopping(false);
  }, [working]);
  useEffect(() => {
    if (!stopping) return;
    const timer = setTimeout(() => setStopping(false), 10_000);
    return () => clearTimeout(timer);
  }, [stopping]);
  async function stop() {
    if (!api || stopping) return;
    setStopping(true);
    setError(null);
    try {
      await api.abort(id);
    } catch (e) {
      setStopping(false);
      setError(e instanceof Error ? e.message : String(e));
    }
  }
  const dock = chooseDock({ permissions, question: pendingQuestion(messages), later: new Set() });
  const inConversation = useMemo(() => conversationPages(messages), [messages]);
  const allPages = useMemo(() => [...pages, ...inConversation], [pages, inConversation]);
  const activity = useSessionActivity(machine, id, streamStatus ?? undefined);
  const pick = waitingPage(pages, activity);
  // Reading back, the newest end of the list holds still: a message landing there, or the Working line appearing, makes
  // the list re-plan the messages it isn't drawing, and far up that moved what you were reading by whole screens.
  // Older pages still come in at the far end. Back at the newest message, or New messages, shows what came meanwhile.
  const workingRow = working && dock.kind === "composer" && !pick;
  const [held, setHeld] = useState<{ items: PhoneItem[]; workingRow: boolean } | null>(null);
  useEffect(() => {
    setHeld(following ? null : (h) => h ?? { items, workingRow });
  }, [following]);
  const shown = useMemo(() => (held ? holdNewest(held.items, items) : items), [held, items]);
  const newer = !!held && hasNewer(held.items, items);
  // Queued messages are drawn after the newest message.
  const inConversation_ = useMemo(() => new Set(messages.flatMap((m) => (m.role === "user" ? [m.messageId] : []))), [messages]);
  const pending = useMemo(() => againstConversation(queued, inConversation_), [queued, inConversation_]);
  useEffect(() => {
    if (pending.settled.length) outbox.settle(pending.settled);
  }, [pending.settled.join("|")]); // eslint-disable-line react-hooks/exhaustive-deps
  const rows = useMemo<Row[]>(() => [
    ...pending.show.map((message) => ({ kind: "queued" as const, key: `queued:${message.id}`, message })).reverse(),
    ...shown,
  ], [pending.show, shown]);
  const [pickedQueued, setPickedQueued] = useState<string | null>(null);
  const picked = queued.find((m) => m.id === pickedQueued && (m.state === "waiting" || m.state === "failed"));
  const showWorkingRow = held ? held.workingRow : workingRow;
  const newPages = allPages.filter(isNew).length;
  const { listVersion } = useFleet();
  const sessions = useMemo(() => manager.itemsOf(machine), [machine, listVersion, state]);
  const work = useMemo(() => state?.runningWork ?? [], [state]);
  const running = runningCount(id, sessions, work);
  const tabs: SessionTab<View_>[] = [
    { value: "chat", label: "Chat", icon: "sessions" },
    { value: "canvas", label: "Canvas", icon: "page", badge: newPages || undefined, badgeTone: "accent" },
    { value: "terminal", label: "Terminal", icon: "terminal" },
    { value: "usage", label: "Usage", icon: "chart" },
    { value: "sessions", label: "Sessions", icon: "tree", badge: running || undefined, badgeTone: "running" },
  ];
  const openPage = useCallback((page: SessionPage) => router.push({ pathname: "/page/[machine]/[session]", params: { machine, session: id, key: page.key } }), [machine, id]);
  const renderItem = useCallback(({ item }: { item: Row }) => (item.kind === "queued" ? (
    <UserBubble
      testID="queued-bubble" text={item.message.text}
      status={item.message.state === "sent" ? undefined : item.message.state} reason={item.message.error ?? undefined}
      onPress={item.message.state === "waiting" || item.message.state === "failed" ? () => setPickedQueued(item.message.id) : undefined}
    />
  ) : (
    <Item item={item} pages={allPages} waiting={pick} onOpen={openPage} sentBy={item.kind === "user" ? sentBy.get(item.messageId) : undefined} />
  )), [allPages, pick, openPage, sentBy]);
  const lastUser = [...messages].reverse().find((m) => m.role === "user");
  const lastMessage = messages[messages.length - 1];
  const statusOf = (now: number) => headerStatus({
    sessionStatus: dock.kind !== "composer" || pick ? "waiting_input" : null,
    streamStatus,
    turnStartedAt: lastUser?.createdAt ?? null,
    updatedAt: lastMessage?.createdAt ?? null,
    lastMessageAt: lastMessage?.createdAt ?? null,
    hasMessages: messages.length > 0,
    unreachableSince: null,
    now,
  });

  async function act(run: () => Promise<unknown> | undefined) {
    try {
      await run();
      refreshAsks();
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    }
  }

  async function resolveInterruption(run: () => Promise<unknown> | undefined) {
    setResolving(true);
    setError(null);
    try {
      await run();
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setResolving(false);
    }
  }

  async function pickPhotos(from: "library" | "camera") {
    setAttachOpen(false);
    setError(null);
    const room = MAX_PHOTOS - photos.length;
    if (room <= 0) {
      setError(`Up to ${MAX_PHOTOS} pictures per message.`);
      return;
    }
    try {
      // The camera asks first; the library's picker is the system's own and needs no permission.
      if (from === "camera" && !(await ImagePicker.requestCameraPermissionsAsync()).granted) {
        setError("Fleet can't use the camera. Allow it in the phone's settings.");
        return;
      }
      // Re-encoded at 0.8, a phone's photo comes well under the 5 MB a picture may be.
      const options: ImagePicker.ImagePickerOptions = { mediaTypes: "images", base64: true, quality: 0.8 };
      const result = from === "camera"
        ? await ImagePicker.launchCameraAsync(options)
        : await ImagePicker.launchImageLibraryAsync({ ...options, allowsMultipleSelection: true, selectionLimit: room });
      if (result.canceled) return;
      const added = addPhotos(photos, result.assets);
      setPhotos(added.photos);
      if (added.error) setError(added.error);
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    }
  }

  async function pickFiles() {
    setAttachOpen(false);
    setError(null);
    try {
      // Copied into the app's cache, so the file can still be read when it's sent.
      const result = await DocumentPicker.getDocumentAsync({ multiple: true, copyToCacheDirectory: true });
      if (result.canceled) return;
      const added = addFiles(files, result.assets);
      setFiles(added.files);
      if (added.error) setError(added.error);
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    }
  }

  // Text goes through the outbox: it shows at once, and goes when the machine can be reached, in order. The outbox
  // holds text only, so a message with pictures or files goes straight to the machine, and stays in the composer if
  // it can't (at once when the machine isn't connected).
  async function send() {
    const text = draft.trim();
    const sent = photos;
    const sentFiles = files;
    if (!text && !sent.length && !sentFiles.length) return;
    list.current?.scrollToOffset({ offset: 0, animated: true });
    if (!sent.length && !sentFiles.length) {
      outbox.add(machine, id, text);
      setDraft("");
      return;
    }
    if (!api) return;
    setSending(true);
    setError(null);
    // Called off if the connection goes while it's on its way: what you picked stays in the composer to send again.
    const reach = manager.whileConnected(machine);
    try {
      // Files go first: a small text file into the message, any other saved in the session's folder and named in it.
      const message = sentFiles.length
        ? await messageWithFiles(text, sentFiles, {
          read: async (file) => (await fetch(file.uri)).text(),
          upload: (file) => api.uploadAttachment(id, file),
        })
        : text;
      // Steered where the harness steers by default, as the outbox sends: otherwise it waits out a running turn.
      await api.prompt(id, message, undefined, promptAttachments(sent), await deliveryOf(manager, machine, id), reach.signal);
      setDraft("");
      // Pictures and files picked while it was sending stay for the next message.
      setPhotos((held) => held.filter((photo) => !sent.includes(photo)));
      setFiles((held) => held.filter((file) => !sentFiles.includes(file)));
    } catch (e) {
      setError(reach.signal.aborted ? `${machineName || "The machine"} isn't connected. Send it again when it's back.` : e instanceof Error ? e.message : String(e));
    } finally {
      reach.done();
      setSending(false);
    }
  }

  // Taken back to edit: out of the queue and into the composer, ahead of anything typed since.
  function editQueued(message: QueuedMessage) {
    setPickedQueued(null);
    if (!outbox.remove(message.id)) return;
    setDraft(draft.trim() ? `${message.text}\n${draft}` : message.text);
  }

  return (
    <KeyboardAvoidingView behavior={Platform.OS === "ios" ? "padding" : "height"} style={{ flex: 1, backgroundColor: color.panel, paddingTop: insets.top + 4, paddingBottom: typing ? insets.bottom : 0 }}>
      <Panel style={{ flex: 1 }}>
      <View style={{ flexDirection: "row", alignItems: "center", gap: 4, paddingHorizontal: 8, paddingVertical: 8 }}>
        <Pressable testID="session-back" accessibilityLabel="Back" hitSlop={8} onPress={() => (router.canGoBack() ? router.back() : router.replace("/"))} style={{ width: 44, height: 44, alignItems: "center", justifyContent: "center" }}>
          <Icon name="back" size={22} color={color.text} />
        </Pressable>
        <View style={{ flex: 1, gap: 2 }}>
          <Text weight="semibold" size={16} numberOfLines={1}>{title || " "}</Text>
          <Ticking every={1000}>{(now) => {
            const status = statusOf(now);
            return (
              <View style={{ flexDirection: "row", alignItems: "center", gap: 7 }}>
                <StatusGlyph status={GLYPH[status.tone]} size={10} />
                <Text tone={status.tone === "needs-you" ? "waiting" : status.tone === "error" ? "error" : "muted"} size={13} numberOfLines={1} style={{ flexShrink: 1 }}>{[status.state, status.detail, machineName].filter(Boolean).join(" · ")}</Text>
              </View>
            );
          }}</Ticking>
        </View>
      </View>

      {view === "canvas" ? (
        allPages.length === 0 ? (
          <View style={{ flex: 1, justifyContent: "center" }}><EmptyState title="No pages yet" body="Pages the agent shows, a mockup or a report, open here." /></View>
        ) : (
          <ScrollView testID="canvas" contentContainerStyle={{ paddingBottom: 16 }}>
            {pick ? <View style={{ padding: 12 }}><PagePickCard title={pick.title} onOpen={() => openPage(pick)} /></View> : null}
            {pages.length ? <SectionHeader label="Pages" count={pages.length} /> : null}
            {[...pages].reverse().map((page) => (
              <PageRow
                key={page.key} testID="page-row" title={page.title} age={clock(page.shownAt)} isNew={isNew(page)}
                waiting={page.key === pick?.key} detail={pageDetail(page, page.key === pick?.key)}
                onPress={() => openPage(page)}
              />
            ))}
            {inConversation.length ? (
              <>
                <SectionHeader label="In the conversation" count={inConversation.length} />
                {[...inConversation].reverse().map((page) => (
                  <PageRow key={page.key} testID="page-row" title={page.title} age={clock(page.shownAt)} detail="Shown in the conversation" isNew={isNew(page)} onPress={() => openPage(page)} />
                ))}
              </>
            ) : null}
          </ScrollView>
        )
      ) : view === "terminal" ? (
        <SessionTerminal machineId={machine} sessionId={id} />
      ) : view === "usage" ? (
        <SessionUsage machineId={machine} sessionId={id} item={sessions.find((s) => s.session.id === id)} />
      ) : view === "sessions" ? (
        <Ticking every={30_000}>{(now) => <SessionLineage machineId={machine} sessionId={id} sessions={sessions} work={work} now={now} />}</Ticking>
      ) : (
      <>
        <View style={{ flex: 1 }}>
        <FlatList
          ref={list}
          testID="conversation"
          inverted
          data={rows}
          keyExtractor={(item) => item.key}
          renderItem={renderItem}
          // Five screens either side, not ten: opening a long session draws what's near the bottom and stops, and a
          // fling back through the history still lands on drawn messages.
          windowSize={11}
          // No stretch at the ends: on a list drawn upside down it pulls the conversation the wrong way.
          overScrollMode="never"
          // Near the oldest message shown, read the page before it.
          onEndReached={() => void store.loadOlder()}
          onEndReachedThreshold={1.5}
          ItemSeparatorComponent={Gap}
          onScroll={(e) => {
            scrollY.current = e.nativeEvent.contentOffset.y;
            setFollowing(scrollY.current <= FOLLOW_THRESHOLD);
          }}
          onLayout={(e) => onListLayout(e.nativeEvent.layout.height)}
          maintainVisibleContentPosition={keepPlace}
          // The header sits under the newest message; flex-end keeps a short conversation at the top, not the bottom.
          ListHeaderComponent={interruption ? (
            <View style={{ paddingTop: 14 }}>
              <InterruptedCard
                testID="interrupted-card" waiting={interruption.waiting} auto={interruption.auto} lastCall={interruption.lastCall}
                changedFiles={interruption.changedFiles} busy={resolving}
                onContinue={() => void resolveInterruption(() => api?.continueInterrupted(id))}
                onDismiss={() => void resolveInterruption(() => api?.dismissInterruption(id))}
              />
            </View>
          ) : checking ? (
            <View style={{ paddingTop: 14 }}><LoadingLine testID="catching-up" label="Checking for new messages…" /></View>
          ) : showWorkingRow ? (
            <View style={{ flexDirection: "row", alignItems: "center", gap: 8, paddingTop: 14 }}>
              <StatusGlyph status="working" size={10} />
              <Ticking every={1000}>{(now) => <Text tone="muted" size={13}>Working · {formatElapsedSince(lastUser?.createdAt ?? null, now)}</Text>}</Ticking>
            </View>
          ) : undefined}
          ListFooterComponent={!state ? <Text tone="muted">Loading…</Text> : older.loading ? (
            <View style={{ paddingVertical: 16, alignItems: "center" }}><ActivityIndicator color={color.muted} accessibilityLabel="Loading older messages" /></View>
          ) : older.failed ? (
            <View style={{ paddingVertical: 12, alignItems: "center", gap: 8 }}>
              <Text tone="error" size={13}>Couldn't load older messages.</Text>
              <Button testID="older-retry" label="Try again" size="sm" onPress={() => void store.loadOlder()} />
            </View>
          ) : undefined}
          style={{ flex: 1 }}
          contentContainerStyle={{ padding: 16, flexGrow: 1, justifyContent: "flex-end" }}
        />
        {newer ? (
          <View pointerEvents="box-none" style={{ position: "absolute", left: 0, right: 0, bottom: 8, alignItems: "center" }}>
            <Button testID="new-messages" label="New messages" icon="chevron-down" variant="primary" size="sm" onPress={() => list.current?.scrollToOffset({ offset: 0, animated: true })} />
          </View>
        ) : null}
        </View>


        {error && <Text tone="error" size={13} style={{ paddingHorizontal: 16, paddingTop: 6 }}>{error}</Text>}

        <View style={{ padding: 12 }}>
          {dock.kind === "permission" ? (
            <Ticking every={30_000}>{(now) => <PermissionCard
              testID="permission"
              title={permissionHeading(dock.ask)}
              session={title}
              machine={machines.length > 1 ? machineName : undefined}
              age={formatRelative(dock.ask.askedAt, { now, compact: true })}
              command={dock.ask.title ?? undefined}
              alwaysLabel={(({ lead, code }) => (code ? `${lead} ${code}` : lead))(dontAskAgainWording(dock.ask))}
              onAllow={() => void act(() => api?.replyPermission(id, dock.ask.id, "once"))}
              onDeny={() => void act(() => api?.replyPermission(id, dock.ask.id, "reject"))}
              onAlways={() => void act(() => api?.replyPermission(id, dock.ask.id, "always"))}
            />}</Ticking>
          ) : dock.kind === "question" ? (
            <QuestionCard
              question={dock.pending.question.question}
              options={dock.pending.question.options.map((o) => ({ label: o.label, description: o.description || undefined }))}
              onAnswer={(label) => void act(() => api?.answerQuestion(id, dock.pending.requestId, [[label]]))}
            />
          ) : (
            <View style={{ gap: 10 }}>
              {pick ? <PagePickCard title={pick.title} onOpen={() => openPage(pick)} /> : null}
              <Composer
                value={draft} onChangeText={setDraft} onSend={() => void send()} sending={sending} working={working} onStop={api ? () => void stop() : undefined} stopping={stopping} machine={machines.length > 1 ? machineName : undefined} placeholder="Message the agent"
                onAttach={() => setAttachOpen(true)} photos={photos} onRemovePhoto={(index) => setPhotos((held) => held.filter((_, i) => i !== index))}
                files={files.map(fileChip)} onRemoveFile={(index) => setFiles((held) => held.filter((_, i) => i !== index))}
              />
            </View>
          )}
        </View>

      </>
      )}
      </Panel>
      {picked ? (
        <QueuedMessageSheet
          open onClose={() => setPickedQueued(null)} text={picked.text} status={picked.state === "failed" ? "failed" : "waiting"}
          reason={picked.error ?? undefined}
          onTryAgain={() => { setPickedQueued(null); outbox.retry(picked.id); }}
          onEdit={() => editQueued(picked)}
          onRemove={() => { setPickedQueued(null); outbox.remove(picked.id); }}
        />
      ) : null}
      <Sheet open={attachOpen} onClose={() => setAttachOpen(false)} title="Attach" testID="attach-sheet">
        <OptionRow testID="attach-library" icon="image" title="Choose pictures" detail={`Up to ${MAX_PHOTOS} per message`} onPress={() => void pickPhotos("library")} />
        <OptionRow testID="attach-camera" icon="camera" title="Take a picture" onPress={() => void pickPhotos("camera")} />
        <OptionRow testID="attach-file" icon="file" title="Choose a file" detail="Any kind, up to 25 MB, for the agent to read" onPress={() => void pickFiles()} />
      </Sheet>
      {typing ? null : <SessionTabBar tabs={tabs} value={view} onChange={setView} bottomInset={insets.bottom} />}
    </KeyboardAvoidingView>
  );
}

function Gap() {
  return <View style={{ height: 14 }} />;
}

function toolRow(step: FoldedStep) {
  const row = stepRow(step);
  const detail = row.result === "running" ? undefined : stepDetail(step);
  return (
    <ToolRow
      key={step.id}
      tool={TOOL[step.category]}
      label={row.label}
      detail={row.detail}
      status={row.result === "running" ? "running" : row.result === "failed" ? "failed" : "done"}
      adds={row.result === "diff" ? row.adds : undefined}
      dels={row.result === "diff" ? row.dels : undefined}
      output={detail?.kind === "output" ? detail.text : undefined}
    />
  );
}

/** "10:31", or "12 Oct, 10:31" for an earlier day. */
function clock(iso: string): string {
  return formatTimestamp(iso);
}

function pageDetail(page: SessionPage, waiting: boolean): string {
  if (waiting) return "Waiting for your pick";
  if (page.choice?.status === "answered") return `Picked ${page.choice.summary ?? page.choice.value ?? ""}`.trim();
  if (page.choice?.status === "not-answered") return "Not picked";
  return "Page";
}

/** The page a fleet_page_show call showed: in the conversation (its call), or in a canvas (the metadata's canvas id, or the title). */
function stepPage(step: FoldedStep, pages: readonly SessionPage[]): SessionPage | undefined {
  if (step.tool !== "fleet_page_show" && !step.tool.endsWith("_fleet_page_show")) return undefined;
  const state = (step.part.state ?? {}) as { input?: { title?: unknown }; metadata?: { canvasId?: unknown } };
  return pages.find((page) => page.key === `call:${step.part.callId}`)
    ?? pages.find((page) => page.key === state.metadata?.canvasId)
    ?? pages.find((page) => page.place === "tab" && page.title === state.input?.title);
}

function ItemRow({ item, pages, waiting, onOpen, sentBy }: { sentBy?: string; item: PhoneItem; pages: readonly SessionPage[]; waiting: SessionPage | null; onOpen: (page: SessionPage) => void }) {
  switch (item.kind) {
    case "user":
    {
      // A message sent with files ends with a note naming them (see attached-files): shown as file chips, as on desktop.
      const { text, files } = parseAttachedNote(item.text);
      return (
        <UserBubble
          text={text} sentBy={sentBy} pictures={item.images.map((image) => ({ uri: image.url, name: image.filename }))}
          files={files.map((file) => ({ label: fileExtensionLabel(file.name), name: file.name, detail: file.details }))}
        />
      );
    }
    case "text":
      return <Markdown text={item.text} />;
    case "tools": {
      // Each page the calls showed gets a card under them, as the desktop draws it under its tool row.
      const shown = [...new Map(item.parts.flatMap((part) => (part.kind === "steps" ? part.steps : []))
        .map((step) => stepPage(step, pages)).filter((page): page is SessionPage => !!page)
        .map((page) => [page.key, page])).values()];
      return (
        <View style={{ gap: 10 }}>
          <ToolBox summary={item.parts.find((p) => p.kind === "steps")?.summary}>
            {item.parts.map((part) => part.kind === "steps"
              ? part.steps.map(toolRow)
              : <ToolRow key={part.key} tool="task" label={part.agent} detail={part.title} status={part.running ? "running" : "done"} />)}
          </ToolBox>
          {shown.map((page) => (
            <PageCard
              key={page.key} testID="page-card" title={page.title} waiting={page.key === waiting?.key}
              detail={page.key === waiting?.key ? "Waiting for your pick" : `${page.place === "conversation" ? "Shown in the conversation" : pageDetail(page, false)} · ${clock(page.shownAt)}`}
              onPress={() => onOpen(page)}
            />
          ))}
        </View>
      );
    }
    case "question":
      return (
        <View style={{ gap: 2 }}>
          <Text tone="muted" size={13}>{item.question}</Text>
          {item.answer ? <Text tone="accent" weight="medium">{item.answer}</Text> : null}
        </View>
      );
    case "shell":
      return <ToolRow tool="bash" label="Shell" detail={item.view.command} status={item.view.state === "running" ? "running" : item.view.state === "done" ? "done" : "failed"} />;
    case "error":
      return <Text tone={item.limit ? "waiting" : "error"}>{item.text}</Text>;
  }
}

// The conversation is folded again on every event, so a row's item is a new object even when nothing in it changed.
// Rows compare what they draw instead: only the streaming one, or one whose page changed, draws again.
const prints = new WeakMap<object, string>();
// A picture comes as a data: URL of a megabyte or more: printed in full, every row would copy it on every event.
const shortData = (_: string, value: unknown) =>
  typeof value === "string" && value.startsWith("data:") ? `data:${value.length}:${value.slice(-48)}` : value;
const printOf = (value: object) => {
  let print = prints.get(value);
  if (print === undefined) { print = JSON.stringify(value, shortData); prints.set(value, print); }
  return print;
};
const pagesPrint = (pages: readonly SessionPage[]) => pages.map((p) => `${p.key}@${p.shownAt}:${p.title}`).join("|");
const Item = memo(ItemRow, (a, b) =>
  a.onOpen === b.onOpen && a.sentBy === b.sentBy && a.waiting?.key === b.waiting?.key &&
  (a.item === b.item || printOf(a.item) === printOf(b.item)) &&
  (a.pages === b.pages || pagesPrint(a.pages) === pagesPrint(b.pages)));
