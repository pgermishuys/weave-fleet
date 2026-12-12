import { useState } from "react";
import { Linking, ScrollView, View } from "react-native";
import { useTheme } from "~/theme";
import { Icon } from "./icons";
import { type Align, type Block, parseMarkdown, plainText, type Span } from "./markdown-core";
import { Text } from "./text";

const BODY = 15;
const TABLE = 13.5;
const HEADING_SIZE = [0, 20, 17.5, 16, 15, 15, 15];

/** Inline runs inside one Text, so they wrap together and select together. */
function Spans({ spans, size = BODY }: { spans: readonly Span[]; size?: number }) {
  const { color } = useTheme();
  return (
    <>
      {spans.map((span, i) => {
        if (span.kind === "break") return <Text key={i} size={size}>{"\n"}</Text>;
        const style = {
          ...(span.italic ? { fontStyle: "italic" as const } : null),
          ...(span.strike ? { textDecorationLine: "line-through" as const } : null),
          ...(span.code ? { backgroundColor: color.tint9 } : null),
          ...(span.href ? { textDecorationLine: "underline" as const } : null),
        };
        const href = span.href;
        return (
          <Text
            key={i}
            size={span.code ? size - 1.5 : size}
            mono={span.code}
            weight={span.bold ? "semibold" : "regular"}
            tone={href ? "accent" : "default"}
            style={style}
            onPress={href ? () => { Linking.openURL(href).catch(() => {}); } : undefined}
          >
            {span.text}
          </Text>
        );
      })}
    </>
  );
}

/** A column's width from its longest line: wide enough to read, narrow enough that a row stays on a phone. */
function columnWidth(cells: readonly Span[][]): number {
  const longest = Math.max(0, ...cells.map((cell) => Math.max(...plainText(cell).split("\n").map((line) => line.length))));
  return Math.min(240, Math.max(72, Math.round(longest * TABLE * 0.55) + 20));
}

const TEXT_ALIGN: Record<Exclude<Align, null>, "left" | "center" | "right"> = { left: "left", center: "center", right: "right" };

function Table({ block }: { block: Extract<Block, { kind: "table" }> }) {
  const { color, radius } = useTheme();
  // The width the table has on screen, once known: a narrow table's columns stretch to fill it, a wide one scrolls.
  const [room, setRoom] = useState(0);
  const columns = block.header.length;
  const natural = Array.from({ length: columns }, (_, c) => columnWidth([block.header[c], ...block.rows.map((row) => row[c] ?? [])]));
  const total = natural.reduce((sum, w) => sum + w, 0);
  const scale = room > total ? room / total : 1;
  // Fixed widths, the same in every row: inside a sideways scroll a cell would otherwise grow to its whole line.
  const widths = natural.map((w) => Math.floor(w * scale));
  const cell = (spans: readonly Span[], c: number, header: boolean) => (
    <View key={c} style={{ width: widths[c], paddingHorizontal: 10, paddingVertical: 7, borderLeftWidth: c ? 1 : 0, borderColor: color.border }}>
      <Text selectable size={TABLE} weight={header ? "semibold" : "regular"}
        style={{ textAlign: block.align[c] ? TEXT_ALIGN[block.align[c]!] : "left" }}>
        <Spans spans={spans} size={TABLE} />
      </Text>
    </View>
  );
  return (
    // The scroll bar says there's more to the right; a table that fits has none.
    <ScrollView horizontal showsHorizontalScrollIndicator={room > 0 && total > room} persistentScrollbar={total > room}
      onLayout={(e) => setRoom(Math.floor(e.nativeEvent.layout.width) - 2)}
      style={{ borderRadius: radius.button, borderWidth: 1, borderColor: color.border }}>
      <View>
        <View style={{ flexDirection: "row", backgroundColor: color.tint5 }}>
          {block.header.map((spans, c) => cell(spans, c, true))}
        </View>
        {block.rows.map((row, r) => (
          <View key={r} style={{ flexDirection: "row", borderTopWidth: 1, borderColor: color.border }}>
            {Array.from({ length: columns }, (_, c) => cell(row[c] ?? [], c, false))}
          </View>
        ))}
      </View>
    </ScrollView>
  );
}

function Check({ done }: { done: boolean }) {
  const { color } = useTheme();
  return (
    <View
      accessibilityRole="checkbox"
      accessibilityState={{ checked: done }}
      style={{
        width: 15, height: 15, marginTop: 3, borderRadius: 4, borderWidth: 1.5, alignItems: "center", justifyContent: "center",
        borderColor: done ? color.accent : color.muted, backgroundColor: done ? color.accent : "transparent",
      }}
    >
      {done ? <Icon name="check" size={11} color={color.onAccent} /> : null}
    </View>
  );
}

function Blocks({ blocks }: { blocks: readonly Block[] }) {
  return <View style={{ gap: 10 }}>{blocks.map((block, i) => <BlockView key={i} block={block} />)}</View>;
}

function BlockView({ block }: { block: Block }) {
  const { color, radius } = useTheme();
  switch (block.kind) {
    case "para":
      return <Text selectable><Spans spans={block.spans} /></Text>;
    case "heading":
      return (
        <Text selectable weight="semibold" size={HEADING_SIZE[block.level]} accessibilityRole="header" style={{ marginTop: 4 }}>
          <Spans spans={block.spans} size={HEADING_SIZE[block.level]} />
        </Text>
      );
    case "code":
      return (
        <ScrollView horizontal style={{ borderRadius: radius.button, borderWidth: 1, borderColor: color.border, backgroundColor: color.codeBg }}>
          <Text mono size={12.5} selectable style={{ padding: 10, lineHeight: 19 }}>{block.text}</Text>
        </ScrollView>
      );
    case "list":
      return (
        <View style={{ gap: 6 }}>
          {block.items.map((item, j) => {
            const check = block.checks[j];
            return (
              <View key={j} style={{ flexDirection: "row", gap: 8 }}>
                {check !== null
                  ? <Check done={check} />
                  : <Text tone="muted" style={{ minWidth: block.ordered ? 20 : 12 }}>{block.ordered ? `${block.start + j}.` : "•"}</Text>}
                <View style={{ flex: 1 }}><Blocks blocks={item} /></View>
              </View>
            );
          })}
        </View>
      );
    case "quote":
      return (
        <View style={{ borderLeftWidth: 3, borderColor: color.border, paddingLeft: 12, opacity: 0.85 }}>
          <Blocks blocks={block.blocks} />
        </View>
      );
    case "rule":
      return <View style={{ height: 1, backgroundColor: color.border, marginVertical: 4 }} />;
    case "table":
      return <Table block={block} />;
  }
}

/**
 * An agent's reply, read as the desktop reads it: paragraphs, headings, lists (nested, numbered, tasks), quotes, rules,
 * tables that scroll sideways, fenced code, and bold, italic, strikethrough, `code` and links. Text is selectable.
 */
export function Markdown({ text }: { text: string }) {
  return <Blocks blocks={parseMarkdown(text)} />;
}
