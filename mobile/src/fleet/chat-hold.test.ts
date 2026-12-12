import { describe, expect, test } from "bun:test";
import { hasNewer, holdNewest } from "./chat-hold";

const list = (...keys: string[]) => keys.map((key) => ({ key, text: key }));

describe("holding the newest end while reading back", () => {
  test("a message landing at the newest end isn't shown, and says something newer came", () => {
    const held = list("m3", "m2", "m1");
    const now = list("m4", "m3", "m2", "m1");
    expect(holdNewest(held, now).map((i) => i.key)).toEqual(["m3", "m2", "m1"]);
    expect(hasNewer(held, now)).toBe(true);
  });

  test("older pages read meanwhile still come in at the far end", () => {
    const held = list("m3", "m2");
    const now = list("m4", "m3", "m2", "m1", "m0");
    expect(holdNewest(held, now).map((i) => i.key)).toEqual(["m3", "m2", "m1", "m0"]);
  });

  test("an older page that joins the oldest run of tools still comes in, the run as it now is", () => {
    const held = list("m3", "g:t2");
    const now = list("m4", "m3", "g:t1", "m0");
    expect(holdNewest(held, now).map((i) => i.key)).toEqual(["m3", "g:t1", "m0"]);
  });

  test("nothing in common shows the list as it is", () => {
    expect(holdNewest(list("a"), list("b", "c")).map((i) => i.key)).toEqual(["b", "c"]);
  });

  test("what's held stays as it was, even when the newest message changed since", () => {
    const held = [{ key: "m2", text: "Half a reply" }];
    const now = [{ key: "m2", text: "Half a reply, and the rest" }];
    expect(holdNewest(held, now)[0].text).toBe("Half a reply");
    expect(hasNewer(held, now)).toBe(false);
  });
});
