// New project: a name, an optional description and, with more than one machine, the machine it goes on (projects live
// on one machine). Create keeps it on the phone at once (project-outbox) and the machine makes it when it can be reached.
// With the machine connected, Create opens the new project once it's made, where New session starts its first session;
// if it isn't made within a moment, or the machine isn't connected, it shows in Projects as waiting.
import { router } from "expo-router";
import { useEffect, useRef, useState } from "react";
import { KeyboardAvoidingView, Platform, Pressable, ScrollView, View } from "react-native";
import { useSafeAreaInsets } from "react-native-safe-area-context";
import { manager, projectOutbox, useFleet } from "~/fleet/hooks";
import { chooseMachine } from "~/fleet/new-session-core";
import { Button, Icon, Notice, OptionRow, Panel, SectionHeader, Text, TextField } from "~/kit";
import { useTheme } from "~/theme";

const leave = () => (router.canGoBack() ? router.back() : router.replace("/"));

/** How long Create waits for a connected machine to make the project before it shows in Projects as waiting. */
const OPEN_WITHIN_MS = 4_000;

export default function NewProject() {
  const { color } = useTheme();
  const insets = useSafeAreaInsets();
  const { machines } = useFleet();
  const [machinePick, setMachinePick] = useState<string>();
  const [name, setName] = useState("");
  const [description, setDescription] = useState("");
  const [creating, setCreating] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const stopWaiting = useRef<() => void>(() => {});
  useEffect(() => () => stopWaiting.current(), []);

  const machine = machines.find((m) => m.machineId === machinePick) ?? chooseMachine(machines, undefined);
  const offline = machine && machine.state !== "connected" && machine.state !== "signed-out";
  const signedOut = machine?.state === "signed-out";
  const canCreate = !!machine && !signedOut && name.trim().length > 0 && !creating;

  const create = () => {
    if (!machine || !canCreate) return;
    const trimmed = name.trim();
    const existing = manager.projectsOf(machine.machineId)?.filter((p) => p.name === trimmed).map((p) => p.id) ?? null;
    const queued = projectOutbox.add(machine.machineId, trimmed, description.trim() || null, existing);
    if (machine.state !== "connected") return leave();
    // Connected: it's usually made at once, and opens. Otherwise (refused, or the machine slow or gone) the Projects
    // list shows it as waiting, or why it wasn't made.
    setCreating(true);
    setError(null);
    const done = (open?: string) => {
      stopWaiting.current();
      if (open) router.replace({ pathname: "/p/[machine]/[project]", params: { machine: machine.machineId, project: open, name: trimmed } });
      else leave();
    };
    const offCreated = projectOutbox.onCreated((project, projectId) => project.id === queued.id && done(projectId));
    const offChange = projectOutbox.subscribe(() => {
      const now = projectOutbox.get(queued.id);
      // Refused while you're here: it comes back to this screen to change, rather than wait in the list.
      if (now?.state === "failed") {
        stopWaiting.current();
        projectOutbox.remove(queued.id);
        setError(now.error);
        setCreating(false);
      } else if (now?.state === "waiting" && now.tried) done();
    });
    const timer = setTimeout(() => done(), OPEN_WITHIN_MS);
    stopWaiting.current = () => { offCreated(); offChange(); clearTimeout(timer); stopWaiting.current = () => {}; };
  };

  return (
    <KeyboardAvoidingView behavior={Platform.OS === "ios" ? "padding" : "height"} style={{ flex: 1, backgroundColor: color.panel, paddingTop: insets.top + 4, paddingBottom: insets.bottom }}>
      <Panel style={{ flex: 1 }}>
        <View style={{ flexDirection: "row", alignItems: "center", borderBottomWidth: 1, borderColor: color.border, paddingRight: 12 }}>
          <Pressable testID="new-project-back" accessibilityRole="button" accessibilityLabel="Back" hitSlop={8} onPress={leave} style={{ width: 48, height: 48, alignItems: "center", justifyContent: "center" }}>
            <Icon name="back" size={20} color={color.text} />
          </Pressable>
          <Text size={16} weight="semibold" accessibilityRole="header">New project</Text>
        </View>
        <ScrollView keyboardShouldPersistTaps="handled" contentContainerStyle={{ padding: 16, gap: 16 }}>
          <Text size={14} tone="muted">A project groups the sessions for one piece of work. Sessions you start from it land in it.</Text>
          <TextField label="Name" value={name} onChangeText={setName} placeholder="Checkout redesign" autoFocus testID="project-name" onSubmitEditing={create} />
          <TextField label="Description (optional)" value={description} onChangeText={setDescription} placeholder="What it's for" multiline testID="project-description" />
          {machines.length > 1 ? (
            <View style={{ marginHorizontal: -16 }}>
              <SectionHeader label="Create on" />
              <View style={{ paddingHorizontal: 6 }}>
                {machines.map((m) => (
                  <OptionRow
                    key={m.machineId} icon="machines" title={m.machineName} detail={m.state === "connected" ? undefined : "Not connected"}
                    selected={m.machineId === machine?.machineId} onPress={() => setMachinePick(m.machineId)}
                  />
                ))}
              </View>
            </View>
          ) : null}
          {offline ? <Notice testID="new-project-offline" tone="warning" lead={`${machine.machineName} isn't connected.`} rest="The project is kept on this phone and made there when it's back." /> : null}
          {signedOut ? <Notice tone="error" lead={`${machine.machineName} has removed this phone.`} rest="Pair it again from the Machines tab." /> : null}
          {error ? <Notice tone="error" lead="Couldn't create it." rest={error} /> : null}
          <Button label="Create project" variant="primary" onPress={create} disabled={!canCreate} loading={creating} testID="create-project" />
        </ScrollView>
      </Panel>
    </KeyboardAvoidingView>
  );
}
