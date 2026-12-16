import type { AccumulatedToolPart } from "@/lib/client-types";
import { backgroundWorkId, type BackgroundState } from "@/lib/background-work";
import { isWorkRunning, type RunningWorkItem } from "@/lib/running-work";
import { parseUnifiedDiff } from "@/lib/diff-parser";
import { getToolLabel } from "@/lib/tool-labels";
import { parseToolOutput } from "@/lib/tool-output";
import { asRecord, getTool } from "@/lib/tools";
import { pageAddress } from "@/lib/server-canvas";
import { pageChoiceRowTitle } from "@/lib/page-choice";
import { readMcpViewRef, type McpViewRef } from "@/lib/mcp-views";

export interface DiffLine {
  type: "add" | "remove" | "context";
  content: string;
  oldLineNumber?: number;
  newLineNumber?: number;
}

/** The session a sub-agent tool call started, which its row opens. */
export interface ToolCardDelegation {
  href: string;
  childSessionId: string;
  childInstanceId: string;
  parentSessionId: string;
  /** The kind of sub-agent, such as "explore"; empty when the call doesn't say. */
  agent: string;
  task: string;
  /** "pending" | "running" | "completed" | "error" | "cancelled". */
  status: string;
  /** The sub-agent has stopped on a question of its own and waits for you in its session. */
  needsInput?: boolean;
  /** The call returned and the sub-agent works on in the background; the session is free meanwhile. */
  background?: boolean;
}

/** A screenshot the agent took, which Fleet kept so the conversation can show it under the call. */
export interface ToolCardScreenshot {
  /** Its API path; `useMachineImage` asks the session's machine for it. */
  path: string;
  /** The size it was taken at, so the thumbnail keeps its shape before the image arrives. */
  width: number;
  height: number;
}

/** A page the agent showed in the conversation, which Fleet keeps so the conversation can show it under the call. */
export interface ToolCardPage {
  /** Its address on the session's machine, `/pages/{id}/{entry}`. */
  path: string;
  /** Fleet's copy, which the conversation remembers the page's height by. */
  id: string;
  /** The file the agent showed, so a later show of the same file in the same turn can take this one's place. */
  source: string;
}

export interface ToolCardItem {
  id: string;
  title: string;
  kind?: string;
  status?: string;
  summary?: string;
  output?: string;
  diffLines?: DiffLine[];
  initiallyCollapsed?: boolean;
  preview?: string;
  isPatternTool?: boolean;
  /** The canvas a Fleet canvas tool opened or changed, which the card can bring forward. */
  canvasId?: string;
  /** Set on a sub-agent call once its session exists; the row then opens that session. */
  delegation?: ToolCardDelegation;
  screenshot?: ToolCardScreenshot;
  page?: ToolCardPage;
  /** The view an MCP tool's result names (MCP Apps), drawn under the call when views are on in Labs. */
  mcpView?: McpViewRef;
  /** The harness's id for the call, which browser steps name. */
  callId?: string;
  /** Loaded one of Fleet's built-in skills, which the row offers to improve. */
  improvable?: boolean;
  /** What the harness passed the tool, as it sent it; undefined when the call carries none. */
  input?: Record<string, unknown>;
  /** A page call that waits for the user's pick: the row reads as waiting. */
  waiting?: boolean;
  /** How long the call ran, when the harness timed it. */
  durationMs?: number;
  /** A shell call's exit code, when the harness reports one. */
  exit?: number;
  /** The file a write call changed, and the lines it wrote (the card's diff when the harness sent none). */
  filePath?: string;
  /** The call wrote the whole file and the harness sent no diff, so `diffLines` is every line as an addition, not the change. */
  diffFromContent?: boolean;
  /** The file's real change (session diff), set for `diffFromContent` calls; null while it isn't known. */
  diffStat?: { additions: number; deletions: number } | null;
}

/**
 * Fleet's diagram and sequence canvas tools, retired with the canvases they drew (migration 064 deleted them). Old rows
 * stay as history but have nothing left to show.
 */
const RETIRED_CANVAS_TOOLS: ReadonlySet<string> = new Set(["fleet_canvas_open", "fleet_canvas_patch"]);

/**
 * The call drew a diagram or sequence canvas, which Fleet no longer keeps; any harness's name for it. `fleet_canvas_open` is
 * also the tool that opens a declared kind (Plan) now: a call whose input names a kind that isn't a diagram or a sequence is that one.
 */
export function isRetiredCanvasTool(toolName: string | undefined, input?: Record<string, unknown> | null): boolean {
  if (toolName === undefined) return false;
  const name = getTool(toolName).name;
  if (!RETIRED_CANVAS_TOOLS.has(name)) return false;
  return !(name === "fleet_canvas_open" && typeof input?.kind === "string" && input.kind !== "diagram" && input.kind !== "sequence");
}

/** The kind of sub-agent a call asked for: OpenCode names it `subagent_type`, OpenCode 2 `agent`. */
export function subagentKind(part: AccumulatedToolPart): string {
  const input = toolInput(part);
  for (const key of ["subagent_type", "agent"]) {
    const value = input?.[key];
    if (typeof value === "string" && value.trim()) return value.trim();
  }
  return "";
}

/** What the call asked the sub-agent to do, in its own words. */
export function subagentTask(part: AccumulatedToolPart): string {
  const description = toolInput(part)?.description;
  return typeof description === "string" ? description.trim() : "";
}

/** Whether a tool call ran a subagent, so its card links to the child session. Names are matched in any case. */
export function isSubagentTool(toolName: string): boolean {
  return getTool(toolName).category === "subagent";
}

const tool_output_keys = ["output", "result", "content", "error", "message", "stdout", "stderr"] as const;
const fallback_excluded_keys = new Set(["input", "status", "summary", "title", "diff", "diffLines", "patch"]);

function buildPreview(output: string | undefined, summary: string | undefined): string | undefined {
  if (output) {
    // Trailing line ends aren't lines: the count agrees with the open row's.
    const lines = output.replace(/\n+$/, "").split("\n");
    // The first line with text once its terminal codes are gone; only that far is parsed.
    let firstNonEmpty: string | undefined;
    for (const line of lines) {
      if (!line.trim()) continue;
      const plain = parseToolOutput(line).plain;
      if (plain.trim()) {
        firstNonEmpty = plain;
        break;
      }
    }

    if (!firstNonEmpty) {
      return summary ? `└ ${summary}` : undefined;
    }

    const truncated = firstNonEmpty.length > 80 
      ? `${firstNonEmpty.slice(0, 79)}…` 
      : firstNonEmpty;

    const totalLines = lines.length;
    
    if (totalLines > 1) {
      return `└ ${truncated} (${totalLines} lines)`;
    }
    
    return `└ ${truncated}`;
  }

  if (summary) {
    return `└ ${summary}`;
  }

  return undefined;
}


/**
 * The parsed input a tool was called with ("filePath", "command", …), or null when it has none.
 * Exposed so other readers of the conversation (the Turns canvas) don't re-derive tool state shapes.
 */
export function toolInput(part: AccumulatedToolPart): Record<string, unknown> | null {
  return asRecord(asRecord(part.state)?.input);
}

/** The tool's raw status: "pending" | "running" | "completed" | "error", or undefined. */
export function toolStatus(part: AccumulatedToolPart): string | undefined {
  return getStringValue(asRecord(part.state)?.status)?.toLowerCase();
}

/** The diff lines a harness attached to the call, as an array; empty when it attached none. */
export function toolDiffLines(part: AccumulatedToolPart): DiffLine[] {
  return getDiffLines(asRecord(part.state));
}

/**
 * What the card shows as the call's diff: the lines a harness attached, or else the unified diff it kept on the call
 * (`metadata.diff`, as OpenCode's edits and Claude Code's do).
 */
function cardDiffLines(part: AccumulatedToolPart): DiffLine[] {
  const attached = toolDiffLines(part);
  if (attached.length > 0) return attached;
  const text = toolDiffText(part);
  return text ? parseUnifiedDiff(text).lines : [];
}

/**
 * The screenshot Fleet kept for the call, from `metadata.screenshot` ({ sessionId, id, width, height }). The harness
 * keeps metadata with the call, so it's there after a reload too. The session is Fleet's, and can be the parent's:
 * a sub-agent's shot is kept under the session you started.
 */
export function toolScreenshot(part: AccumulatedToolPart): ToolCardScreenshot | undefined {
  const shot = asRecord(asRecord(asRecord(part.state)?.metadata)?.screenshot);
  const sessionId = getStringValue(shot?.sessionId);
  const id = getStringValue(shot?.id);
  const width = getNumberValue(shot?.width);
  const height = getNumberValue(shot?.height);
  if (!sessionId || !id || !width || !height) return undefined;

  return {
    path: `/api/sessions/${encodeURIComponent(sessionId)}/screenshots/${encodeURIComponent(id)}`,
    width,
    height,
  };
}

/**
 * The page the call showed in the conversation, from `metadata.page` ({ id, entry }), kept with the call like a
 * screenshot, so it's there after a reload too.
 */
export function toolPage(part: AccumulatedToolPart): ToolCardPage | undefined {
  const page = asRecord(asRecord(asRecord(part.state)?.metadata)?.page);
  const id = getStringValue(page?.id);
  const entry = getStringValue(page?.entry);
  if (!id || !entry) return undefined;
  return { path: pageAddress({ pageId: id, entry }), id, source: getStringValue(toolInput(part)?.path) ?? "" };
}

/**
 * The messages with each page an agent showed again in the same turn left out: it fixed the page (Fleet's check found
 * something) and showed it again, so only the last version is drawn. The calls themselves stay. Pages of earlier turns
 * stay as they were, since each answer keeps the page it showed. A turn starts at each message of yours.
 */
export function withoutRedrawnPages<T extends { role: string; tools?: ToolCardItem[] }>(messages: T[]): T[] {
  const redrawn = new Set<ToolCardItem>();
  let lastInTurn = new Map<string, ToolCardItem>();
  for (const message of messages) {
    if (message.role === "user") lastInTurn = new Map();
    for (const tool of message.tools ?? []) {
      if (!tool.page?.source) continue;
      const earlier = lastInTurn.get(tool.page.source);
      if (earlier) redrawn.add(earlier);
      lastInTurn.set(tool.page.source, tool);
    }
  }
  if (redrawn.size === 0) return messages;
  return messages.map((message) => message.tools?.some((tool) => redrawn.has(tool))
    ? { ...message, tools: message.tools.map((tool) => (redrawn.has(tool) ? { ...tool, page: undefined } : tool)) }
    : message);
}

/** Anything on the call's state or metadata that looks like a unified diff, as text. */
export function toolDiffText(part: AccumulatedToolPart): string | undefined {
  const state = asRecord(part.state);
  const metadata = asRecord(state?.metadata);
  for (const candidate of [state?.diff, state?.patch, metadata?.diff, metadata?.patch]) {
    const text = getStringValue(candidate);
    if (text) return text;
  }
  return undefined;
}

/**
 * A tool call as its card. `finishedBackgroundWork` says how work the call moved into the background ended, by handle:
 * a backgrounded call is still running as far as the call itself goes, and only its notice says it's done. `work` is
 * the running-work item the call started, when Fleet has one: it says the same for every harness.
 */
export function toToolCardItem(
  part: AccumulatedToolPart,
  finishedBackgroundWork?: ReadonlyMap<string, BackgroundState>,
  work?: RunningWorkItem | null,
): ToolCardItem {
  const state = asRecord(part.state);
  const input = asRecord(state?.input);
  const output = getToolOutput(state);
  const summary = getStringValue(state?.summary);
  const shownTitle = getTool(part.tool).titledFromAnswer ? getStringValue(state?.title) : undefined;
  const pickTitle = getTool(part.tool).name === "fleet_page_show"
    ? pageChoiceRowTitle(input, toolStatus(part), asRecord(state?.metadata))
    : undefined;
  const title = pickTitle ?? shownTitle ?? (getToolLabel(part.tool, input) || part.tool);
  const canvasId = isRetiredCanvasTool(part.tool, input) ? undefined : getStringValue(asRecord(state?.metadata)?.canvasId);
  const status = workStatus(work) ?? backgroundStatus(part, finishedBackgroundWork) ?? formatToolStatus(state?.status);

  return {
    id: part.partId,
    title,
    kind: part.tool,
    status,
    summary,
    output,
    diffLines: cardDiffLines(part),
    initiallyCollapsed: state?.status !== "error",
    preview: buildPreview(output, summary),
    isPatternTool: getTool(part.tool).patternLabel,
    canvasId,
    screenshot: toolScreenshot(part),
    page: toolPage(part),
    mcpView: toolStatus(part) === "completed" ? readMcpViewRef(asRecord(state?.metadata)) : undefined,
    callId: part.callId,
    input: input ?? undefined,
    durationMs: toolDurationMs(state),
    exit: getNumberValue(asRecord(state?.metadata)?.exit) ?? getNumberValue(asRecord(state?.metadata)?.exitCode),
    waiting: pickTitle !== undefined && toolStatus(part) !== "completed" && toolStatus(part) !== "error" ? true : undefined,
  };
}

/** How long a call ran, from the start and end times the harness kept on its state (ms); undefined when it kept none. */
export function toolDurationMs(state: Record<string, unknown> | null): number | undefined {
  const time = asRecord(state?.time);
  const start = getNumberValue(time?.start);
  const end = getNumberValue(time?.end);
  return start !== undefined && end !== undefined && end >= start ? end - start : undefined;
}

const BACKGROUND_STATE_TO_STATUS: Record<BackgroundState, string> = {
  completed: "Completed",
  error: "Error",
  // One Stop, one word: the strip and the Agents tab say "stopped" too.
  cancelled: "Stopped",
};

/**
 * What a call shows from the work it started: "Background" while that work runs on after the call returned (a
 * Claude Code call reports itself done at once, so without this it would read done while the strip says running),
 * "Stopped" once Fleet stopped it. Otherwise the call's own state says it.
 */
function workStatus(work: RunningWorkItem | null | undefined): string | undefined {
  if (!work) return undefined;
  if (isWorkRunning(work)) return work.background ? "Background" : undefined;
  return work.endedReason === "cancelled" ? "Stopped" : undefined;
}

/** What a call that went to the background shows: "Background" while its work runs, then how the work ended. */
function backgroundStatus(
  part: AccumulatedToolPart,
  finished?: ReadonlyMap<string, BackgroundState>,
): string | undefined {
  const id = backgroundWorkId(part.state);
  if (!id) return undefined;
  const ended = finished?.get(id);
  return ended ? BACKGROUND_STATE_TO_STATUS[ended] : "Background";
}

function getToolOutput(state: Record<string, unknown> | null): string | undefined {
  if (!state) {
    return undefined;
  }

  for (const key of tool_output_keys) {
    if (Object.hasOwn(state, key)) {
      const value = state[key];
      if (value != null) {
        return stringifyToolValue(value);
      }
    }
  }

  if (Object.keys(state).length === 0) {
    return undefined;
  }

  const fallbackState = Object.fromEntries(
    Object.entries(state).filter(([key]) => !fallback_excluded_keys.has(key)),
  );

  return Object.keys(fallbackState).length > 0
    ? stringifyToolValue(fallbackState)
    : undefined;
}

function getDiffLines(state: Record<string, unknown> | null): DiffLine[] {
  const candidates = [state?.diffLines, state?.diff, state?.patch];

  for (const candidate of candidates) {
    const lines = normalizeDiffLines(candidate);

    if (lines.length > 0) {
      return lines;
    }
  }

  return [];
}

function normalizeDiffLines(value: unknown): DiffLine[] {
  if (!Array.isArray(value)) {
    return [];
  }

  return value.flatMap((entry) => {
    const record = asRecord(entry);
    const content = getStringValue(record?.content) ?? getStringValue(record?.text) ?? getStringValue(record?.line);
    const type = getStringValue(record?.type) ?? inferDiffType(content);

    if (!content || !type || !isDiffType(type)) {
      return [];
    }

    return [{
      type,
      content,
      oldLineNumber: getNumberValue(record?.oldLineNumber),
      newLineNumber: getNumberValue(record?.newLineNumber),
    } satisfies DiffLine];
  });
}

function inferDiffType(content: string | undefined): DiffLine["type"] | null {
  if (!content) {
    return null;
  }

  if (content.startsWith("+")) {
    return "add";
  }

  if (content.startsWith("-")) {
    return "remove";
  }

  return "context";
}

function isDiffType(value: string): value is DiffLine["type"] {
  return value === "add" || value === "remove" || value === "context";
}

function formatToolStatus(value: unknown): string {
  const status = getStringValue(value);
  if (!status) {
    return "Pending";
  }

  return status.charAt(0).toUpperCase() + status.slice(1);
}

function stringifyToolValue(value: unknown): string | undefined {
  if (typeof value === "string") {
    return value;
  }

  if (value == null) {
    return undefined;
  }

  try {
    return JSON.stringify(value, null, 2);
  } catch {
    return String(value);
  }
}

function getStringValue(value: unknown): string | undefined {
  return typeof value === "string" && value.trim() ? value : undefined;
}

function getNumberValue(value: unknown): number | undefined {
  return typeof value === "number" && Number.isFinite(value) ? value : undefined;
}
