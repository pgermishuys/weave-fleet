// A session's Sessions view: what it has running (subagents, and the sessions it started that are working or waiting on
// you), the sessions it started or forked, the subagents that ended, and the session it came from. The desktop's Agents
// tab reads the same lists (buildAgentsLineage).
import { router } from "expo-router";
import { useMemo } from "react";
import { ScrollView, View } from "react-native";
import { buildAgentsLineage, lineageKindLabel, lineageOf, lineageParentNote, type AgentRow, type AgentRowState } from "@fleet/lib/session-lineage";
import type { RunningWorkItem } from "@fleet/lib/running-work";
import { formatRelative } from "@fleet/lib/format";
import { sessionUpdatedAt } from "@fleet/lib/needs-you";
import type { SessionListItem } from "~/fleet/api";
import { EmptyState, SectionHeader, SessionRow, glyphStatusOf, type GlyphStatus } from "~/kit";

/** "started this session" → "Started this session". */
const sentence = (text: string) => text.charAt(0).toUpperCase() + text.slice(1);

const GLYPH: Record<AgentRowState, GlyphStatus> = { running: "working", waiting: "needs-you", idle: "idle", done: "done", failed: "error", stopped: "idle" };

/** How many rows the bar's badge counts: what runs now. */
export function runningCount(sessionId: string, sessions: readonly SessionListItem[], work: readonly RunningWorkItem[]): number {
  return buildAgentsLineage(sessionId, sessions, work).running.length;
}

export function SessionLineage({ machineId, sessionId, sessions, work, now }: {
  machineId: string; sessionId: string; sessions: readonly SessionListItem[]; work: readonly RunningWorkItem[]; now: number;
}) {
  const lineage = useMemo(() => buildAgentsLineage(sessionId, sessions, work), [sessionId, sessions, work]);
  const self = sessions.find((item) => item.session.id === sessionId);
  const link = self ? lineageOf(self) : null;
  const parent = link ? sessions.find((item) => item.session.id === link.parentId) : undefined;
  const open = (id: string) => router.push(`/s/${machineId}/${id}`);

  const row = (r: AgentRow) => {
    const age = r.session ? formatRelative(sessionUpdatedAt(r.session), { now, compact: true })
      : r.work ? formatRelative(r.work.endedAt ?? r.work.startedAt, { now, compact: true }) : undefined;
    const target = r.sessionId;
    return (
      <SessionRow
        key={r.key} testID="lineage-row" title={r.name} detail={r.task ?? undefined} status={GLYPH[r.state]} age={age}
        // "Started" is what the section already says; a subagent, a fork or a task says what it is.
        tag={r.kind === "task" ? "task" : r.kind === "started" ? undefined : lineageKindLabel(r.kind)}
        running={r.session?.runningWorkCount || undefined}
        onPress={target ? () => open(target) : () => {}}
      />
    );
  };

  const empty = !lineage.running.length && !lineage.started.length && !lineage.earlier.length && !parent;
  if (empty) {
    return <EmptyState title="Nothing started from here" body="Subagents this session runs, and sessions its agent starts, show up here." />;
  }
  return (
    <ScrollView testID="lineage" contentContainerStyle={{ paddingBottom: 16 }}>
      {lineage.running.length ? <View><SectionHeader label="Running" count={lineage.running.length} />{lineage.running.map(row)}</View> : null}
      {lineage.started.length ? <View><SectionHeader label="Started by this session" count={lineage.started.length} />{lineage.started.map(row)}</View> : null}
      {lineage.earlier.length ? <View><SectionHeader label="Earlier" count={lineage.earlier.length} />{lineage.earlier.map(row)}</View> : null}
      {parent && link ? (
        <View>
          <SectionHeader label="Came from" />
          <SessionRow
            testID="lineage-parent" title={parent.session.title} detail={sentence(lineageParentNote(link.kind))}
            status={glyphStatusOf(parent.activityStatus, parent.sessionStatus)} age={formatRelative(sessionUpdatedAt(parent), { now, compact: true })}
            onPress={() => open(parent.session.id)}
          />
        </View>
      ) : null}
    </ScrollView>
  );
}
