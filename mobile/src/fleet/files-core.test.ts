import { describe, expect, test } from "bun:test";
import { parseAttachedNote, type AttachedFile } from "@fleet/lib/attached-files";
import { addFiles, fileChip, messageWithFiles, MAX_FILE_BYTES, type DraftFile } from "./files-core";

const pdf: DraftFile = { uri: "file:///cache/report.pdf", name: "report.pdf", size: 2_200_000, mime: "application/pdf" };
const note: DraftFile = { uri: "file:///cache/notes.txt", name: "notes.txt", size: 12, mime: "text/plain" };
const bigLog: DraftFile = { uri: "file:///cache/build.log", name: "build.log", size: 90_000, mime: "text/plain" };

const io = {
  read: async () => "line one\nline two\n",
  upload: async (file: DraftFile): Promise<AttachedFile> => ({ path: `.weave/attachments/s1/${file.name}`, name: file.name, size: file.size, lines: null, mime: file.mime }),
};

describe("addFiles", () => {
  test("takes any kind, with a type when the picker gave none", () => {
    const { files, error } = addFiles([], [{ uri: "file:///a.zip", name: "a.zip", size: 10 }]);
    expect(error).toBeNull();
    expect(files).toEqual([{ uri: "file:///a.zip", name: "a.zip", size: 10, mime: "application/octet-stream" }]);
  });

  test("refuses a file over the server's 25 MB and keeps the rest", () => {
    const { files, error } = addFiles([pdf], [{ uri: "file:///big.mov", name: "big.mov", size: MAX_FILE_BYTES + 1 }, { uri: "file:///b.csv", name: "b.csv", size: 5 }]);
    expect(files.map((f) => f.name)).toEqual(["report.pdf", "b.csv"]);
    expect(error).toBe("big.mov is over 25 MB, the most a file can be.");
  });
});

test("fileChip shows the extension, the name and the size", () => {
  expect(fileChip(pdf)).toEqual({ label: "PDF", name: "report.pdf", detail: "2.1 MB" });
});

describe("messageWithFiles", () => {
  test("uploads a file and ends the message with the desktop's note", async () => {
    const message = await messageWithFiles("Have a look", [pdf], io);
    expect(message).toBe("Have a look\n\nAttached: .weave/attachments/s1/report.pdf (PDF, 2.1 MB)\nRead it as needed.");
    // The desktop and the phone's bubble read it back as the typed text and one file.
    expect(parseAttachedNote(message)).toEqual({ text: "Have a look", files: [{ path: ".weave/attachments/s1/report.pdf", name: "report.pdf", details: "PDF, 2.1 MB" }] });
  });

  test("puts a small text file in the message and uploads a big one", async () => {
    const uploaded: string[] = [];
    const message = await messageWithFiles("", [note, bigLog], { ...io, upload: async (f) => { uploaded.push(f.name); return io.upload(f); } });
    expect(uploaded).toEqual(["build.log"]);
    expect(message.startsWith("notes.txt:\n```\nline one\nline two\n```\n\nAttached: .weave/attachments/s1/build.log")).toBe(true);
  });

  test("sends nothing when an upload fails", async () => {
    const failing = { ...io, upload: async () => { throw new Error("The session's folder is gone."); } };
    await expect(messageWithFiles("x", [pdf], failing)).rejects.toThrow("The session's folder is gone.");
  });
});
