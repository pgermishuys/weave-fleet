import { describe, expect, test } from "bun:test";
import { addPhotos, MAX_PHOTOS, photoFrom, promptAttachments } from "./photos-core";

const PNG = btoa("\x89PNG\r\n\x1a\n" + "x".repeat(40));
const JPEG = btoa("\xff\xd8\xff" + "x".repeat(40));
const HEIC = btoa("\x00\x00\x00\x18ftypheic" + "x".repeat(40));

describe("photoFrom", () => {
  test("takes the type from the bytes, not the name", () => {
    expect(photoFrom({ uri: "file:///a.jpg", base64: PNG, fileName: "a.jpg" })).toEqual({ mime: "image/png", filename: "a.jpg", data: PNG, uri: "file:///a.jpg" });
  });

  test("names a picture that came without a name", () => {
    expect(photoFrom({ uri: "file:///b", base64: JPEG })).toMatchObject({ filename: "photo.jpeg", mime: "image/jpeg" });
  });

  test("refuses what isn't a PNG, JPEG, GIF or WebP", () => {
    expect(photoFrom({ uri: "file:///c.heic", base64: HEIC })).toEqual({ error: "That isn't a picture Fleet can send (PNG, JPEG, GIF or WebP)." });
  });

  test("refuses a picture over 5 MB", () => {
    const big = "A".repeat(Math.ceil((5 * 1024 * 1024 * 4) / 3) + 8);
    expect(photoFrom({ uri: "file:///d", base64: big })).toEqual({ error: "That picture is over 5 MB." });
  });

  test("says so when the picker gave no bytes", () => {
    expect(photoFrom({ uri: "file:///e", base64: null })).toEqual({ error: "Fleet couldn't read that picture." });
  });
});

describe("addPhotos", () => {
  test("keeps the good ones and says the first problem", () => {
    const { photos, error } = addPhotos([], [{ uri: "1", base64: PNG }, { uri: "2", base64: HEIC }, { uri: "3", base64: JPEG }]);
    expect(photos.map((p) => p.uri)).toEqual(["1", "3"]);
    expect(error).toBe("That isn't a picture Fleet can send (PNG, JPEG, GIF or WebP).");
  });

  test("stops at the limit", () => {
    const picked = Array.from({ length: MAX_PHOTOS + 2 }, (_, i) => ({ uri: String(i), base64: PNG }));
    const { photos, error } = addPhotos([], picked);
    expect(photos).toHaveLength(MAX_PHOTOS);
    expect(error).toBe(`Up to ${MAX_PHOTOS} pictures per message.`);
  });
});

test("promptAttachments sends what the server reads, without the phone's uri", () => {
  const { photos } = addPhotos([], [{ uri: "file:///a", base64: PNG, fileName: "a.png" }]);
  expect(promptAttachments(photos)).toEqual([{ mime: "image/png", filename: "a.png", data: PNG }]);
});
