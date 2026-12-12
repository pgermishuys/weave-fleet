import MarkdownIt from "markdown-it";
import type Token from "markdown-it/lib/token.mjs";
import { separateOrderedLists } from "@fleet/lib/separate-ordered-lists";

/** A run of text with one style. A break is a line break the writer asked for. */
export type Span =
  | { kind: "text"; text: string; bold?: boolean; italic?: boolean; strike?: boolean; code?: boolean; href?: string }
  | { kind: "break" };

export type Align = "left" | "center" | "right" | null;

export type Block =
  | { kind: "para"; spans: Span[] }
  | { kind: "heading"; level: number; spans: Span[] }
  | { kind: "code"; text: string; lang: string }
  /** `checks`: per item, true or false for a task ("- [x]", "- [ ]"), null for a plain item. */
  | { kind: "list"; ordered: boolean; start: number; items: Block[][]; checks: (boolean | null)[] }
  | { kind: "quote"; blocks: Block[] }
  | { kind: "rule" }
  | { kind: "table"; align: Align[]; header: Span[][]; rows: Span[][][] };

// Read as the desktop reads it (client/src/lib/markdown-renderer.ts): CommonMark with tables and strikethrough, bare
// links made links, a single line break kept, HTML left as text, and a numbered list straight after a line of text
// still a list.
const md = new MarkdownIt({ html: false, linkify: true, breaks: true });
md.core.ruler.before("block", "ordered-lists-after-text", (state) => {
  state.src = separateOrderedLists(state.src);
});

const TASK_MARKER = /^\[([ xX])\]\s+/;

/** Takes a task's "[ ]" / "[x]" off the front of a list item: true or false for a task, null for a plain item. */
function takeCheck(item: Block[]): boolean | null {
  const first = item[0];
  if (first?.kind !== "para") return null;
  const span = first.spans[0];
  if (span?.kind !== "text" || span.code) return null;
  const match = TASK_MARKER.exec(span.text);
  if (!match) return null;
  span.text = span.text.slice(match[0].length);
  return match[1] !== " ";
}

interface Style { bold: number; italic: number; strike: number; href: string[] }

function spansOf(tokens: readonly Token[] | null): Span[] {
  const spans: Span[] = [];
  const style: Style = { bold: 0, italic: 0, strike: 0, href: [] };
  const push = (text: string, code = false) => {
    if (!text) return;
    const span: Span = { kind: "text", text };
    if (style.bold) span.bold = true;
    if (style.italic) span.italic = true;
    if (style.strike) span.strike = true;
    if (code) span.code = true;
    const href = style.href[style.href.length - 1];
    if (href) span.href = href;
    // Runs with the same style join, so a paragraph is a few spans, not one per word.
    const last = spans[spans.length - 1];
    if (last?.kind === "text" && !code && !last.code && sameStyle(last, span)) last.text += text;
    else spans.push(span);
  };
  for (const t of tokens ?? []) {
    switch (t.type) {
      case "text": push(t.content); break;
      case "code_inline": push(t.content, true); break;
      // With `breaks` on, a single line break is drawn as one, as the desktop's renderer does.
      case "softbreak":
      case "hardbreak": spans.push({ kind: "break" }); break;
      case "strong_open": style.bold++; break;
      case "strong_close": style.bold--; break;
      case "em_open": style.italic++; break;
      case "em_close": style.italic--; break;
      case "s_open": style.strike++; break;
      case "s_close": style.strike--; break;
      case "link_open": style.href.push(t.attrGet("href") ?? ""); break;
      case "link_close": style.href.pop(); break;
      // An image can't show inline here: its words stand in, linked to it.
      case "image": {
        const src = t.attrGet("src") ?? "";
        style.href.push(src);
        push(t.content || src);
        style.href.pop();
        break;
      }
      case "html_inline": push(t.content); break;
      default: if (t.content) push(t.content);
    }
  }
  return spans;
}

function sameStyle(a: Extract<Span, { kind: "text" }>, b: Extract<Span, { kind: "text" }>): boolean {
  return a.bold === b.bold && a.italic === b.italic && a.strike === b.strike && a.href === b.href;
}

function alignOf(t: Token): Align {
  const style = t.attrGet("style") ?? "";
  const m = /text-align:\s*(left|center|right)/.exec(style);
  return m ? (m[1] as Align) : null;
}

/** Reads blocks from `tokens[i]` until the token `until` (a closing type) or the end. Returns the blocks and where it stopped. */
function blocksOf(tokens: readonly Token[], i: number, until: string | null): [Block[], number] {
  const blocks: Block[] = [];
  while (i < tokens.length) {
    const t = tokens[i];
    if (until && t.type === until) return [blocks, i + 1];
    switch (t.type) {
      case "paragraph_open": {
        blocks.push({ kind: "para", spans: spansOf(tokens[i + 1]?.children ?? null) });
        i += 3;
        break;
      }
      case "heading_open": {
        blocks.push({ kind: "heading", level: Number(t.tag.slice(1)) || 1, spans: spansOf(tokens[i + 1]?.children ?? null) });
        i += 3;
        break;
      }
      case "fence":
      case "code_block": {
        blocks.push({ kind: "code", text: t.content.replace(/\n$/, ""), lang: t.info.trim().split(/\s+/)[0] ?? "" });
        i++;
        break;
      }
      case "html_block": {
        blocks.push({ kind: "para", spans: [{ kind: "text", text: t.content.replace(/\n$/, "") }] });
        i++;
        break;
      }
      case "hr": blocks.push({ kind: "rule" }); i++; break;
      case "blockquote_open": {
        const [inner, next] = blocksOf(tokens, i + 1, "blockquote_close");
        blocks.push({ kind: "quote", blocks: inner });
        i = next;
        break;
      }
      case "bullet_list_open":
      case "ordered_list_open": {
        const ordered = t.type === "ordered_list_open";
        const close = ordered ? "ordered_list_close" : "bullet_list_close";
        const items: Block[][] = [];
        let j = i + 1;
        while (j < tokens.length && tokens[j].type !== close) {
          if (tokens[j].type === "list_item_open") {
            const [inner, next] = blocksOf(tokens, j + 1, "list_item_close");
            items.push(inner);
            j = next;
          } else j++;
        }
        const checks = items.map(takeCheck);
        blocks.push({ kind: "list", ordered, start: ordered ? Number(t.attrGet("start") ?? 1) : 1, items, checks });
        i = j + 1;
        break;
      }
      case "table_open": {
        const align: Align[] = [];
        const header: Span[][] = [];
        const rows: Span[][][] = [];
        let row: Span[][] | null = null;
        let inHead = false;
        let j = i + 1;
        for (; j < tokens.length && tokens[j].type !== "table_close"; j++) {
          const c = tokens[j];
          if (c.type === "thead_open") inHead = true;
          else if (c.type === "thead_close") inHead = false;
          else if (c.type === "tr_open") row = [];
          else if (c.type === "tr_close" && row) { if (!inHead) rows.push(row); row = null; }
          else if (c.type === "th_open" || c.type === "td_open") {
            const cell = spansOf(tokens[j + 1]?.type === "inline" ? tokens[j + 1].children : null);
            if (inHead) { header.push(cell); align.push(alignOf(c)); } else row?.push(cell);
          }
        }
        blocks.push({ kind: "table", align, header, rows });
        i = j + 1;
        break;
      }
      default: i++;
    }
  }
  return [blocks, i];
}

/** An agent's reply as blocks to draw: the same reading of the markdown as the desktop's. */
export function parseMarkdown(source: string): Block[] {
  return blocksOf(md.parse(source, {}), 0, null)[0];
}

/** The plain words of some spans, for a table column's width and for tests. */
export function plainText(spans: readonly Span[]): string {
  return spans.map((s) => (s.kind === "break" ? "\n" : s.text)).join("");
}
