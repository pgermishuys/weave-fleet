// One project: the sessions the user started, in Needs you, Working and Recent, each with the sessions its agents
// started nested under it in a card. New sessions started on the phone that the machine hasn't started yet show first,
// marked as waiting. A project the phone is still making opens too: what's started in it waits for it, and the page
// moves to the project's own id once it's made.
import { router, useLocalSearchParams } from "expo-router";
import { useEffect, useMemo, useState } from "react";
import { Pressable, SectionList, View } from "react-native";
import { lineageKindLabel } from "@fleet/lib/session-lineage";
import type { SessionListItem } from "~/fleet/api";
import { manager, projectOutbox, sessionOutbox, useFleet, usePendingProjects, usePendingSessions, useProjectSessions } from "~/fleet/hooks";
import { pendingLabel } from "~/fleet/project-outbox-core";
import { pendingSessionLabel } from "~/fleet/session-outbox-core";
import { newPagesOf, pagesSeen, usePagesSeen } from "~/fleet/pages-seen";
import { childrenSummary, projectSections, type ProjectGroup } from "~/fleet/projects-core";
import { rowAge, rowDetail } from "~/fleet/session-list";
import { Button, EmptyState, Icon, Notice, PendingSessionRow, PendingSheet, SectionHeader, SessionGroup, SessionRow, StatusGlyph, Text, glyphStatusOf } from "~/kit";
import { Heading, PanelPage } from "~/ui/page";
import { useSessionActions } from "~/ui/session-actions";
import { useTheme } from "~/theme";

/** How many of a group's sessions show before "N more". */
const SHOWN = 5;

export default function Project() {
  const { machine, project, name } = useLocalSearchParams<{ machine: string; project: string; name?: string }>();
  const { color } = useTheme();
  const { machines, projects } = useFleet();
  // A project the phone is still making: nothing to read on the machine yet.
  const pendingProject = usePendingProjects().find((p) => p.id === project && p.machineId === machine);
  const { items, loading, error, retry } = useProjectSessions(machine, project, !pendingProject);
  const pendingSessions = usePendingSessions(machine, project);
  const [pickedSession, setPickedSession] = useState<string | null>(null);
  const picked = pendingSessions.find((s) => s.id === pickedSession && s.state !== "starting");
  // Made while you're here: the page becomes the project's own.
  useEffect(() => projectOutbox.onCreated((made, projectId) => {
    if (made.id === project) router.setParams({ project: projectId });
  }), [project]);
  const sections = useMemo(() => projectSections(items), [items]);
  const actions = useSessionActions();
  const [open, setOpen] = useState<ReadonlySet<string>>(new Set());
  const [now, setNow] = useState(Date.now());
  usePagesSeen();
  useEffect(() => {
    const timer = setInterval(() => setNow(Date.now()), 30_000);
    return () => clearInterval(timer);
  }, []);

  const entry = projects.find((p) => p.machineId === machine && p.projectId === project);
  const title = entry?.name ?? name ?? "Project";
  const machineName = machines.find((m) => m.machineId === machine)?.machineName ?? "";
  const connected = machines.find((m) => m.machineId === machine)?.state === "connected";
  const working = entry?.working ?? 0;
  const count = sections.reduce((n, section) => n + section.groups.length, 0) + pendingSessions.length;

  const row = (item: SessionListItem, extra: { depth?: number; tag?: string; key?: string } = {}) => (
    <SessionRow
      key={extra.key ?? item.session.id}
      testID="session-row"
      title={item.session.title}
      // The folder when it says more than the project's name does.
      detail={extra.depth ? undefined : rowDetail(item).split(" · ").filter((part) => part !== title).join(" · ") || undefined}
      status={glyphStatusOf(item.activityStatus, item.sessionStatus)}
      age={rowAge(item, now)}
      depth={extra.depth}
      tag={extra.tag}
      running={item.runningWorkCount || undefined}
      newPages={item.pageCount ? newPagesOf(item, pagesSeen.get(machine, item.session.id), pagesSeen.since) : 0}
      onPress={() => router.push(`/s/${machine}/${item.session.id}`)}
      onLongPress={() => actions.open(machine, item)}
    />
  );

  const group = (g: ProjectGroup) => {
    if (g.children.length === 0) return row(g.root);
    const expanded = open.has(g.key);
    const shown = expanded ? g.children : g.children.slice(0, SHOWN);
    return (
      <SessionGroup testID="session-group" hidden={g.children.length - shown.length} onMore={() => setOpen(new Set([...open, g.key]))}>
        {row(g.root, { tag: childrenSummary(g.children) })}
        <View style={{ height: 1, backgroundColor: color.border }} />
        {/* The card's first row already says how many were started: only a fork says what it is. */}
        {shown.map((child) => row(child.item, { depth: child.depth, tag: child.kind === "started" ? undefined : lineageKindLabel(child.kind), key: `${g.key}:${child.item.session.id}` }))}
      </SessionGroup>
    );
  };

  return (
    <PanelPage
      bar={
        <View style={{ paddingHorizontal: 8, paddingRight: 18, paddingVertical: 2, flexDirection: "row", alignItems: "center", justifyContent: "space-between" }}>
          <Pressable testID="project-back" accessibilityRole="button" accessibilityLabel="Projects" hitSlop={8}
            onPress={() => (router.canGoBack() ? router.back() : router.replace("/"))}
            style={{ minHeight: 44, flexDirection: "row", alignItems: "center", gap: 2, paddingRight: 8 }}>
            <Icon name="back" size={20} color={color.accentText} />
            <Text size={14.5} weight="medium" tone="accent">Projects</Text>
          </Pressable>
          <Button
            label="New session" icon="plus" variant="primary" size="sm" testID="project-new-session"
            onPress={() => router.push({ pathname: "/new", params: { machine, project, projectName: title } })}
          />
        </View>
      }
    >
      <SectionList
        testID="project-sessions"
        sections={sections.map((section) => ({ key: section.key, label: section.label, data: section.groups }))}
        keyExtractor={(g) => g.key}
        stickySectionHeadersEnabled={false}
        ListHeaderComponent={
          <Heading title={title}>
            <View style={{ flexDirection: "row", flexWrap: "wrap", alignItems: "center", columnGap: 10, rowGap: 4 }}>
              {machineName ? <Text size={12.5} tone="muted" numberOfLines={1}>{machineName}</Text> : null}
              <Text size={12.5} tone="muted">{count} {count === 1 ? "session" : "sessions"}</Text>
              {working ? (
                <View style={{ flexDirection: "row", alignItems: "center", gap: 5 }}>
                  <StatusGlyph status="working" size={9} />
                  <Text size={12.5} tone="running">{working} working</Text>
                </View>
              ) : null}
            </View>
            {pendingProject ? (
              <View style={{ gap: 8 }}>
                <Notice
                  testID="pending-project-notice" tone={pendingProject.state === "failed" ? "error" : "warning"}
                  lead={pendingLabel(pendingProject, machineName || "its machine", connected)}
                  rest={pendingProject.state === "failed" ? "Try again, or remove it." : `It's kept on this phone, and made on ${machineName || "its machine"} as soon as the phone can reach it. Sessions you start here wait for it.`}
                />
                <View style={{ flexDirection: "row", gap: 8 }}>
                  {pendingProject.state === "failed" ? <Button testID="pending-project-try-again" label="Try again" icon="reload" variant="primary" size="sm" onPress={() => projectOutbox.retry(pendingProject.id)} /> : null}
                  {pendingProject.state !== "creating" ? (
                    <Button testID="pending-project-remove" label="Remove" icon="trash" variant="danger" size="sm"
                      onPress={() => { if (projectOutbox.remove(pendingProject.id)) router.canGoBack() ? router.back() : router.replace("/"); }} />
                  ) : null}
                </View>
              </View>
            ) : null}
            {pendingSessions.map((s) => (
              <View key={s.id} style={{ marginHorizontal: -16 }}>
                <PendingSessionRow
                  testID="pending-session-row" title={s.title || s.text} state={s.state === "starting" ? "busy" : s.state}
                  status={pendingSessionLabel(s, machineName || "its machine", connected)}
                  onPress={() => setPickedSession(s.id)}
                />
              </View>
            ))}
            {error ? (
              <View style={{ flexDirection: "row", alignItems: "center", gap: 8 }}>
                <Text size={13} tone="error" style={{ flex: 1 }}>{error}</Text>
                <Button testID="project-retry" label="Try again" variant="secondary" size="sm" onPress={retry} />
              </View>
            ) : null}
          </Heading>
        }
        contentContainerStyle={{ paddingBottom: 24 }}
        renderSectionHeader={({ section }) => <SectionHeader label={section.label} count={section.data.length} />}
        renderItem={({ item }) => group(item)}
        ListEmptyComponent={loading ? <Text tone="muted" style={{ padding: 16 }}>Loading…</Text> : pendingSessions.length ? undefined : <EmptyState title="No sessions yet" body="Sessions you start in this project show up here." action={{ label: "New session", onPress: () => router.push({ pathname: "/new", params: { machine, project, projectName: title } }) }} />}
      />
      <PendingSheet
        testID="pending-session-sheet" open={!!picked} onClose={() => setPickedSession(null)}
        title={picked?.state === "failed" ? "Session not started" : "Session waiting to start"}
        name={picked?.text ?? ""} failed={picked?.state === "failed"} reason={picked?.error}
        waiting={picked?.pendingProjectId ? "It starts once its project is made." : `It's kept on this phone, and starts on ${machineName || "its machine"} as soon as the phone can reach it.`}
        onTryAgain={() => { if (picked) sessionOutbox.retry(picked.id); setPickedSession(null); }}
        onRemove={() => { if (picked) sessionOutbox.remove(picked.id); setPickedSession(null); }}
      />
      {actions.sheet}
    </PanelPage>
  );
}
