// The terminal's own controls: the strip of its shells (switch, open another, close one) and the key row the phone's
// keyboard lacks (Esc, Tab, Ctrl, the arrows), with the text size.
import { Pressable, ScrollView, View } from "react-native";
import { KEY_LABEL, type TerminalKey } from "~/fleet/terminal-core";
import { useTheme } from "~/theme";
import { Icon } from "./icons";
import { Text } from "./text";

const KEYS: TerminalKey[] = ["esc", "tab", "up", "down", "left", "right"];

function Key({ label, onPress, on, testID, accessibilityLabel, wide }: {
  label: string; onPress: () => void; on?: boolean; testID?: string; accessibilityLabel?: string; wide?: boolean;
}) {
  const { color, radius } = useTheme();
  return (
    <Pressable
      testID={testID} onPress={onPress} accessibilityRole="button" accessibilityLabel={accessibilityLabel ?? label}
      accessibilityState={on === undefined ? undefined : { selected: on }}
      style={({ pressed }) => ({
        minWidth: wide ? 52 : 40, height: 36, paddingHorizontal: 8, borderRadius: radius.button, alignItems: "center", justifyContent: "center",
        backgroundColor: on ? color.accent : pressed ? color.tint9 : color.card, borderWidth: 1, borderColor: on ? color.accent : color.border,
      })}
    >
      <Text size={14} weight="medium" mono style={{ color: on ? color.onAccent : color.text }}>{label}</Text>
    </Pressable>
  );
}

/** Esc, Tab, Ctrl (held for the next key typed), the arrows, Select (to copy the terminal's text), and A− A+ for the text size. */
export function TerminalKeys({ ctrl, onCtrl, onKey, onSelect, onSmaller, onLarger }: {
  ctrl: boolean; onCtrl: () => void; onKey: (key: TerminalKey) => void; onSelect: () => void; onSmaller: () => void; onLarger: () => void;
}) {
  const { color } = useTheme();
  return (
    <ScrollView
      horizontal keyboardShouldPersistTaps="always" showsHorizontalScrollIndicator={false}
      style={{ flexGrow: 0, borderTopWidth: 1, borderTopColor: color.border }}
      contentContainerStyle={{ gap: 6, paddingHorizontal: 8, paddingVertical: 6 }}
    >
      <Key label="Esc" onPress={() => onKey("esc")} testID="key-esc" wide />
      <Key label="Tab" onPress={() => onKey("tab")} testID="key-tab" wide />
      <Key label="Ctrl" onPress={onCtrl} on={ctrl} testID="key-ctrl" wide />
      {KEYS.slice(2).map((key) => <Key key={key} label={KEY_LABEL[key]} onPress={() => onKey(key)} testID={`key-${key}`} accessibilityLabel={key} />)}
      <Key label="Select" onPress={onSelect} testID="key-select" accessibilityLabel="Select text" wide />
      <Key label="A−" onPress={onSmaller} accessibilityLabel="Smaller text" />
      <Key label="A+" onPress={onLarger} accessibilityLabel="Larger text" />
    </ScrollView>
  );
}

/** The session's shells: one chip each (the open one filled), then New and, for the open one, Close. */
export function TerminalTabs({ tabs, value, onChange, onNew, onClose, busy }: {
  tabs: { id: string; title: string }[]; value: string | null; onChange: (id: string) => void; onNew: () => void; onClose: () => void; busy?: boolean;
}) {
  const { color, radius } = useTheme();
  return (
    <View style={{ flexDirection: "row", alignItems: "center", gap: 6, paddingHorizontal: 8, paddingBottom: 6 }}>
      <ScrollView horizontal showsHorizontalScrollIndicator={false} style={{ flex: 1 }} contentContainerStyle={{ gap: 6 }}>
        {tabs.map((tab) => {
          const on = tab.id === value;
          return (
            <Pressable
              key={tab.id} testID="terminal-tab" onPress={() => onChange(tab.id)} accessibilityRole="tab" accessibilityState={{ selected: on }}
              style={{
                height: 30, paddingHorizontal: 10, borderRadius: radius.button, flexDirection: "row", alignItems: "center", gap: 6,
                backgroundColor: on ? color.accentDim : "transparent", borderWidth: 1, borderColor: on ? "transparent" : color.border,
              }}
            >
              <Icon name="terminal" size={13} color={on ? color.accent : color.muted} />
              <Text size={13} weight="medium" numberOfLines={1} style={{ color: on ? color.accentText : color.text, maxWidth: 160 }}>{tab.title}</Text>
            </Pressable>
          );
        })}
      </ScrollView>
      <Pressable testID="terminal-new" onPress={onNew} disabled={busy} accessibilityRole="button" accessibilityLabel="New terminal" hitSlop={6}
        style={{ width: 32, height: 30, alignItems: "center", justifyContent: "center", opacity: busy ? 0.45 : 1 }}>
        <Icon name="plus" size={18} color={color.text} />
      </Pressable>
      {value ? (
        <Pressable testID="terminal-close" onPress={onClose} accessibilityRole="button" accessibilityLabel="Close terminal" hitSlop={6}
          style={{ width: 32, height: 30, alignItems: "center", justifyContent: "center" }}>
          <Icon name="x" size={17} color={color.muted} />
        </Pressable>
      ) : null}
    </View>
  );
}
