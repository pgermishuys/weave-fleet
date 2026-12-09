/**
 * What fills a session's context, from `GET /api/sessions/{id}/context/breakdown`: setup, the user's messages, the
 * agent's replies, tool results and a compaction summary, plus the free space. The parts add up to the harness's own
 * total; a part marked `estimated` is Fleet's guess from the transcript (about four characters a token).
 */

/** The user preference behind the switch in Settings → Labs. */
export const CONTEXT_BREAKDOWN_PREFERENCE_KEY = "ContextBreakdown";

export type ContextPartKey = "setup" | "user" | "agent" | "tools" | "summary";

export interface ContextBreakdownPart {
  key: ContextPartKey;
  tokens: number;
  estimated: boolean;
}

export interface ContextBreakdown {
  sessionId: string;
  used: number;
  limit?: number | null;
  compactsAt?: number | null;
  free?: number | null;
  parts: ContextBreakdownPart[];
}

export const CONTEXT_PART_NAMES: Record<ContextPartKey, string> = {
  setup: "Setup",
  user: "Your messages",
  agent: "Agent replies",
  tools: "Tool results",
  summary: "Summary",
};

export interface ContextSegment {
  key: ContextPartKey | "free";
  name: string;
  tokens: number;
  estimated: boolean;
  /** Share of the window (or of the total when the window isn't known), 0–100. */
  percent: number;
}

/** The bar's segments, in order, with Free last; parts with nothing in them are left out. */
export function contextSegments(breakdown: ContextBreakdown): ContextSegment[] {
  const whole = breakdown.limit && breakdown.limit > 0 ? breakdown.limit : breakdown.used;
  const share = (tokens: number) => (whole > 0 ? (tokens / whole) * 100 : 0);
  const segments: ContextSegment[] = breakdown.parts
    .filter((part) => part.tokens > 0)
    .map((part) => ({
      key: part.key,
      name: CONTEXT_PART_NAMES[part.key] ?? part.key,
      tokens: part.tokens,
      estimated: part.estimated,
      percent: share(part.tokens),
    }));
  if (breakdown.free && breakdown.free > 0) {
    segments.push({ key: "free", name: "Free", tokens: breakdown.free, estimated: false, percent: share(breakdown.free) });
  }
  return segments;
}
