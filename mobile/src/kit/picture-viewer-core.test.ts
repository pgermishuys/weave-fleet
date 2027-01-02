import { describe, expect, test } from "bun:test";
import { fitPicture } from "./picture-viewer-core";

const screen = { width: 400, height: 800 };

describe("fitPicture", () => {
  test("a landscape photo fills the width and keeps its shape", () => {
    expect(fitPicture({ width: 4000, height: 3000 }, screen)).toEqual({ width: 400, height: 300 });
  });

  test("a portrait photo taller than the screen fills the height", () => {
    expect(fitPicture({ width: 3000, height: 8000 }, screen)).toEqual({ width: 300, height: 800 });
  });

  test("a small picture grows to fit the screen", () => {
    expect(fitPicture({ width: 100, height: 100 }, screen)).toEqual({ width: 400, height: 400 });
  });

  test("before the picture's size is known, it takes the whole box", () => {
    expect(fitPicture(null, screen)).toEqual(screen);
    expect(fitPicture({ width: 0, height: 0 }, screen)).toEqual(screen);
  });
});
