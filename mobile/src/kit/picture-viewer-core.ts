// How large the picture viewer draws a picture. No React Native in here.

export type Size = { width: number; height: number };

/** The picture scaled to fit the box, keeping its shape; the whole box until the picture's own size is known. */
export function fitPicture(picture: Size | null, box: Size): Size {
  if (!picture || picture.width <= 0 || picture.height <= 0) return box;
  const scale = Math.min(box.width / picture.width, box.height / picture.height);
  return { width: Math.round(picture.width * scale), height: Math.round(picture.height * scale) };
}
