/**
 * A session's status, shown only on its row in the sessions list.
 * States that need the user get words and colour. A working session shows no
 * word, because its glyph animates. Everything else shows how long ago the
 * session was last active.
 */
import type { SessionListItem } from "@/api/client";
import { limitName } from "@/lib/turn-retry";
import { interruptionRowLabel } from "@/lib/session-interruption";
import { describeRetry, retryShortLabel, type RetryStatus } from "@/lib/retry-status";
import { formatCountdown, formatDateTime, formatRelative, formatWhen, toTimestamp } from "@/lib/format";

export type SessionRowTone = "attention" | "working" | "retry" | "error" | "quiet";

export interface SessionRowStatus {
  /** Short text on the right of the row. Empty while the session works. */
  label: string;
  tone: SessionRowTone;
  /** The state in words, for the glyph's tooltip and screen readers. */
  description: string;
  /** The label's tooltip: when it's a time, the exact one. */
  title?: string;
}

/**
 * How far a quiet session's row fades back: 0 at full contrast, 1 after a day
 * without activity, 2 after three days. Rows never move; only contrast changes.
 */
export type SessionRowDim = 0 | 1 | 2;

const DAY_MS = 24 * 60 * 60_000;

/** Statuses where something is going on. Only these get a glyph on the row. */
const LIVE_STATUSES = new Set(["active", "waiting_input", "error"]);

export function isSessionLive(item: SessionListItem): boolean {
  return LIVE_STATUSES.has(item.sessionStatus);
}

/**
 * When a row was last active: for a row of the sidebar's tree, the newest activity in it or under it (what the tree is
 * ordered by), else the session's own last update.
 */
export function lastActivityOf(item: SessionListItem): string | number | undefined {
  const treeAt = (item as { treeActivityAt?: string }).treeActivityAt;
  if (treeAt) return treeAt;
  const time = item.session.time;
  return time?.updated ?? time?.created;
}

/** Live sessions never dim, nor does a row with work running in the background. Everything else fades by its last activity. */
export function sessionRowDim(item: SessionListItem, now: number, runningCount = 0): SessionRowDim {
  if (isSessionLive(item) || runningCount > 0) return 0;

  const ts = toTimestamp(lastActivityOf(item) ?? "");
  if (!Number.isFinite(ts)) return 0;

  const age = now - ts;
  if (age >= 3 * DAY_MS) return 2;
  if (age >= DAY_MS) return 1;
  return 0;
}

/** A working session on a machine that stopped answering: it can't be known to work still. */
const NOT_ANSWERING: SessionRowStatus = {
  label: "Not answering",
  tone: "quiet",
  description: "Its machine isn't answering. It was working when last heard.",
};

/** `machineAnswering`: false while the session's machine isn't answering (`useMachinesStore().isAnswering`). */
export function sessionRowStatus(item: SessionListItem, now: number, machineAnswering = true): SessionRowStatus {
  if (!machineAnswering && item.sessionStatus === "active") return NOT_ANSWERING;
  switch (item.sessionStatus) {
    case "waiting_input":
      return { label: "Needs input", tone: "attention", description: "Needs input" };
    case "error":
      return { label: "Error", tone: "error", description: "Error" };
    case "active":
      if (item.activityStatus === "retry") {
        const retry = sessionRetry(item);
        return { label: retryShortLabel(retry), tone: "retry", description: describeRetry(retry, now) };
      }
      return {
        label: "",
        tone: "working",
        description: item.activityStatus === "delegating" ? "Delegating" : "Working",
      };
    case "completed":
      return { label: "Done", tone: "quiet", description: "Done" };
    case "disconnected":
      return { label: "Offline", tone: "quiet", description: "Offline" };
    default: {
      // A Fleet restart cut the last turn off, and nobody has carried on yet.
      if (item.interrupted) {
        const label = interruptionRowLabel(item.interrupted);
        return { label, tone: "retry", description: label };
      }
      // A limit stopped its last turn and Fleet tries again by itself.
      const retry = item.scheduledRetry;
      if (retry) {
        const clock = formatWhen(retry.dueAt, { now });
        return {
          label: `Retry ${clock}`,
          tone: "retry",
          description: `Stopped by ${limitName(retry.kind)}. Fleet tries again at ${clock} (${formatCountdown(toTimestamp(retry.dueAt) - now) || "now"})`,
        };
      }
      // The last turn stopped on an error and nobody has carried on: not the same as a quiet idle.
      if (item.failed) {
        const reason = item.failed.message.trim();
        const description = reason ? `Last turn failed: ${reason}` : "Last turn failed";
        return { label: "Failed", tone: "error", description };
      }
      const at = lastActivityOf(item);
      return {
        label: formatRelative(at, { now, compact: true }),
        tone: "quiet",
        description: "Idle",
        title: formatDateTime(at, { now }) || undefined,
      };
    }
  }
}

/** What a retrying session's row knows of the retry, from the activity_status push. */
export function sessionRetry(item: SessionListItem): RetryStatus {
  return {
    attempt: item.retryAttempt,
    maxAttempts: item.retryMaxAttempts,
    message: item.retryMessage,
    next: item.retryNext,
  };
}
