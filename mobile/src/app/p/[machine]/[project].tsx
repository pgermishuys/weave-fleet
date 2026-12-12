// One project: the sessions the user started, in Needs you, Working and Recent, each with the sessions its agents
// started nested under it in a card.
import { router, useLocalSearchParams } from "expo-router";
import { useEffect, useMemo, useState } from "react";
import { Pressable, SectionList, View } from "react-native";
import { lineageKindLabel } from "@fleet/lib/session-lineage";
import type { SessionListItem } from "~/fleet/api";
import { manager, useFleet, useProjectSessions } from "~/fleet/hooks";
import { newPagesOf, pagesSeen, usePagesSeen } from "~/fleet/pages-seen";
import { childrenSummary, projectSections, type ProjectGroup } from "~/fleet/projects-core";
import { rowAge, rowDetail } from "~/fleet/session-list";
import { Button, EmptyState, Icon, SectionHeader, SessionGroup, SessionRow, StatusGlyph, Text, glyphStatusOf } from "~/kit";
import { Heading, PanelPage } from "~/ui/page";
import { useSessionActions } from "~/ui/session-actions";
import { useTheme } from "~/theme";

/** How many of a group's sessions show before "N more". */
const SHOWN = 5;

export default function Project() {
  const { machine, project, name } = useLocalSearchParams<{ machine: string; project: string; name?: string }>();
  const { color } = useTheme();
  const { machines, projects } = useFleet();
  const { items, loading, error, retry } = useProjectSessions(machine, project);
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
  const working = entry?.working ?? 0;
  const count = sections.reduce((n, section) => n + section.groups.length, 0);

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
        ListEmptyComponent={loading ? <Text tone="muted" style={{ padding: 16 }}>Loading…</Text> : <EmptyState title="No sessions yet" body="Sessions you start in this project show up here." action={{ label: "New session", onPress: () => router.push({ pathname: "/new", params: { machine, project, projectName: title } }) }} />}
      />
      {actions.sheet}
    </PanelPage>
  );
}
