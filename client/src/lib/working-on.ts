/**
 * What "Working" is waiting on: the tool call that is running, named as its row names it, with its own time. When your
 * message sent into the turn (steered) sits below that call and the harness reads a steer at its next step, it says
 * the message waits. Harness-neutral: the delivery comes from the harness's `steerDelivery` capability.
 */
import type { AccumulatedMessage } from "@/lib/client-types";
import { toolStatus } from "@/components/session/activity-stream-tool-card";
import { formatDuration } from "@/lib/format";
import { getTool } from "@/lib/tools";
import { toolInput } from "@/components/session/activity-stream-tool-card";
import { getToolLabel } from "@/lib/tool-labels";

export interface WorkingOn {
  /** The longest-running call's name, as its row shows it (Bash, Web Fetch). */
  name: string;
  /** When it started, in epoch milliseconds; null when the harness gave no start. */
  since: number | null;
  /** How many other calls run besides it. */
  more: number;
  /** Your steered message sits below the call and the harness reads it only when the call finishes. */
  held: boolean;
  /** What the newest running call is doing, as the live line says it: "Reading src/index.ts", "Running bun test". */
  ticker: string;
}

const VERBS: Partial<Record<string, string>> = {
  read: "Reading",
  search: "Searching",
  edit: "Editing",
  shell: "Running",
  web: "Fetching",
  subagent: "Delegating",
  skill: "Loading",
  plan: "Planning",
};

/** A running call as one present-tense line: "Reading src/index.ts", "Running bun test". */
export function tickerText(tool: string, input: Record<string, unknown> | null): string {
  const resolved = getTool(tool);
  const verb = VERBS[resolved.category];
  // A shell call is named by its command, not by the description the agent gave it.
  const command = resolved.category === "shell" && typeof input?.command === "string" ? input.command.trim().split("\n")[0]! : "";
  const label = command || getToolLabel(tool, input);
  const heading = resolved.heading ?? tool;
  const object = label && label.toLowerCase() !== heading.toLowerCase() ? label : "";
  const short = object.length > 60 ? `${object.slice(0, 59)}…` : object;
  if (!verb) return short ? `${heading} ${short}` : heading;
  return short ? `${verb} ${short}` : verb;
}

function startedAt(state: unknown): number | null {
  const time = (state as { time?: { start?: unknown } } | null)?.time;
  return typeof time?.start === "number" ? time.start : null;
}

export function workingOn(messages: readonly AccumulatedMessage[], steerDelivery: string | null | undefined): WorkingOn | null {
  const running: { name: string; since: number | null; index: number; ticker: string }[] = [];
  messages.forEach((message, index) => {
    if (message.role !== "assistant") return;
    for (const part of message.parts ?? []) {
      if (part.type !== "tool" || toolStatus(part) !== "running") continue;
      // A harness that keeps no start on the call: the message that holds it began about then.
      const since = startedAt(part.state) ?? message.createdAt ?? null;
      running.push({ name: getTool(part.tool).heading ?? part.tool, since, index, ticker: tickerText(part.tool, toolInput(part)) });
    }
  });
  if (running.length === 0) return null;

  const first = running.reduce((best, item) => ((item.since ?? Infinity) < (best.since ?? Infinity) ? item : best));
  const held = steerDelivery === "next-step"
    && messages.some((message, index) => index > first.index && message.role === "user" && message.steered === true);
  return { name: first.name, since: first.since, more: running.length - 1, held, ticker: running[running.length - 1]!.ticker };
}

/** "Bash running 10 min", "Bash running 10 min +2 more", and the held sentence after it. */
export function workingOnText(work: WorkingOn, now: number): string {
  const time = work.since === null ? "" : ` ${formatDuration(now - work.since, { precision: "minutes" })}`;
  const line = `${work.name} running${time}${work.more > 0 ? ` +${work.more} more` : ""}`;
  return work.held ? `${line}. Your message goes to the agent when it finishes.` : line;
}
