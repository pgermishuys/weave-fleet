// Files held for the next message, any kind, as the desktop composer holds them. On Send a small text file goes into
// the message as a fenced block; any other file is saved in the session's folder and the message ends with the
// desktop's note naming it, for the agent to read with its own tools. No React Native in here.
import {
  fileExtensionLabel, formatFileSize, INLINE_MAX_BYTES, inlineFileBlock, isTextFile, withAttachedNote, type AttachedFile,
} from "@fleet/lib/attached-files";

/** The server's limit for one file (SessionAttachments.MaxBytes). */
export const MAX_FILE_BYTES = 25 * 1024 * 1024;

/** One held file: where the phone reads it from, and what it's called. */
export type DraftFile = { uri: string; name: string; size: number; mime: string };

/** What the document picker hands back for one file (expo-document-picker's asset, the parts read here). */
export type PickedDocument = { uri: string; name: string; size?: number; mimeType?: string };

export function draftFileFrom(asset: PickedDocument): DraftFile | { error: string } {
  const size = asset.size ?? 0;
  if (size > MAX_FILE_BYTES) return { error: `${asset.name} is over 25 MB, the most a file can be.` };
  return { uri: asset.uri, name: asset.name || "file", size, mime: asset.mimeType || "application/octet-stream" };
}

/** Adds what was picked to what's held; the first problem, if any, is the one said. */
export function addFiles(held: DraftFile[], picked: PickedDocument[]): { files: DraftFile[]; error: string | null } {
  const files = [...held];
  let error: string | null = null;
  for (const asset of picked) {
    const file = draftFileFrom(asset);
    if ("error" in file) error ??= file.error;
    else files.push(file);
  }
  return { files, error };
}

/** What the composer's chip shows: PDF, LOG, FILE; the name; the size. */
export function fileChip(file: DraftFile): { label: string; name: string; detail: string } {
  return { label: fileExtensionLabel(file.name), name: file.name, detail: formatFileSize(file.size) };
}

/** A text file small enough to go into the message itself, as the desktop does. */
export function goesInline(file: DraftFile): boolean {
  return file.size < INLINE_MAX_BYTES && isTextFile({ name: file.name, type: file.mime });
}

/**
 * The message to send: what was typed, then each small text file as a block, then the note naming the uploaded ones.
 * Files go in order; if one fails, it throws and nothing is sent (an upload already made stays in the session's folder,
 * as on the desktop).
 */
export async function messageWithFiles(
  typed: string,
  files: DraftFile[],
  io: { read: (file: DraftFile) => Promise<string>; upload: (file: DraftFile) => Promise<AttachedFile> },
): Promise<string> {
  const inlined: string[] = [];
  const uploaded: AttachedFile[] = [];
  for (const file of files) {
    if (goesInline(file)) inlined.push(inlineFileBlock(file.name, await io.read(file)));
    else uploaded.push(await io.upload(file));
  }
  const text = [typed.trimEnd(), ...inlined].filter(Boolean).join("\n\n");
  return withAttachedNote(text, uploaded);
}
