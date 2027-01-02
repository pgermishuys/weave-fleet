// New session: the box, and under it the line that says where it runs (machine, folder, worktree). The defaults are
// filled in already, so typing and sending is all it takes; each part of the line opens a sheet. Opened from a project
// (`machine`, `project`, `projectName`), it starts on that project's machine, in the folder its newest session used, and
// the session lands in that project. Send keeps the session on the phone at once (session-outbox) and the machine starts
// it when it can be reached: offline, it waits in its project, on the harness picked or the machine's default. With the
// machine connected, Send opens the session once it has started.
import { router, useLocalSearchParams } from "expo-router";
import { useEffect, useMemo, useRef, useState } from "react";
import { KeyboardAvoidingView, Platform, Pressable, View } from "react-native";
import { useSafeAreaInsets } from "react-native-safe-area-context";
import type { NewSessionWorkspace } from "@fleet/lib/new-session-request";
import { manager, projectOutbox, sessionOutbox, useFleet, useMachineData, useResource } from "~/fleet/hooks";
import { newSessionRecents } from "~/fleet/new-session";
import { inProject, NO_PROJECT } from "~/fleet/projects-core";
import { blockerOf, canStart as canStartOf, chooseFolder, chooseHarness, chooseMachine, folderFor, folderLabel, noHarnessReason, readyHarnesses, recentFolders, type RepositoriesState } from "~/fleet/new-session-core";
import { Composer, Icon, ModelChip, Notice, Panel, Text, WhereLine, type WherePart } from "~/kit";
import { FolderSheet, MachineSheet, ModelSheet, WorktreeSheet, type ModelPick } from "~/ui/new-session-sheets";
import { useTheme } from "~/theme";

type SheetName = "machine" | "folder" | "worktree" | "model" | null;

/** How long Send waits for a connected machine to start the session before it shows in its project as waiting. */
const OPEN_WITHIN_MS = 15_000;
const leave = () => (router.canGoBack() ? router.back() : router.replace("/"));

export default function NewSession() {
  const { color } = useTheme();
  const insets = useSafeAreaInsets();
  const { machines, sections, listVersion } = useFleet();
  const from = useLocalSearchParams<{ machine?: string; project?: string; projectName?: string }>();
  const [recentsReady, setRecentsReady] = useState(false);
  const [machinePick, setMachinePick] = useState<string | undefined>(from.machine);
  // Folder: undefined until picked (the default shows), null for a quick chat.
  const [folderPick, setFolderPick] = useState<string | null>();
  const [workspace, setWorkspace] = useState<NewSessionWorkspace>({ kind: "new" });
  const [harnessPick, setHarnessPick] = useState<string>();
  const [model, setModel] = useState<ModelPick | null>(null);
  const [text, setText] = useState(newSessionRecents.draft);
  const [sheet, setSheet] = useState<SheetName>(null);
  const [sending, setSending] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const stopWaiting = useRef<() => void>(() => {});
  useEffect(() => () => stopWaiting.current(), []);

  useEffect(() => { void newSessionRecents.load(machines.map((m) => m.machineId)).finally(() => setRecentsReady(true)); }, [machines.length]); // eslint-disable-line react-hooks/exhaustive-deps

  // A machine picked here stays, offline or not (the notice says why it can't start); the default is chooseMachine's.
  const machine = recentsReady ? (machines.find((m) => m.machineId === machinePick) ?? chooseMachine(machines, newSessionRecents.machine())) : undefined;
  const machineId = machine?.machineId;
  const api = machineId ? manager.apiFor(machineId) : undefined;
  const connected = machine?.state === "connected";
  // Away but still paired: Send keeps it on the phone, and it starts when the machine is back.
  const away = !!machine && !connected && machine.state !== "signed-out";

  // What the machine has: its repositories and harnesses, kept by the machine's store (read again when it reconnects).
  const data = useMachineData(machineId);
  const repos = useResource(connected ? data?.repositories : undefined);
  const harnessRead = useResource(connected ? data?.harnesses : undefined);
  // Away, what the app read from the machine earlier still shows; the machine's own decides when it starts.
  const repositories = repos.value ?? (away ? data?.repositories.state.value : undefined) ?? [];
  const reposState: RepositoriesState = repos.value ? "loaded" : repos.error ? "failed" : "pending";
  const harnesses = harnessRead.value ?? (away ? data?.harnesses.state.value : undefined) ?? null;
  const readRepositories = () => void data?.repositories.load();

  const sessions = useMemo(() => sections.flatMap((section) => section.data).filter((entry) => entry.machineId === machineId).map((entry) => entry.item), [sections, machineId]);
  // A project belongs to one machine: picking another machine leaves the project behind.
  const project = from.project && machineId === from.machine ? from.project : undefined;
  const projectFolders = useMemo(
    () => (project && machineId ? recentFolders([], manager.itemsOf(machineId).filter((item) => inProject(item, project))) : []),
    [project, machineId, listVersion], // eslint-disable-line react-hooks/exhaustive-deps
  );
  const phoneFolders = machineId ? newSessionRecents.folders(machineId) : [];
  const folderPath = folderPick !== undefined ? folderPick : machineId ? (projectFolders[0] ?? chooseFolder(phoneFolders, sessions)) : undefined;
  const folder = folderPath ? folderFor(folderPath, repositories) : folderPath === null ? ({ kind: "none" } as const) : null;
  const folderSession = folder !== null && folder.kind !== "none";
  const isRepository = folder?.kind === "repository";
  const ready = harnesses ? readyHarnesses(harnesses) : [];
  const harness = harnesses ? (ready.find((h) => h.type === harnessPick) ?? chooseHarness(harnesses)) : undefined;

  const blocker = machine && !away ? blockerOf({ machineName: machine.machineName, state: machine.state, otherMachines: machines.length > 1, harnessesLoaded: harnesses !== null, harnessReady: !!harness, harnessReason: harnesses ? noHarnessReason(harnesses) : null, hasFolder: folder !== null, folderSession, repositories: reposState }) : null;
  const canStart = away ? folder !== null : !!machine && canStartOf({ blocked: !!blocker, hasHarness: !!harness, hasFolder: folder !== null, folderSession, repositories: reposState });
  // Which harness it will start on, as far as the phone can tell while the machine is away.
  const awayNotice = away && machine ? {
    tone: "warning" as const, lead: `${machine.machineName} is offline.`,
    rest: `Send keeps it on this phone, and it starts when ${machine.machineName} is back, on ${harness ? harness.displayName : "the machine's default harness"}${folder?.kind === "repository" ? (workspace.kind === "new" ? ", in a new worktree" : "") : ""}.`,
  } : null;

  const pickMachine = (id: string) => { setMachinePick(id); setFolderPick(undefined); setHarnessPick(undefined); setModel(null); setWorkspace({ kind: "new" }); setSheet(null); };
  const pickFolder = (next: ReturnType<typeof folderFor> | { kind: "none" }) => { setFolderPick(next.kind === "none" ? null : next.path); setWorkspace({ kind: "new" }); setModel(null); setSheet(null); };

  const send = () => {
    if (!machine || !machineId || !folder || sending || !canStart || !text.trim()) return;
    const pendingProject = project && projectOutbox.get(project) ? project : null;
    const queued = sessionOutbox.add({
      machineId, projectId: project && project !== NO_PROJECT && !pendingProject ? project : null, pendingProjectId: pendingProject,
      folder: folder.kind === "none" ? null : folder.path, workspace, harnessType: harness?.type ?? null,
      model: model?.ref ?? null, text, known: manager.itemsOf(machineId).map((item) => item.session.id),
    });
    newSessionRecents.draft = "";
    void newSessionRecents.remember(machineId, folderPath || undefined, harness?.type ?? "", model?.ref ?? null).catch(() => {});
    // Leaving: nothing on this screen changes on the way out. Clearing the box in the same moment as going back made
    // Android's renderer (Fabric) move the send button's icon while the screen was being taken down ("addViewAt: View
    // already has a parent"), which ends the app's JS and leaves a blank screen (2 Jan 2027, offline New session).
    if (!connected || pendingProject) return leave();
    setText("");
    // Connected: it usually starts within seconds, and opens. Otherwise (refused, or slow, or the machine gone) it
    // shows in its project as waiting, or why it didn't start.
    setSending(true);
    setError(null);
    const done = (open?: string) => {
      stopWaiting.current();
      if (open) router.replace(`/s/${machineId}/${open}`);
      else leave();
    };
    const offCreated = sessionOutbox.onCreated((session, sessionId) => session.id === queued.id && done(sessionId));
    const offChange = sessionOutbox.subscribe(() => {
      const now = sessionOutbox.get(queued.id);
      // Refused while you're here: it comes back to this screen to change, rather than wait in the project.
      if (now?.state === "failed") {
        stopWaiting.current();
        sessionOutbox.remove(queued.id);
        setText(now.text);
        newSessionRecents.draft = now.text;
        setError(now.error);
        setSending(false);
      } else if (now?.state === "waiting" && now.tried) done();
    });
    const timer = setTimeout(() => done(), OPEN_WITHIN_MS);
    stopWaiting.current = () => { offCreated(); offChange(); clearTimeout(timer); stopWaiting.current = () => {}; };
  };

  const workspaceLabel = workspace.kind === "new" ? "New worktree" : workspace.kind === "current" ? "This checkout" : (workspace.path.split(/[\\/]/).filter(Boolean).pop() ?? "Worktree");
  const parts: WherePart[] = [
    ...(machines.length > 1 && machine ? [{ key: "machine", label: machine.machineName, ...(blocker?.part === "machine" ? { tone: blocker.tone } : {}) }] : []),
    { key: "folder", label: folder ? folderLabel(folder, repositories) : "Pick a folder", ...(folder === null ? { tone: "warning" as const } : {}) },
    ...(isRepository ? [{ key: "worktree", label: workspaceLabel }] : []),
  ];
  const chipLabel = !harnesses ? "Harness" : harness ? `${harness.displayName} · ${model?.name ?? "Default"}` : "No harness";
  const notice = error ? { tone: "error" as const, lead: "Couldn't start it.", rest: error } : (blocker ?? awayNotice);

  return (
    <KeyboardAvoidingView behavior={Platform.OS === "ios" ? "padding" : "height"} style={{ flex: 1, backgroundColor: color.panel, paddingTop: insets.top + 4, paddingBottom: insets.bottom }}>
      <Panel style={{ flex: 1 }}>
        <View style={{ flexDirection: "row", alignItems: "center", borderBottomWidth: 1, borderColor: color.border, paddingRight: 12 }}>
          <Pressable testID="new-back" accessibilityRole="button" accessibilityLabel="Back" hitSlop={8} onPress={leave} style={{ width: 48, height: 48, alignItems: "center", justifyContent: "center" }}>
            <Icon name="back" size={20} color={color.text} />
          </Pressable>
          <View style={{ flexShrink: 1 }}>
            <Text size={16} weight="semibold" accessibilityRole="header">New session</Text>
            {project && from.projectName ? <Text testID="new-project" size={12.5} tone="muted" numberOfLines={1}>In {from.projectName}</Text> : null}
          </View>
        </View>
        <View style={{ flex: 1, justifyContent: "center", paddingHorizontal: 20, gap: 6 }}>
          <Text size={20} weight="semibold">What should we work on?</Text>
          <Text size={14} tone="muted">{folder === null ? "Pick the folder it should work in first." : "Type below. The line under the box says where it runs."}</Text>
        </View>
        <View style={{ paddingHorizontal: 10, paddingBottom: 4, gap: 8 }}>
          {notice ? <Notice testID="new-notice" tone={notice.tone} lead={notice.lead} rest={notice.rest} /> : null}
          <Composer
            value={text} onChangeText={(next) => { setText(next); newSessionRecents.draft = next; }} onSend={send} sending={sending}
            sendDisabled={!canStart} autoFocus placeholder="Describe the task"
            chip={<ModelChip label={chipLabel} {...(harnesses && !harness ? { tone: "warning" as const } : {})} onPress={() => setSheet("model")} />}
          />
          <WhereLine parts={parts} onPress={(key) => setSheet(key as SheetName)} />
        </View>
      </Panel>
      <MachineSheet open={sheet === "machine"} onClose={() => setSheet(null)} machines={machines} current={machineId ?? ""} onPick={pickMachine} />
      <FolderSheet open={sheet === "folder"} onClose={() => setSheet(null)} onOpen={() => { if (reposState === "failed") readRepositories(); }} machineName={machine?.machineName ?? ""} recent={recentFolders([...projectFolders, ...phoneFolders], sessions)} repositories={repositories} current={folder} onPick={pickFolder} />
      <WorktreeSheet open={sheet === "worktree"} onClose={() => setSheet(null)} data={data} folder={isRepository && folderPath ? { path: folderPath, name: folderLabel(folder, repositories) } : null} workspace={workspace} onPick={(next) => { setWorkspace(next); setSheet(null); }} />
      <ModelSheet
        open={sheet === "model"} onClose={() => setSheet(null)} data={data} harnesses={ready}
        empty={!machine ? undefined : !connected ? `${machine.machineName} isn't connected. Its harnesses and models show here once it is.` : harnesses ? (noHarnessReason(harnesses) ?? undefined) : undefined} harness={harness} directory={folderPath || undefined} model={model}
        last={(type) => (machineId && folderPath ? newSessionRecents.model(machineId, folderPath, type) : undefined)}
        onPick={(type, picked) => { setHarnessPick(type); setModel(picked); setSheet(null); }}
      />
    </KeyboardAvoidingView>
  );
}
