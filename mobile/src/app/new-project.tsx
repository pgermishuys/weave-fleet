// New project: a name, an optional description and, with more than one machine, the machine it goes on (projects live
// on one machine). Create opens the new project, where New session starts its first session.
import { router } from "expo-router";
import { useState } from "react";
import { KeyboardAvoidingView, Platform, Pressable, ScrollView, View } from "react-native";
import { useSafeAreaInsets } from "react-native-safe-area-context";
import { manager, useFleet } from "~/fleet/hooks";
import { chooseMachine } from "~/fleet/new-session-core";
import { Button, Icon, Notice, OptionRow, Panel, SectionHeader, Text, TextField } from "~/kit";
import { useTheme } from "~/theme";

const leave = () => (router.canGoBack() ? router.back() : router.replace("/"));

export default function NewProject() {
  const { color } = useTheme();
  const insets = useSafeAreaInsets();
  const { machines } = useFleet();
  const [machinePick, setMachinePick] = useState<string>();
  const [name, setName] = useState("");
  const [description, setDescription] = useState("");
  const [creating, setCreating] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const machine = machines.find((m) => m.machineId === machinePick) ?? chooseMachine(machines, undefined);
  const offline = machine && machine.state !== "connected";
  const canCreate = !!machine && !offline && name.trim().length > 0 && !creating;

  const create = async () => {
    const api = machine ? manager.apiFor(machine.machineId) : undefined;
    if (!machine || !api || !canCreate) return;
    setCreating(true);
    setError(null);
    try {
      const project = await api.createProject(name.trim(), description.trim() || undefined);
      manager.refresh().catch(() => {});
      router.replace({ pathname: "/p/[machine]/[project]", params: { machine: machine.machineId, project: project.id, name: project.name } });
    } catch (e) {
      setError(e instanceof Error ? e.message : "Fleet didn't create it.");
      setCreating(false);
    }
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
          <TextField label="Name" value={name} onChangeText={setName} placeholder="Checkout redesign" autoFocus testID="project-name" onSubmitEditing={() => void create()} />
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
          {offline ? <Notice tone="warning" lead={`${machine.machineName} isn't connected.`} rest="Pick another machine, or try again when it's back." /> : null}
          {error ? <Notice tone="error" lead="Couldn't create it." rest={error} /> : null}
          <Button label="Create project" variant="primary" onPress={() => void create()} disabled={!canCreate} loading={creating} testID="create-project" />
        </ScrollView>
      </Panel>
    </KeyboardAvoidingView>
  );
}
