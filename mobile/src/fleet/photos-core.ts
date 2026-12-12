// Pictures held for the next message, as the web phone composer holds them: up to five, each a PNG, JPEG, GIF or WebP
// under 5 MB, sent in the prompt as base64. No React Native in here.
import { MAX_IMAGE_BYTES, sniffImageMime } from "@fleet/lib/image-validation";

export const MAX_PHOTOS = 5;

/** One held picture: what goes in the prompt, and where the phone shows it from. */
export type Photo = { mime: string; filename: string; data: string; uri: string };

/** What the picker hands back for one picture (expo-image-picker's asset, the parts read here). */
export type PickedAsset = { uri: string; base64?: string | null; fileName?: string | null };

const NOT_A_PICTURE = "That isn't a picture Fleet can send (PNG, JPEG, GIF or WebP).";

/** The picture to hold, or why it can't be sent. The type comes from the bytes, not the file's name. */
export function photoFrom(asset: PickedAsset): Photo | { error: string } {
  const data = asset.base64;
  if (!data) return { error: "Fleet couldn't read that picture." };
  if (Math.ceil((data.length * 3) / 4) > MAX_IMAGE_BYTES) return { error: "That picture is over 5 MB." };
  const mime = sniffImageMime(data);
  if (!mime) return { error: NOT_A_PICTURE };
  return { mime, filename: asset.fileName || `photo.${mime.slice("image/".length)}`, data, uri: asset.uri };
}

/** Adds what was picked to what's held, up to the limit; the first problem, if any, is the one said. */
export function addPhotos(held: Photo[], picked: PickedAsset[]): { photos: Photo[]; error: string | null } {
  const photos = [...held];
  let error: string | null = null;
  for (const asset of picked) {
    if (photos.length >= MAX_PHOTOS) {
      error ??= `Up to ${MAX_PHOTOS} pictures per message.`;
      break;
    }
    const photo = photoFrom(asset);
    if ("error" in photo) error ??= photo.error;
    else photos.push(photo);
  }
  return { photos, error };
}

/** What the prompt carries. */
export function promptAttachments(photos: Photo[]): { mime: string; filename: string; data: string }[] {
  return photos.map(({ mime, filename, data }) => ({ mime, filename, data }));
}
