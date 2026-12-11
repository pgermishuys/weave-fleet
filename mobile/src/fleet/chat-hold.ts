// The conversation while you read back: its newest end holds still as it was, and older pages still come in at the far
// end. The list is newest first (drawn upside down), so the newest end is the start of the array.

/**
 * What the list shows: `held` (the list when you scrolled up), then what's older than it, as read since. Where `held`
 * meets the rest is its oldest item still in `items`: a run of tools takes its key from its first call, so a page of older
 * messages ending in tool calls joins that run and renames it, and the held copy then stops at the item before.
 */
export function holdNewest<T extends { key: string }>(held: readonly T[], items: readonly T[]): T[] {
  const at = new Map(items.map((item, index) => [item.key, index]));
  for (let i = held.length - 1; i >= 0; i -= 1) {
    const index = at.get(held[i].key);
    if (index !== undefined) return [...held.slice(0, i + 1), ...items.slice(index + 1)];
  }
  return [...items];
}

/** Whether something newer than the held list has come in. */
export function hasNewer<T extends { key: string }>(held: readonly T[], items: readonly T[]): boolean {
  return items[0]?.key !== held[0]?.key;
}
