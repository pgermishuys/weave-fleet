import { useState, type ReactNode } from "react";
import { ActivityIndicator, Image, Pressable, ScrollView, TextInput, View } from "react-native";
import { useTheme } from "~/theme";
import { Button } from "./controls";
import { Icon } from "./icons";
import { PictureViewer } from "./picture-viewer";
import { Sheet } from "./sheet";
import { Text } from "./text";

export function Composer({ value, onChangeText, onSend, placeholder = "Message", sending, working, onStop, stopping, machine, model, disabled, chip, sendDisabled, autoFocus, onAttach, photos, onRemovePhoto, files, onRemoveFile }: {
  value: string; onChangeText: (text: string) => void; onSend: () => void; placeholder?: string;
  sending?: boolean;
  /** The agent is on a turn: only decides Send or Stop. The header and the conversation say it's working. */
  working?: boolean;
  machine?: string; model?: string; disabled?: boolean;
  /**
   * Stops the agent's turn. While it's working and the box holds nothing to send, Send becomes Stop; typing brings
   * Send back (the message waits for the turn, as on the desktop).
   */
  onStop?: () => void;
  /** The stop was asked for and the turn hasn't ended yet. */
  stopping?: boolean;
  /** Replaces the machine and model text in the toolbar: a tappable chip. */
  chip?: ReactNode;
  /** Send is off, but the box still takes text. */
  sendDisabled?: boolean;
  autoFocus?: boolean;
  /** The paperclip, shown only when given: picks pictures for the message. */
  onAttach?: () => void;
  /** The pictures held for the message, shown above the text; a message of only pictures can be sent. */
  photos?: { uri: string }[];
  onRemovePhoto?: (index: number) => void;
  /** Files held for the message, any kind: a chip each (PDF, the name, the size) after the pictures. */
  files?: { label: string; name: string; detail: string }[];
  onRemoveFile?: (index: number) => void;
}) {
  const { color, font, radius } = useTheme();
  const hasPhotos = (photos?.length ?? 0) > 0;
  const hasFiles = (files?.length ?? 0) > 0;
  const hasContent = value.trim().length > 0 || hasPhotos || hasFiles;
  const canSend = !disabled && !sendDisabled && !sending && hasContent;
  const showStop = !!onStop && !!working && !hasContent && !sending;
  return (
    <View style={{
      borderWidth: 1, borderColor: color.tint9, borderRadius: radius.panel, backgroundColor: color.card,
      paddingHorizontal: 12, paddingTop: 8, paddingBottom: 6, gap: 2, opacity: disabled ? 0.5 : 1,
    }}>
      {hasPhotos || hasFiles ? (
        <ScrollView horizontal showsHorizontalScrollIndicator={false} contentContainerStyle={{ gap: 8, paddingTop: 6, paddingRight: 6 }}>
          {(photos ?? []).map((photo, index) => (
            <View key={photo.uri + index} style={{ width: 64, height: 64 }}>
              <Image source={{ uri: photo.uri }} accessibilityLabel={`Picture ${index + 1}`} style={{ width: 64, height: 64, borderRadius: radius.button, borderWidth: 1, borderColor: color.border }} />
              {onRemovePhoto ? <RemoveBadge testID={`remove-photo-${index}`} label={`Remove picture ${index + 1}`} onPress={() => onRemovePhoto(index)} /> : null}
            </View>
          ))}
          {(files ?? []).map((file, index) => (
            <View key={file.name + index}>
              <FileChip label={file.label} name={file.name} detail={file.detail} height={64} />
              {onRemoveFile ? <RemoveBadge testID={`remove-file-${index}`} label={`Remove ${file.name}`} onPress={() => onRemoveFile(index)} /> : null}
            </View>
          ))}
        </ScrollView>
      ) : null}
      <TextInput
        testID="composer" value={value} onChangeText={onChangeText} placeholder={placeholder} placeholderTextColor={color.muted}
        editable={!disabled} multiline autoFocus={autoFocus}
        style={{ color: color.text, fontFamily: font.regular, fontSize: 16, minHeight: 40, maxHeight: 140, paddingTop: 8, paddingBottom: 6, textAlignVertical: "top" }}
      />
      <View style={{ flexDirection: "row", alignItems: "center", gap: 6 }}>
        {onAttach ? (
          <Pressable testID="attach" onPress={onAttach} disabled={disabled} accessibilityRole="button" accessibilityLabel="Attach pictures" style={{ width: 44, height: 44, marginLeft: -12, alignItems: "center", justifyContent: "center" }}>
            <Icon name="paperclip" size={18} color={color.muted} />
          </Pressable>
        ) : null}
        <View style={{ flex: 1, flexDirection: "row", alignItems: "center", gap: 12 }}>
          {chip}
          {machine ? <Text size={12.5} tone="muted" numberOfLines={1} style={{ flexShrink: 1 }}>{machine}</Text> : null}
          {model ? <Text size={12.5} tone="muted" numberOfLines={1} style={{ flexShrink: 1 }}>{model}</Text> : null}
        </View>
        {showStop ? (
          <Pressable
            testID="stop" onPress={onStop} disabled={disabled || stopping} accessibilityRole="button"
            accessibilityLabel={stopping ? "Stopping" : "Stop turn"} accessibilityState={{ busy: !!stopping, disabled: !!(disabled || stopping) }}
            style={{ width: 44, height: 44, marginRight: -6, alignItems: "center", justifyContent: "center" }}
          >
            <View style={{ width: 32, height: 32, borderRadius: 16, borderWidth: 1.5, borderColor: color.text, alignItems: "center", justifyContent: "center", opacity: stopping ? 0.6 : 1 }}>
              {stopping ? <ActivityIndicator size="small" color={color.text} /> : <View style={{ width: 11, height: 11, borderRadius: 2, backgroundColor: color.text }} />}
            </View>
          </Pressable>
        ) : <Pressable
          testID="send" onPress={onSend} disabled={!canSend} accessibilityRole="button" accessibilityLabel="Send"
          style={{ width: 44, height: 44, marginRight: -6, alignItems: "center", justifyContent: "center" }}
        >
          <View style={{ width: 32, height: 32, borderRadius: 16, backgroundColor: color.accent, alignItems: "center", justifyContent: "center", opacity: canSend || sending ? 1 : 0.4 }}>
            {sending ? <ActivityIndicator size="small" color={color.onAccent} /> : <Icon name="send" size={17} color={color.onAccent} />}
          </View>
        </Pressable>}
      </View>
    </View>
  );
}

/** The × on a held picture or file. */
function RemoveBadge({ onPress, label, testID }: { onPress: () => void; label: string; testID?: string }) {
  const { color } = useTheme();
  return (
    <Pressable
      testID={testID} onPress={onPress} accessibilityRole="button" accessibilityLabel={label} hitSlop={8}
      style={{ position: "absolute", top: -6, right: -6, width: 22, height: 22, borderRadius: 11, backgroundColor: color.card, borderWidth: 1, borderColor: color.border, alignItems: "center", justifyContent: "center" }}
    >
      <Icon name="x" size={12} color={color.text} />
    </Pressable>
  );
}

/** A file: its kind in a box (PDF, LOG, FILE), its name and a detail (the size, or lines and size). */
export function FileChip({ label, name, detail, height }: { label: string; name: string; detail?: string; height?: number }) {
  const { color, radius } = useTheme();
  return (
    <View
      accessible accessibilityLabel={detail ? `${name}, ${detail}` : name}
      style={{ height, maxWidth: 220, flexDirection: "row", alignItems: "center", gap: 8, paddingHorizontal: 8, paddingVertical: 6, borderRadius: radius.button, borderWidth: 1, borderColor: color.border, backgroundColor: color.panel }}
    >
      <View style={{ minWidth: 36, height: 36, paddingHorizontal: 4, borderRadius: 6, backgroundColor: color.tint5, alignItems: "center", justifyContent: "center" }}>
        <Text size={10} weight="semibold" tone="muted">{label}</Text>
      </View>
      <View style={{ flexShrink: 1 }}>
        <Text size={13} weight="medium" numberOfLines={1} ellipsizeMode="middle">{name}</Text>
        {detail ? <Text size={11.5} tone="muted" numberOfLines={1}>{detail}</Text> : null}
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

export function UserBubble({ text, sentBy, status, reason, onPress, testID, files, pictures }: {
  text: string; sentBy?: string;
  /** The pictures sent with it, drawn over the words as the desktop draws them; a tap opens one full screen. `uri` may be a `data:` URL. */
  pictures?: { uri: string; name: string }[];
  /** The files the message's note names (see attached-files), as chips under it. */
  files?: { label: string; name: string; detail: string }[];
  /** A message still in the phone's queue: a line under it says where it is, and the bubble is dimmed until it's sent. */
  status?: BubbleStatus;
  /** Why it wasn't sent, in the machine's words. */
  reason?: string;
  onPress?: () => void; testID?: string;
}) {
  const { color, radius } = useTheme();
  const [viewing, setViewing] = useState<number | null>(null);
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
      {pictures?.length ? (
        <View style={{ flexDirection: "row", flexWrap: "wrap", justifyContent: "flex-end", gap: 6 }}>
          {pictures.map((picture, index) => (
            <Pressable key={index} testID={`sent-picture-${index}`} onPress={() => setViewing(index)} accessibilityRole="imagebutton" accessibilityLabel={`Open ${picture.name}`}>
              <Image
                source={{ uri: picture.uri }} resizeMode="cover"
                style={{ width: pictures.length === 1 ? 180 : 96, height: pictures.length === 1 ? 180 : 96, borderRadius: radius.button, borderWidth: 1, borderColor: color.border, backgroundColor: color.tint5 }}
              />
            </Pressable>
          ))}
        </View>
      ) : null}
      <PictureViewer picture={viewing === null ? null : pictures?.[viewing] ?? null} onClose={() => setViewing(null)} />
      {onPress ? (
        <Pressable onPress={onPress} accessibilityRole="button" accessibilityHint={failed ? "Try again, edit or remove it" : "Edit or remove it"}>{bubble}</Pressable>
      ) : text ? bubble : null}
      {(files ?? []).map((file, index) => <FileChip key={file.name + index} label={file.label} name={file.name} detail={file.detail} />)}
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
