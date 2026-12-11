import { describe, expect, test } from "bun:test";
import { type Block, parseMarkdown, plainText } from "./markdown-core";

const kinds = (blocks: Block[]) => blocks.map((b) => b.kind);

describe("parseMarkdown", () => {
  test("reads a table: its header, alignment and rows, with the styles in its cells", () => {
    const [table] = parseMarkdown([
      "| Job | Stopped at | State |",
      "|---|:---:|--:|",
      "| fennecs upgrade | `wt/fennecs-upgrade` | **Ready** |",
      "| Walking fix | `wt/walk-step3` | Not ready |",
    ].join("\n"));

    if (table?.kind !== "table") throw new Error(`expected a table, got ${table?.kind}`);
    expect(table.header.map(plainText)).toEqual(["Job", "Stopped at", "State"]);
    expect(table.align).toEqual([null, "center", "right"]);
    expect(table.rows.map((row) => row.map(plainText))).toEqual([
      ["fennecs upgrade", "wt/fennecs-upgrade", "Ready"],
      ["Walking fix", "wt/walk-step3", "Not ready"],
    ]);
    expect(table.rows[0][1][0]).toMatchObject({ code: true });
    expect(table.rows[0][2][0]).toMatchObject({ bold: true });
  });

  test("keeps paragraphs, a list and a table that follow one another apart", () => {
    const blocks = parseMarkdown([
      "Everything is wound down.",
      "",
      "| A | B |",
      "|---|---|",
      "| 1 | 2 |",
      "",
      "Waiting on you:",
      "- The three questions.",
      "- The fennecs fix.",
    ].join("\n"));

    expect(kinds(blocks)).toEqual(["para", "table", "para", "list"]);
  });

  test("nests a list inside a list item, and keeps an item's second line in the item", () => {
    const [list] = parseMarkdown(["- First", "  carried on", "  - Inner", "- Second"].join("\n"));

    if (list?.kind !== "list") throw new Error("expected a list");
    expect(list.items).toHaveLength(2);
    const [para, inner] = list.items[0];
    expect(para.kind === "para" && plainText(para.spans)).toBe("First\ncarried on");
    expect(inner?.kind).toBe("list");
  });

  test("reads a numbered list straight after a line of text as a list, as the desktop does", () => {
    const blocks = parseMarkdown("**Follow-ups**\n3. Ship it\n4. Tell them");

    expect(kinds(blocks)).toEqual(["para", "list"]);
    expect(blocks[1]).toMatchObject({ ordered: true, start: 3 });
  });

  test("reads quotes, rules, headings at every level and fenced code with its language", () => {
    const blocks = parseMarkdown(["> quoted", "", "---", "", "##### Small heading", "", "```ts", "const a = 1;", "```"].join("\n"));

    expect(kinds(blocks)).toEqual(["quote", "rule", "heading", "code"]);
    expect(blocks[2]).toMatchObject({ level: 5 });
    expect(blocks[3]).toMatchObject({ text: "const a = 1;", lang: "ts" });
  });

  test("styles inline runs: bold, italic, strikethrough, code and links, bare ones too", () => {
    const [para] = parseMarkdown("**b** *i* ~~s~~ `c` [l](https://example.com) https://fleet.example");

    if (para?.kind !== "para") throw new Error("expected a paragraph");
    const styled = para.spans.filter((s) => s.kind === "text" && s.text.trim());
    expect(styled).toEqual([
      { kind: "text", text: "b", bold: true },
      { kind: "text", text: " " },
      { kind: "text", text: "i", italic: true },
      { kind: "text", text: " " },
      { kind: "text", text: "s", strike: true },
      { kind: "text", text: " " },
      { kind: "text", text: "c", code: true },
      { kind: "text", text: " " },
      { kind: "text", text: "l", href: "https://example.com" },
      { kind: "text", text: " " },
      { kind: "text", text: "https://fleet.example", href: "https://fleet.example" },
    ].filter((s) => s.text.trim()));
  });

  test("keeps a single line break, as the desktop does", () => {
    const [para] = parseMarkdown("one\ntwo");

    expect(para?.kind === "para" && para.spans.map((s) => s.kind)).toEqual(["text", "break", "text"]);
  });

  test("reads task list items as checked or not, without their brackets", () => {
    const [list] = parseMarkdown("- [x] Done\n- [ ] To do\n- Plain");

    if (list?.kind !== "list") throw new Error("expected a list");
    expect(list.checks).toEqual([true, false, null]);
    const first = list.items[0][0];
    expect(first.kind === "para" && plainText(first.spans)).toBe("Done");
  });

  test("leaves HTML as text", () => {
    const [para] = parseMarkdown("a <b>bold</b> word");

    expect(para?.kind === "para" && plainText(para.spans)).toBe("a <b>bold</b> word");
  });
});
