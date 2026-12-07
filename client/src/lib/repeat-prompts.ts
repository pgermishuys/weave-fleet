import { formatDate } from "@/lib/format";

/** The server's answer to "have I sent this before?" after a send: like prompts in `sessions` other sessions. */
export interface RepeatPromptMatch {
  sessions: number;
  /** The first day one of them was sent, yyyy-MM-dd on the machine. */
  since: string;
  /** The prompt with its particulars (paths, URLs, #123, code) shown as "…". */
  text: string;
  variables: string[];
}

/** "Like 3 earlier prompts (since 28 Nov). Keep it?" */
export function describeRepeat(match: RepeatPromptMatch, now = Date.now()): string {
  const [year, month, day] = match.since.split("-").map(Number);
  const since = year && month && day ? formatDate(new Date(year, month - 1, day), { now }) : "";
  const prompts = match.sessions === 1 ? "1 earlier prompt" : `${match.sessions} earlier prompts`;
  return since ? `Like ${prompts} (since ${since}). Keep it?` : `Like ${prompts}. Keep it?`;
}
