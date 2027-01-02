import type { ReactNode } from "react";
import { ActivityIndicator, Pressable, View } from "react-native";
import { useTheme } from "~/theme";
import { Button, Card } from "./controls";
import { StatusGlyph, type GlyphStatus } from "./glyph";
import { Icon, type IconName } from "./icons";
import { Sheet } from "./sheet";
import { alpha, Text } from "./text";

/**
 * `newPages`: pages the agent showed since the phone last opened the session's Pages, as an accent chip. `depth` indents
 * a session another one started (1 under its parent, 2 under that one, …), `tag` says how it came ("started", "fork"),
 * `running` counts the work its agent left running (subagents, shells).
 */
export function SessionRow({ title, detail, status, age, machine, newPages, depth = 0, tag, running, onPress, onLongPress, testID }: {
  title: string; detail?: string; status: GlyphStatus; age?: string; machine?: string; newPages?: number;
  depth?: number; tag?: string; running?: number;
  onPress: () => void; onLongPress?: () => void; testID?: string;
}) {
  const { color } = useTheme();
  const quiet = status === "idle" || status === "done";
  const pagesLabel = newPages === 1 ? "1 new page" : `${newPages} new pages`;
  const label = [title, newPages ? pagesLabel : "", running ? `${running} running` : "", tag ?? ""].filter(Boolean).join(", ");
  return (
    <Pressable
      onPress={onPress} onLongPress={onLongPress} testID={testID} accessibilityRole="button" accessibilityLabel={label}
      // TalkBack and VoiceOver reach the long press as an action of its own.
      accessibilityActions={onLongPress ? [{ name: "longpress", label: "Pin, rename or archive" }] : undefined}
      onAccessibilityAction={(e) => { if (e.nativeEvent.actionName === "longpress") onLongPress?.(); }}
      style={({ pressed }) => ({
        minHeight: depth ? 50 : 56, paddingLeft: 16 + Math.min(depth, 3) * 16, paddingRight: 16, paddingVertical: depth ? 7 : 9, flexDirection: "row", gap: 11, alignItems: "flex-start",
        backgroundColor: pressed ? color.tint5 : "transparent",
      })}
    >
      <View style={{ width: 12, height: 21, alignItems: "center", justifyContent: "center" }}><StatusGlyph status={status} size={10} /></View>
      <View style={{ flex: 1, gap: 2 }}>
        <View style={{ flexDirection: "row", alignItems: "center", gap: 8 }}>
          <Text weight="medium" numberOfLines={1} style={{ flex: 1, color: quiet ? color.muted : color.rowText }}>{title}</Text>
          {age ? <Text size={12} tone="muted" style={{ fontVariant: ["tabular-nums"] }}>{age}</Text> : null}
        </View>
        {detail || machine || newPages || running || tag ? (
          <View style={{ flexDirection: "row", alignItems: "center", gap: 7 }}>
            {running ? (
              <View testID="running-work" style={{ height: 18, paddingHorizontal: 7, borderRadius: 9, backgroundColor: alpha(color.running, 0.14), flexDirection: "row", alignItems: "center", gap: 4 }}>
                <StatusGlyph status="working" size={8} />
                <Text size={11} weight="medium" tone="running">{running}</Text>
              </View>
            ) : null}
            {tag ? <Text size={10.5} weight="semibold" tone="muted" style={{ letterSpacing: 0.5, textTransform: "uppercase" }}>{tag}</Text> : null}
            {newPages ? (
              <View testID="new-pages" style={{ height: 18, paddingHorizontal: 7, borderRadius: 9, backgroundColor: color.accentDim, flexDirection: "row", alignItems: "center", gap: 4 }}>
                <Icon name="page" size={11} color={color.accent} />
                <Text size={11} tone="accent">{pagesLabel}</Text>
              </View>
            ) : null}
            {detail ? <Text size={12.5} tone="muted" numberOfLines={1} style={{ flexShrink: 1 }}>{detail}</Text> : null}
            {machine ? (
              <View style={{ height: 18, paddingHorizontal: 7, borderRadius: 9, backgroundColor: color.tint5, justifyContent: "center" }}>
                <Text size={11} tone="muted">{machine}</Text>
              </View>
            ) : null}
          </View>
        ) : null}
      </View>
    </Pressable>
  );
}

export function PermissionCard({ title, session, machine, age, command, alwaysLabel, onAllow, onDeny, onAlways, busy, testID }: {
  title: string; session?: string; machine?: string; age?: string; command?: string; alwaysLabel?: string;
  onAllow: () => void; onDeny: () => void; onAlways?: () => void; busy?: boolean; testID?: string;
}) {
  const { color } = useTheme();
  return (
    <Card tone="waiting" testID={testID}>
      <View style={{ flexDirection: "row", alignItems: "center", gap: 8 }}>
        <Icon name="shield" size={17} color={color.waiting} />
        <Text weight="semibold" numberOfLines={1} style={{ flex: 1 }}>{title}</Text>
        {machine ? <Text size={11.5} tone="muted">{machine}</Text> : null}
        {age ? <Text size={12} tone="muted">{age}</Text> : null}
      </View>
      {session ? <Text size={14} weight="medium" numberOfLines={2}>{session}</Text> : null}
      {command ? (
        <View style={{ padding: 10, borderRadius: 7, backgroundColor: color.panel, borderWidth: 1, borderColor: color.border }}>
          <Text mono size={12.5} numberOfLines={4} selectable>{"$ " + command}</Text>
        </View>
      ) : null}
      <View style={{ flexDirection: "row", gap: 8 }}>
        <Button label="Allow once" variant="primary" onPress={onAllow} loading={busy} style={{ flex: 1 }} testID="allow" />
        <Button label="Deny" onPress={onDeny} disabled={busy} style={{ flex: 1 }} testID="deny" />
      </View>
      {onAlways ? (
        <Pressable onPress={onAlways} disabled={busy} accessibilityRole="button" style={{ minHeight: 44, justifyContent: "center", marginTop: -8, opacity: busy ? 0.45 : 1 }}>
          <Text size={13} tone="muted" style={{ textAlign: "center" }}>{alwaysLabel ?? "Don't ask again"}</Text>
        </Pressable>
      ) : null}
    </Card>
  );
}

export function QuestionCard({ question, options, onAnswer, busy }: {
  question: string; options: { label: string; description?: string }[]; onAnswer: (label: string) => void; busy?: boolean;
}) {
  const { color, radius } = useTheme();
  return (
    <Card tone="waiting">
      <View style={{ flexDirection: "row", alignItems: "flex-start", gap: 8 }}>
        <View style={{ paddingTop: 6 }}><StatusGlyph status="needs-you" size={10} /></View>
        <Text weight="semibold" style={{ flex: 1 }}>{question}</Text>
      </View>
      {options.map((o) => (
        <Pressable
          key={o.label} onPress={() => onAnswer(o.label)} disabled={busy} accessibilityRole="button" accessibilityLabel={o.label}
          style={({ pressed }) => ({
            minHeight: 44, paddingHorizontal: 12, paddingVertical: 8, borderRadius: radius.button, borderWidth: 1, borderColor: color.border,
            backgroundColor: pressed ? color.tint9 : color.panel, opacity: busy ? 0.45 : 1, justifyContent: "center", gap: 1,
          })}
        >
          <Text weight="medium" size={14.5}>{o.label}</Text>
          {o.description ? <Text size={12.5} tone="muted">{o.description}</Text> : null}
        </Pressable>
      ))}
    </Card>
  );
}

/**
 * A session the user started with the sessions its agents started under it, as one card. `children` are the rows;
 * past `shown` of them the card folds the rest behind "N more", and `onMore` opens them.
 */
export function SessionGroup({ children, hidden, onMore, testID }: { children: ReactNode; hidden?: number; onMore?: () => void; testID?: string }) {
  const { color, radius } = useTheme();
  return (
    <View testID={testID} style={{ marginHorizontal: 10, marginVertical: 5, borderRadius: radius.card, borderWidth: 1, borderColor: color.border, backgroundColor: color.card, overflow: "hidden" }}>
      {children}
      {hidden && onMore ? (
        <Pressable onPress={onMore} accessibilityRole="button" testID="group-more" style={({ pressed }) => ({ minHeight: 40, paddingHorizontal: 16, justifyContent: "center", backgroundColor: pressed ? color.tint5 : "transparent" })}>
          <Text size={13} tone="accent">{hidden === 1 ? "1 more" : `${hidden} more`}</Text>
        </Pressable>
      ) : null}
    </View>
  );
}

/** A project in the Projects list: what needs you and what's working in it, and when something last changed. */
export function ProjectRow({ name, needsYou, working, age, machine, onPress, testID }: {
  name: string; needsYou?: number; working?: number; age?: string; machine?: string; onPress: () => void; testID?: string;
}) {
  const { color } = useTheme();
  const label = [name, needsYou ? `${needsYou} needs you` : "", working ? `${working} working` : "", machine ?? ""].filter(Boolean).join(", ");
  return (
    <Pressable
      onPress={onPress} testID={testID} accessibilityRole="button" accessibilityLabel={label}
      style={({ pressed }) => ({ minHeight: 60, paddingHorizontal: 16, paddingVertical: 10, flexDirection: "row", gap: 12, alignItems: "center", backgroundColor: pressed ? color.tint5 : "transparent" })}
    >
      <View style={{ width: 34, height: 34, borderRadius: 9, backgroundColor: color.accentDim, alignItems: "center", justifyContent: "center" }}>
        <Text size={15} weight="semibold" tone="accent">{name.slice(0, 1).toUpperCase()}</Text>
      </View>
      <View style={{ flex: 1, gap: 3 }}>
        <Text size={15.5} weight="semibold" numberOfLines={1}>{name}</Text>
        {needsYou || working || machine ? (
          <View style={{ flexDirection: "row", flexWrap: "wrap", alignItems: "center", gap: 6 }}>
            {needsYou ? (
              <View style={{ height: 20, paddingHorizontal: 7, borderRadius: 10, backgroundColor: alpha(color.waiting, 0.14), flexDirection: "row", alignItems: "center", gap: 5 }}>
                <StatusGlyph status="needs-you" size={8} />
                <Text size={11.5} weight="medium" tone="waiting">{needsYou} needs you</Text>
              </View>
            ) : null}
            {working ? (
              <View style={{ height: 20, paddingHorizontal: 7, borderRadius: 10, backgroundColor: alpha(color.running, 0.14), flexDirection: "row", alignItems: "center", gap: 5 }}>
                <StatusGlyph status="working" size={8} />
                <Text size={11.5} weight="medium" tone="running">{working} working</Text>
              </View>
            ) : null}
            {machine ? <Text size={12} tone="muted" numberOfLines={1}>{machine}</Text> : null}
          </View>
        ) : null}
      </View>
      {age ? <Text size={12} tone="muted" style={{ fontVariant: ["tabular-nums"] }}>{age}</Text> : null}
      <Icon name="chevron-right" size={16} color={color.muted} />
    </Pressable>
  );
}

/** Where something made on the phone is: waiting to go, on its way (`busy`), or refused. */
export type PendingState = "waiting" | "busy" | "failed";

function PendingRow({ title, status, state, machine, mark, hint, onPress, testID }: {
  title: string; status: string; state: PendingState; machine?: string; mark: ReactNode; hint: string; onPress: () => void; testID?: string;
}) {
  const { color } = useTheme();
  const failed = state === "failed";
  return (
    <Pressable
      onPress={onPress} testID={testID} accessibilityRole="button" accessibilityLabel={[title, status, machine ?? ""].filter(Boolean).join(", ")}
      accessibilityHint={hint}
      style={({ pressed }) => ({ minHeight: 60, paddingHorizontal: 16, paddingVertical: 10, flexDirection: "row", gap: 12, alignItems: "center", backgroundColor: pressed ? color.tint5 : "transparent" })}
    >
      <View style={{ opacity: failed ? 1 : 0.75 }}>{mark}</View>
      <View style={{ flex: 1, gap: 3 }}>
        <Text size={15.5} weight="semibold" numberOfLines={1} style={{ opacity: failed ? 1 : 0.75 }}>{title}</Text>
        <View style={{ flexDirection: "row", alignItems: "center", gap: 5 }}>
          {state === "busy" ? <ActivityIndicator size="small" color={color.muted} style={{ transform: [{ scale: 0.6 }] }} /> : <Icon name={failed ? "alert" : "send"} size={12} color={failed ? color.error : color.muted} />}
          <Text size={12} tone={failed ? "error" : "muted"} numberOfLines={2} style={{ flexShrink: 1 }}>{status}{machine ? ` · ${machine}` : ""}</Text>
        </View>
      </View>
    </Pressable>
  );
}

/**
 * A project made on the phone that its machine hasn't made yet: dimmed, with a dashed mark, and a line that says where
 * it is ("Waiting for studio", "Creating…", "Not created: …"). Tapping it opens it: sessions started there wait for it.
 */
export function PendingProjectRow({ name, status, state, machine, onPress, testID }: {
  name: string; status: string; state: PendingState; machine?: string; onPress: () => void; testID?: string;
}) {
  const { color } = useTheme();
  return (
    <PendingRow
      title={name} status={status} state={state} machine={machine} onPress={onPress} testID={testID} hint="Opens the project"
      mark={(
        <View style={{ width: 34, height: 34, borderRadius: 9, borderWidth: 1, borderStyle: "dashed", borderColor: state === "failed" ? color.error : color.border, alignItems: "center", justifyContent: "center" }}>
          <Text size={15} weight="semibold" tone="muted">{name.slice(0, 1).toUpperCase()}</Text>
        </View>
      )}
    />
  );
}

/**
 * A session started on the phone that its machine hasn't started yet, under its first message: "Waiting for
 * GEORGE-DESKTOP", "Starting…", then it's the session's own row. Tapping it offers Try again and Remove.
 */
export function PendingSessionRow({ title, status, state, detail, onPress, testID }: {
  title: string; status: string; state: PendingState; detail?: string; onPress: () => void; testID?: string;
}) {
  const { color } = useTheme();
  return (
    <PendingRow
      title={title} status={status} state={state} machine={detail} onPress={onPress} testID={testID}
      hint={state === "failed" ? "Try again or remove it" : "Remove it"}
      mark={<View style={{ width: 12, height: 12, margin: 11, borderRadius: 6, borderWidth: 1.5, borderStyle: "dashed", borderColor: state === "failed" ? color.error : color.muted }} />}
    />
  );
}

/** What you can do with something still waiting to be made: try a refused one again, or remove it. */
export function PendingSheet({ open, onClose, title, name, failed, reason, waiting, onTryAgain, onRemove, testID }: {
  open: boolean; onClose: () => void; title: string; name: string; failed: boolean; reason?: string | null;
  /** What happens to it, while it waits. */
  waiting: string;
  onTryAgain: () => void; onRemove: () => void; testID?: string;
}) {
  return (
    <Sheet open={open} onClose={onClose} title={title} testID={testID}>
      <View style={{ gap: 14 }}>
        {failed ? <Text tone="error" size={14}>{reason || "The machine didn't take it."}</Text> : <Text tone="muted" size={14}>{waiting}</Text>}
        <Text weight="semibold" numberOfLines={4}>{name}</Text>
        <View style={{ gap: 8 }}>
          {failed ? <Button testID="pending-try-again" label="Try again" icon="reload" variant="primary" onPress={onTryAgain} /> : null}
          <Button testID="pending-remove" label="Remove" icon="trash" variant="danger" onPress={onRemove} />
        </View>
      </View>
    </Sheet>
  );
}

export interface SessionTab<T extends string> {
  value: T;
  label: string;
  icon: IconName;
  /** A count on the icon: new pages, sessions running. */
  badge?: number;
  /** The badge's colour: accent for something new, running for work going on. */
  badgeTone?: "accent" | "running" | "waiting";
}

/** A session's own bottom bar, in place of the app's tabs: Chat, Canvas, Terminal, Usage, Sessions. */
export function SessionTabBar<T extends string>({ tabs, value, onChange, bottomInset = 0 }: {
  tabs: SessionTab<T>[]; value: T; onChange: (value: T) => void; bottomInset?: number;
}) {
  const { color, scheme } = useTheme();
  // White reads on the accent; the green and amber need dark numerals (the darkest ink each scheme has).
  const ink = (tone: SessionTab<T>["badgeTone"]) => (!tone || tone === "accent" ? color.onAccent : scheme === "dark" ? color.chrome : color.text);
  return (
    <View accessibilityRole="tablist" style={{ flexDirection: "row", paddingBottom: bottomInset, backgroundColor: color.panel, borderTopWidth: 1, borderTopColor: color.border }}>
      {tabs.map((tab) => {
        const on = tab.value === value;
        const tint = on ? color.accent : color.muted;
        return (
          <Pressable
            key={tab.value} testID={`view-${tab.value}`} onPress={() => onChange(tab.value)} accessibilityRole="tab"
            accessibilityState={{ selected: on }} accessibilityLabel={tab.badge ? `${tab.label}, ${tab.badge}` : tab.label}
            style={{ flex: 1, minHeight: 56, alignItems: "center", justifyContent: "center", gap: 3 }}
          >
            <View>
              <Icon name={tab.icon} size={22} color={tint} />
              {tab.badge ? (
                <View style={{ position: "absolute", top: -5, left: 13, minWidth: 16, height: 16, paddingHorizontal: 4, borderRadius: 8, alignItems: "center", justifyContent: "center", backgroundColor: color[tab.badgeTone ?? "accent"] }}>
                  <Text size={10} weight="semibold" style={{ color: ink(tab.badgeTone) }}>{tab.badge > 99 ? "99+" : tab.badge}</Text>
                </View>
              ) : null}
            </View>
            <Text size={11} weight={on ? "semibold" : "medium"} tone={on ? "accent" : "muted"}>{tab.label}</Text>
          </Pressable>
        );
      })}
    </View>
  );
}
