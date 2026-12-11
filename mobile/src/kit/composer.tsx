import type { ReactNode } from "react";
import { ActivityIndicator, Pressable, TextInput, View } from "react-native";
import { useTheme } from "~/theme";
import { StatusGlyph } from "./glyph";
import { Button } from "./controls";
import { Icon } from "./icons";
import { Sheet } from "./sheet";
import { Text } from "./text";

export function Composer({ value, onChangeText, onSend, placeholder = "Message", sending, working, machine, model, disabled, chip, sendDisabled, autoFocus }: {
  value: string; onChangeText: (text: string) => void; onSend: () => void; placeholder?: string;
  sending?: boolean; working?: boolean; machine?: string; model?: string; disabled?: boolean;
  /** Replaces the machine and model text in the toolbar: a tappable chip. */
  chip?: ReactNode;
  /** Send is off, but the box still takes text. */
  sendDisabled?: boolean;
  autoFocus?: boolean;
}) {
  const { color, font, radius } = useTheme();
  const canSend = !disabled && !sendDisabled && !sending && value.trim().length > 0;
  return (
    <View style={{
      borderWidth: 1, borderColor: color.tint9, borderRadius: radius.panel, backgroundColor: color.card,
      paddingHorizontal: 12, paddingTop: 8, paddingBottom: 6, gap: 2, opacity: disabled ? 0.5 : 1,
    }}>
      {working ? (
        <View style={{ flexDirection: "row", alignItems: "center", gap: 8, paddingTop: 2 }}>
          <StatusGlyph status="working" size={10} />
          <Text size={12.5} tone="muted">Working</Text>
        </View>
      ) : null}
      <TextInput
        testID="composer" value={value} onChangeText={onChangeText} placeholder={placeholder} placeholderTextColor={color.muted}
        editable={!disabled} multiline autoFocus={autoFocus}
        style={{ color: color.text, fontFamily: font.regular, fontSize: 16, minHeight: 40, maxHeight: 140, paddingTop: 8, paddingBottom: 6, textAlignVertical: "top" }}
      />
      <View style={{ flexDirection: "row", alignItems: "center", gap: 6 }}>
        <Pressable accessibilityRole="button" accessibilityLabel="Attach" style={{ width: 44, height: 44, marginLeft: -12, alignItems: "center", justifyContent: "center" }}>
          <Icon name="paperclip" size={18} color={color.muted} />
        </Pressable>
        <View style={{ flex: 1, flexDirection: "row", alignItems: "center", gap: 12 }}>
          {chip}
          {machine ? <Text size={12.5} tone="muted" numberOfLines={1} style={{ flexShrink: 1 }}>{machine}</Text> : null}
          {model ? <Text size={12.5} tone="muted" numberOfLines={1} style={{ flexShrink: 1 }}>{model}</Text> : null}
        </View>
        <Pressable
          testID="send" onPress={onSend} disabled={!canSend} accessibilityRole="button" accessibilityLabel="Send"
          style={{ width: 44, height: 44, marginRight: -6, alignItems: "center", justifyContent: "center" }}
        >
          <View style={{ width: 32, height: 32, borderRadius: 16, backgroundColor: color.accent, alignItems: "center", justifyContent: "center", opacity: canSend || sending ? 1 : 0.4 }}>
            {sending ? <ActivityIndicator size="small" color={color.onAccent} /> : <Icon name="send" size={17} color={color.onAccent} />}
          </View>
        </Pressable>
      </View>
    </View>
  );
}

/** Where a message you sent from the phone is before the conversation shows it. */
export type BubbleStatus = "waiting" | "sending" | "failed";

const BUBBLE_STATUS: Record<BubbleStatus, string> = {
  waiting: "Waiting for the machine",
  sending: "Sending…",
  failed: "Not sent",
};

export function UserBubble({ text, sentBy, status, reason, onPress, testID }: {
  text: string; sentBy?: string;
  /** A message still in the phone's queue: a line under it says where it is, and the bubble is dimmed until it's sent. */
  status?: BubbleStatus;
  /** Why it wasn't sent, in the machine's words. */
  reason?: string;
  onPress?: () => void; testID?: string;
}) {
  const { color } = useTheme();
  const failed = status === "failed";
  const bubble = (
    <View style={{
      paddingHorizontal: 12, paddingVertical: 8, borderRadius: 14, backgroundColor: color.tint5, borderWidth: 1,
      borderColor: failed ? color.error : color.border, borderStyle: status && !failed ? "dashed" : "solid", opacity: status && !failed ? 0.75 : 1,
    }}>
      <Text selectable={!onPress}>{text}</Text>
    </View>
  );
  return (
    <View testID={testID} style={{ alignSelf: "flex-end", maxWidth: "84%", gap: 3, alignItems: "flex-end" }}>
      {sentBy ? <Text size={12} tone="muted">Sent by {sentBy}</Text> : null}
      {onPress ? (
        <Pressable onPress={onPress} accessibilityRole="button" accessibilityHint={failed ? "Try again, edit or remove it" : "Edit or remove it"}>{bubble}</Pressable>
      ) : bubble}
      {status ? (
        <View style={{ flexDirection: "row", alignItems: "center", gap: 5 }}>
          {status === "sending" ? <ActivityIndicator size="small" color={color.muted} style={{ transform: [{ scale: 0.6 }] }} /> : <Icon name={failed ? "alert" : "send"} size={12} color={failed ? color.error : color.muted} />}
          <Text size={12} tone={failed ? "error" : "muted"} numberOfLines={2} style={{ flexShrink: 1 }}>
            {failed && reason ? `${BUBBLE_STATUS.failed}: ${reason}` : BUBBLE_STATUS[status]}{onPress ? (failed ? " · Tap for options" : "") : ""}
          </Text>
        </View>
      ) : null}
    </View>
  );
}

/** What you can do with a message still in the phone's queue: try a refused one again, take it back to edit, or drop it. */
export function QueuedMessageSheet({ open, onClose, text, status, reason, onTryAgain, onEdit, onRemove }: {
  open: boolean; onClose: () => void; text: string; status: BubbleStatus; reason?: string;
  onTryAgain: () => void; onEdit: () => void; onRemove: () => void;
}) {
  return (
    <Sheet open={open} onClose={onClose} title={status === "failed" ? "Message not sent" : "Message waiting to send"} testID="queued-sheet">
      <View style={{ gap: 14 }}>
        {status === "failed" ? (
          <Text tone="error" size={14}>{reason ?? "The machine didn't take it."}</Text>
        ) : (
          <Text tone="muted" size={14}>It goes as soon as the machine can be reached. Messages to this session go in order.</Text>
        )}
        <Text numberOfLines={6} style={{ fontStyle: "italic" }}>{text}</Text>
        <View style={{ gap: 8 }}>
          {status === "failed" ? <Button testID="queued-try-again" label="Try again" icon="reload" variant="primary" onPress={onTryAgain} /> : null}
          <Button testID="queued-edit" label="Edit" icon="edit" onPress={onEdit} />
          <Button testID="queued-remove" label="Remove from queue" icon="trash" variant="danger" onPress={onRemove} />
        </View>
      </View>
    </Sheet>
  );
}
