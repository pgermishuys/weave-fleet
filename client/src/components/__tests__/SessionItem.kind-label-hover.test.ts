// On hover the row's ⋯ button takes the right-hand slot. The kind label ("FORK", …) sits in that slot, so it
// steps aside with it, and stays muted (never lit, #573). jsdom can't apply :hover: read the stylesheet.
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

  it("is hidden while the ⋯ button has keyboard focus", () => {
    expect(hiding).toContain(".session-item-shell:has(.session-more:focus-visible) .session-slot");
  });

  it("keeps the ⋯ button focusable by keyboard: hidden with opacity, never display:none, and shown on focus", () => {
    const all = rules(style);
    const last = (selector: string) => selector.split("*/").pop()!.trim();
    const base = all.find((r) => last(r.selector) === ".session-more");
    expect(base?.body).toMatch(/opacity:\s*0/);
    expect(base?.body).not.toMatch(/display:\s*none|visibility:\s*hidden/);
    const shown = all.find((r) => last(r.selector) === ".session-more:focus-visible");
    expect(shown?.body).toMatch(/opacity:\s*1/);
  });
});
