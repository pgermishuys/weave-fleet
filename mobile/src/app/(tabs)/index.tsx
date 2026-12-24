// The first screen: what needs you across every paired machine, the pinned sessions, then the projects. A project opens
// its sessions (p/[machine]/[project]).
import { router } from "expo-router";
import { useEffect, useState } from "react";
import { Pressable, SectionList, View } from "react-native";
import { manager, projectOutbox, useFleet, usePendingProjects } from "~/fleet/hooks";
import { pendingLabel, type PendingProject } from "~/fleet/project-outbox-core";
import { newPagesOf, pagesSeen, usePagesSeen } from "~/fleet/pages-seen";
import { joinedText, wantingText } from "~/fleet/your-fleet-core";
import { interruptionBanner } from "~/fleet/interruption-core";
import { rowAge, rowDetail } from "~/fleet/session-list";
import { formatRelative } from "@fleet/lib/format";
import type { ProjectEntry } from "~/fleet/projects-core";
import type { SessionEntry } from "~/fleet/session-list";
import { Button, EmptyState, FleetMark, InterruptionBanner, JoinedBanner, PendingProjectRow, ProjectRow, SectionHeader, SessionRow, Sheet, Text, glyphStatusOf } from "~/kit";
import { Heading, PanelPage } from "~/ui/page";
import { useSessionActions } from "~/ui/session-actions";
import { useTheme } from "~/theme";
import type { ConnectionState } from "~/fleet/hub";

export default function Sessions() {
  const { color } = useTheme();
  const { machines, sections, projects, pinned, loading, interrupted, joined, wanting } = useFleet();
  const [cutOff, setCutOff] = useState(false);
  const [stopping, setStopping] = useState(false);
  const banner = interruptionBanner(interrupted);
  // Projects made on the phone that their machine hasn't made yet, at the top of Projects until it has.
  const pendingProjects = usePendingProjects();
  const [pickedPending, setPickedPending] = useState<string | null>(null);
  const picked = pendingProjects.find((p) => p.id === pickedPending && p.state !== "creating");
  const actions = useSessionActions();
  const [now, setNow] = useState(Date.now());
  usePagesSeen();
  useEffect(() => {
    const timer = setInterval(() => setNow(Date.now()), 30_000);
    return () => clearInterval(timer);
  }, []);

  const dotColor = (state: ConnectionState) =>
    state === "connected" ? color.running : state === "signed-out" ? color.error : state === "offline" ? color.muted : color.waiting;

  type Row = { kind: "session"; entry: SessionEntry } | { kind: "project"; project: ProjectEntry } | { kind: "pending"; project: PendingProject };
  const machineOf = (machineId: string) => machines.find((m) => m.machineId === machineId);
  const needsYou = sections.find((section) => section.key === "needs-you")?.data ?? [];
  const rows: { key: string; label: string; count?: number; data: Row[] }[] = [
    { key: "needs-you", label: "Needs you", count: needsYou.length, data: needsYou.map((entry) => ({ kind: "session" as const, entry })) },
    { key: "pinned", label: "Pinned", data: pinned.map((entry) => ({ kind: "session" as const, entry })) },
    { key: "projects", label: "Projects", data: [
      ...pendingProjects.map((project) => ({ kind: "pending" as const, project })),
      ...projects.map((project) => ({ kind: "project" as const, project })),
    ] },
  ].filter((section) => section.data.length > 0);
  const openSession = (entry: SessionEntry) => router.push(`/s/${entry.machineId}/${entry.item.session.id}`);
  return (
    <PanelPage
      bar={
        <View style={{ paddingHorizontal: 18, paddingVertical: 6, flexDirection: "row", alignItems: "center", justifyContent: "space-between" }}>
          <Pressable onLongPress={() => router.push("/kit")} delayLongPress={600} accessibilityLabel="Fleet" testID="fleet-mark" style={{ alignSelf: "flex-start" }}>
            <FleetMark height={22} />
          </Pressable>
          <Button label="New project" icon="plus" variant="primary" size="sm" testID="new-project" onPress={() => router.push("/new-project")} disabled={machines.length === 0} />
        </View>
      }
    >
      <Heading title="Fleet">
        <View style={{ flexDirection: "row", flexWrap: "wrap", alignItems: "center", columnGap: 12 }}>
          {machines.map((m) => (
            <View key={m.machineId} style={{ flexDirection: "row", alignItems: "center", gap: 6, maxWidth: "70%" }}>
              <View style={{ width: 7, height: 7, borderRadius: 4, backgroundColor: dotColor(m.state) }} />
              <Text size={12.5} tone="muted" numberOfLines={1} ellipsizeMode="middle" style={{ flexShrink: 1 }}>{m.machineName}</Text>
            </View>
          ))}
          <Text size={12.5} tone="muted">· {projects.length + pendingProjects.length} {projects.length + pendingProjects.length === 1 ? "project" : "projects"}</Text>
        </View>
      </Heading>
      <SectionList
        testID="sessions"
        sections={rows}
        keyExtractor={(row) => (row.kind === "session" ? row.entry.key : row.kind === "pending" ? `pending:${row.project.id}` : row.project.key)}
        stickySectionHeadersEnabled={false}
        ListHeaderComponent={banner || joined.length > 0 || wanting.length > 0 ? (
          <View>
          {wanting.map((notice) => (
            <JoinedBanner
              key={notice.machineId} testID="wanting-banner" text={wantingText(notice)}
              onPress={() => manager.dismissWanting(notice.machineId)}
              onDismiss={() => manager.dismissWanting(notice.machineId)}
            />
          ))}
          {joined.map((notice) => (
            <JoinedBanner
              key={notice.machineId} testID="joined-banner" text={joinedText(notice)}
              onPress={() => { manager.dismissJoined(notice.machineId); router.push("/machines"); }}
              onDismiss={() => manager.dismissJoined(notice.machineId)}
            />
          ))}
          {banner ? <InterruptionBanner
            testID="interruption-banner" text={banner.text} onPress={() => setCutOff(true)} busy={stopping}
            onStopAll={banner.automatic ? () => { setStopping(true); void manager.stopAutomatic().catch(() => {}).finally(() => setStopping(false)); } : undefined}
          /> : null}
          </View>
        ) : undefined}
        contentContainerStyle={{ paddingBottom: 24 }}
        renderSectionHeader={({ section }) => <SectionHeader label={section.label} count={section.count} />}
        renderItem={({ item: row }) => row.kind === "session" ? (
          <SessionRow
            testID="session-row"
            title={row.entry.item.session.title}
            detail={[row.entry.item.projectName, rowDetail(row.entry.item)].filter(Boolean).join(" · ")}
            status={glyphStatusOf(row.entry.item.activityStatus, row.entry.item.sessionStatus)}
            age={rowAge(row.entry.item, now)}
            machine={machines.length > 1 ? row.entry.machineName : undefined}
            newPages={row.entry.item.pageCount ? newPagesOf(row.entry.item, pagesSeen.get(row.entry.machineId, row.entry.item.session.id), pagesSeen.since) : 0}
            onPress={() => openSession(row.entry)}
            onLongPress={() => actions.open(row.entry.machineId, row.entry.item)}
          />
        ) : row.kind === "pending" ? (
          <PendingProjectRow
            testID="pending-project-row" name={row.project.name} state={row.project.state}
            status={pendingLabel(row.project, machineOf(row.project.machineId)?.machineName ?? "the machine", machineOf(row.project.machineId)?.state === "connected")}
            machine={machines.length > 1 ? machineOf(row.project.machineId)?.machineName : undefined}
            onPress={() => setPickedPending(row.project.id)}
          />
        ) : (
          <ProjectRow
            testID="project-row"
            name={row.project.name}
            needsYou={row.project.needsYou}
            working={row.project.working}
            age={row.project.lastActivity ? formatRelative(row.project.lastActivity, { now, compact: true }) : undefined}
            machine={machines.length > 1 ? row.project.machineName : undefined}
            onPress={() => router.push({ pathname: "/p/[machine]/[project]", params: { machine: row.project.machineId, project: row.project.projectId, name: row.project.name } })}
          />
        )}
        ListEmptyComponent={loading ? undefined : <EmptyState title="No projects yet" body="A project groups the sessions for one piece of work." action={machines.length ? { label: "New project", onPress: () => router.push("/new-project") } : undefined} />}
      />
      <Sheet open={cutOff && interrupted.length > 0} onClose={() => setCutOff(false)} title="Cut off by the restart" testID="interrupted-sheet">
        <View style={{ marginHorizontal: -16 }}>
          {interrupted.map((entry) => (
            <SessionRow
              key={entry.key} testID="interrupted-row" title={entry.item.session.title}
              detail={entry.interruption.auto ? "Fleet is continuing this" : entry.interruption.waiting ? "Question lost" : rowDetail(entry.item)}
              status="idle" age={rowAge(entry.item, now)} machine={machines.length > 1 ? entry.machineName : undefined}
              onPress={() => { setCutOff(false); router.push(`/s/${entry.machineId}/${entry.item.session.id}`); }}
            />
          ))}
        </View>
      </Sheet>
      <Sheet open={!!picked} onClose={() => setPickedPending(null)} title={picked?.state === "failed" ? "Project not created" : "Project waiting to be created"} testID="pending-project-sheet">
        {picked ? (
          <View style={{ gap: 14 }}>
            {picked.state === "failed" ? (
              <Text tone="error" size={14}>{picked.error ?? "The machine didn't make it."}</Text>
            ) : (
              <Text tone="muted" size={14}>It's kept on this phone, and made on {machineOf(picked.machineId)?.machineName ?? "its machine"} as soon as the phone can reach it.</Text>
            )}
            <Text weight="semibold">{picked.name}</Text>
            <View style={{ gap: 8 }}>
              {picked.state === "failed" ? <Button testID="pending-project-try-again" label="Try again" icon="reload" variant="primary" onPress={() => { setPickedPending(null); projectOutbox.retry(picked.id); }} /> : null}
              <Button testID="pending-project-remove" label="Remove" icon="trash" variant="danger" onPress={() => { setPickedPending(null); projectOutbox.remove(picked.id); }} />
            </View>
          </View>
        ) : null}
      </Sheet>
      {actions.sheet}
    </PanelPage>
  );
}
