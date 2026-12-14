// On hover the row's ⋯ button (and Archive, on a row that can be archived) takes the right-hand slot. The kind label
// ("FORK", …) sits in that slot, so it steps aside with them, and stays muted (never lit, #573). jsdom can't apply :hover: read the stylesheet.
import { describe, expect, it } from "vitest";
import source from "../sessions/SessionItem.vue?raw";

function rules(css: string): { selector: string; body: string }[] {
  return [...css.matchAll(/([^{}]+)\{([^{}]*)\}/g)].map((m) => ({ selector: m[1].trim(), body: m[2] }));
}

describe("SessionItem kind label under the ⋯ button", () => {
  const style = source.slice(source.indexOf("<style"));
  const hiding = rules(style).filter((r) => /visibility:\s*hidden/.test(r.body)).flatMap((r) => r.selector.split(",").map((s) => s.trim()));

  it("is hidden while the row is hovered", () => {
    expect(hiding).toContain(".session-item-shell:hover .session-slot");
  });

  it("is hidden while the ⋯ or Archive button has keyboard focus", () => {
    expect(hiding).toContain(".session-item-shell:has(.session-more:focus-visible) .session-slot");
    expect(hiding).toContain(".session-item-shell:has(.session-archive:focus-visible) .session-slot");
  });

  it.each([".session-more", ".session-archive"])(
    "keeps %s focusable by keyboard: hidden with opacity, never display:none, and shown on focus",
    (button) => {
      const all = rules(style);
      const selectors = (r: { selector: string }) => r.selector.split("*/").pop()!.split(",").map((s) => s.trim());
      const base = all.find((r) => selectors(r).includes(button));
      expect(base?.body).toMatch(/opacity:\s*0/);
      expect(base?.body).not.toMatch(/display:\s*none|visibility:\s*hidden/);
      const shown = all.find((r) => selectors(r).includes(`${button}:focus-visible`));
      expect(shown?.body).toMatch(/opacity:\s*1/);
    },
  );
});
