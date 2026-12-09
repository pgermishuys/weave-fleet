// A session's Usage view: what it has cost (a list-price estimate, as Analytics says), its tokens, how long it has run,
// how full its context is and, when the machine can say, what fills it.
import { useEffect, useState } from "react";
import { RefreshControl, ScrollView, View } from "react-native";
import { contextPercent, contextTone, type SessionContextUsage } from "@fleet/lib/context-usage";
import { contextSegments, type ContextBreakdown, type ContextPartKey } from "@fleet/lib/context-breakdown";
import type { AccumulatedMessage } from "@fleet/lib/client-types";
import { formatCount, formatDuration, formatMoney, formatTokens } from "@fleet/lib/format";
import { manager } from "~/fleet/hooks";
import type { SessionListItem } from "~/fleet/api";
import { Card, SectionHeader, Text } from "~/kit";
import { useTheme } from "~/theme";

/** How the session's time and turns read from its messages: first message to last, and how many times you wrote. */
export function usageFromMessages(messages: readonly AccumulatedMessage[]): { ranMs: number | null; turns: number; modelId: string | null } {
  const times = messages.map((m) => m.createdAt).filter((t): t is number => typeof t === "number" && t > 0);
  const ranMs = times.length > 1 ? Math.max(...times) - Math.min(...times) : null;
  const turns = messages.filter((m) => m.role === "user").length;
  const modelId = [...messages].reverse().find((m) => m.role === "assistant" && m.modelID)?.modelID ?? null;
  return { ranMs, turns, modelId };
}

function Stat({ label, value, mono }: { label: string; value: string; mono?: boolean }) {
  return (
    <Card style={{ flex: 1, minWidth: 140, gap: 2, padding: 11 }}>
      <Text size={12} tone="muted">{label}</Text>
      <Text size={mono ? 14 : 19} weight="semibold" mono={mono} numberOfLines={1}>{value}</Text>
    </Card>
  );
}

export function SessionUsage({ machineId, sessionId, item, context, messages }: {
  machineId: string; sessionId: string; item: SessionListItem | undefined; context: SessionContextUsage | null; messages: readonly AccumulatedMessage[];
}) {
  const { color } = useTheme();
  const [breakdown, setBreakdown] = useState<ContextBreakdown | null>(null);
  const [refreshing, setRefreshing] = useState(false);
  const load = () => manager.apiFor(machineId)?.contextBreakdown(sessionId).then(setBreakdown) ?? Promise.resolve();
  // Read when the view opens (and on pull), as the desktop reads it when its popover opens: nothing in the background.
  useEffect(() => void load(), [machineId, sessionId]);

  const { ranMs, turns, modelId } = usageFromMessages(messages);
  const percent = contextPercent(context);
  const tone = contextTone(percent);
  const meter = tone === "danger" ? color.error : tone === "warn" ? color.waiting : color.accent;
  const PART: Record<ContextPartKey | "free", string> = { setup: color.queued, user: color.accent, agent: color.complete, tools: color.waiting, summary: color.muted, free: color.tint9 };
  const segments = breakdown ? contextSegments(breakdown) : [];
  const items = breakdown?.items ?? [];

  return (
    <ScrollView
      testID="usage" contentContainerStyle={{ padding: 12, gap: 10, paddingBottom: 24 }}
      refreshControl={<RefreshControl refreshing={refreshing} tintColor={color.muted} onRefresh={() => { setRefreshing(true); void load().finally(() => setRefreshing(false)); }} />}
    >
      <View style={{ flexDirection: "row", flexWrap: "wrap", gap: 8 }}>
        <Stat label="Cost (list price)" value={item?.totalCost != null ? formatMoney(item.totalCost) : "—"} />
        <Stat label="Tokens" value={item?.totalTokens != null ? formatTokens(item.totalTokens) : "—"} />
        <Stat label="First to last message" value={ranMs !== null ? formatDuration(ranMs) : "—"} />
        <Stat label="Your messages" value={formatCount(turns)} />
      </View>
      {context?.modelId || modelId ? <Stat label="Model" value={context?.modelId ?? modelId ?? ""} mono /> : null}

      <Card testID="usage-context" style={{ gap: 8 }}>
        <View style={{ flexDirection: "row", justifyContent: "space-between", gap: 8 }}>
          <Text weight="semibold">Context</Text>
          <Text size={13} tone="muted">
            {context?.used == null ? (context?.compacting ? "Compacting…" : "Not known yet")
              : context.limit ? `${formatTokens(context.used)} of ${formatTokens(context.limit)} · ${percent}%` : `${formatTokens(context.used)} in use`}
          </Text>
        </View>
        {segments.length ? (
          <View style={{ height: 10, borderRadius: 5, overflow: "hidden", flexDirection: "row", backgroundColor: color.tint9 }}>
            {segments.map((segment) => <View key={segment.key} style={{ width: `${segment.percent}%`, backgroundColor: PART[segment.key] }} />)}
          </View>
        ) : percent !== null ? (
          <View style={{ height: 10, borderRadius: 5, overflow: "hidden", backgroundColor: color.tint9 }}>
            <View style={{ width: `${percent}%`, height: 10, backgroundColor: meter }} />
          </View>
        ) : null}
        {segments.map((segment) => (
          <View key={segment.key} style={{ flexDirection: "row", alignItems: "center", gap: 8 }}>
            <View style={{ width: 9, height: 9, borderRadius: 2, backgroundColor: PART[segment.key] }} />
            <Text size={13} tone="muted" style={{ flex: 1 }}>{segment.name}</Text>
            <Text size={13} style={{ fontVariant: ["tabular-nums"] }}>{segment.estimated ? "about " : ""}{formatTokens(segment.tokens)}</Text>
          </View>
        ))}
        {context?.compactionError ? <Text size={12.5} tone="error">{context.compactionError}</Text> : null}
      </Card>

      {items.length ? (
        <View style={{ marginHorizontal: -12 }}>
          <SectionHeader label="Biggest tool results" />
          {items.slice(0, 8).map((entry) => (
            <View key={`${entry.messageId}:${entry.toolCallId}`} style={{ flexDirection: "row", alignItems: "center", gap: 10, paddingHorizontal: 16, minHeight: 40 }}>
              <Text mono size={12.5} numberOfLines={1} style={{ flex: 1 }}>{entry.count > 1 ? `${entry.label} ×${entry.count}` : entry.label}</Text>
              <Text size={12.5} tone="muted" style={{ fontVariant: ["tabular-nums"] }}>{entry.estimated ? "about " : ""}{formatTokens(entry.tokens)}</Text>
            </View>
          ))}
        </View>
      ) : null}
    </ScrollView>
  );
}
