/**
 * What fills a session's context, from `GET /api/sessions/{id}/context/breakdown`: setup, the user's messages, the
 * agent's replies, tool results and a compaction summary, plus the free space. The parts add up to the harness's own
 * total; a part marked `estimated` is Fleet's guess from the transcript (about four characters a token).
 */

/** The user preference behind the switch in Settings → Labs. */
export const CONTEXT_BREAKDOWN_PREFERENCE_KEY = "ContextBreakdown";

export type ContextPartKey = "setup" | "user" | "agent" | "tools" | "summary";

/** One named piece of a part, such as "MCP tools" in the setup, when the harness names them. */
export interface ContextBreakdownRow {
  name: string;
  tokens: number;
}

export interface ContextBreakdownPart {
  key: ContextPartKey;
  tokens: number;
  estimated: boolean;
  rows?: ContextBreakdownRow[] | null;
}

/** One of the biggest tool results in the context; `count` above 1 means the same call came back that many times. */
export interface ContextBreakdownItem {
  label: string;
  tokens: number;
  estimated: boolean;
  count: number;
  /** The message and tool call the jump goes to. */
  messageId: string;
  toolCallId: string;
}

export interface ContextBreakdown {
  sessionId: string;
  used: number;
  limit?: number | null;
  compactsAt?: number | null;
  free?: number | null;
  parts: ContextBreakdownPart[];
  items?: ContextBreakdownItem[] | null;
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
  /** What the part is made of, when the harness names it. */
  rows: ContextBreakdownRow[];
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
      rows: part.rows ?? [],
      percent: share(part.tokens),
    }));
  if (breakdown.free && breakdown.free > 0) {
    segments.push({ key: "free", name: "Free", tokens: breakdown.free, estimated: false, rows: [], percent: share(breakdown.free) });
  }
  return segments;
}

/**
 * The line under the legend, by what's estimated: all of it (the harness gives only a total), some of it (setup comes from
 * the harness, the conversation is split by Fleet), or none (the harness gave every part).
 */
export function contextBreakdownNote(breakdown: ContextBreakdown, harnessName: string | undefined): string {
  const parts = breakdown.parts.filter((part) => part.tokens > 0);
  const estimated = parts.filter((part) => part.estimated);
  const harness = harnessName ?? "the harness";
  if (estimated.length === 0) return `Every part comes from ${harness} itself.`;
  if (estimated.length === parts.length) return "Figures marked about are Fleet's estimate. The total is the harness's own.";
  return `Setup comes from ${harness}. Figures marked about are Fleet's estimate; the total is ${harness}'s own.`;
}
