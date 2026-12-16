/**
 * How an agent's permission ask is worded, in one place: the heading, what "Don't ask again" covers, and the inbox's
 * one-line preview. The kinds are the server's (`Permissions.Classify`): read, edit, shell, web, other.
 */
import { getTool, type ToolCategory } from "./registry";

export type PermissionKindName = "read" | "edit" | "shell" | "web" | "other";

/** Tools the server classifies as reads that read nothing: their asks keep the tool's name. */
const NOT_FILE_READS: ReadonlySet<ToolCategory> = new Set(["plan", "subagent", "skill", "fleet", "question"]);

interface Ask {
  kind: PermissionKindName | string;
  tool: string;
  always?: readonly string[];
  title?: string | null;
  /** Set on Fleet's own ask about sending work to another machine. */
  handoff?: { machine: string; task?: string | null } | null;
  /** Set when a view an MCP tool returned asks to call one of its server's tools: the server's name. */
  view?: string | null;
}

/** "Run a command", "Edit a file", …: what the agent wants, as the ask's heading. */
export function permissionHeading(ask: Pick<Ask, "kind" | "tool"> & Partial<Pick<Ask, "title" | "handoff" | "view">>): string {
  if (ask.handoff) return ask.title ?? `Send work to ${ask.handoff.machine}`;
  if (ask.view) return `The ${ask.view} view wants to call a tool`;
  switch (ask.kind) {
    case "shell": return "Run a command";
    case "edit": return "Edit a file";
    // The server calls todowrite, task, skill and fleet_* asks reads too; those keep the tool's own name.
    case "read": return NOT_FILE_READS.has(getTool(ask.tool).category) ? `Use ${ask.tool}` : "Read a file";
    case "web": return "Go online";
    default: return ask.tool === "external_directory" ? "Work outside the folder" : `Use ${ask.tool}`;
  }
}

/** What "Don't ask again" covers: the harness's patterns, or the whole kind of thing when there are none. */
export function dontAskAgainWording(ask: Pick<Ask, "kind" | "tool" | "always"> & Partial<Pick<Ask, "handoff" | "title" | "view">>): { lead: string; code: string | null } {
  // A view's call: "Always" lets that tool of that view run unasked for the rest of the session.
  if (ask.view) return { lead: "Always allow for this session", code: null };
  // Fleet's ask about another machine: "always" saves that machine's setting.
  if (ask.handoff) return { lead: `Always for ${ask.handoff.machine}`, code: null };
  // A canvas action's ask: "Always" saves a rule for this action on this canvas only, and the words say so.
  if (ask.tool === "fleet_canvas_act") {
    const [action, ...canvas] = (ask.title ?? "").split(" · ");
    if (action && canvas.length > 0) {
      const verb = /^[A-Z][a-z]/.test(action) ? action[0]!.toLowerCase() + action.slice(1) : action;
      return { lead: `Don't ask again to ${verb} on ${canvas.join(" · ")}`, code: null };
    }
  }
  const patterns = (ask.always ?? []).filter((pattern) => pattern !== "*");
  if (patterns.length > 0) return { lead: "Don't ask again for", code: patterns.join(", ") };
  switch (ask.kind) {
    case "edit": return { lead: "Don't ask again for file edits", code: null };
    case "shell": return { lead: "Don't ask again for commands", code: null };
    case "web": return { lead: "Don't ask again for web access", code: null };
    default: return { lead: "Don't ask again for", code: ask.tool };
  }
}

/** The one-line preview of a pending ask: "Wants to run `git push`". */
export function askPreviewWording(ask: Pick<Ask, "kind" | "tool" | "title"> & Partial<Pick<Ask, "handoff">>): { lead: string; detail: string | null; code: boolean } {
  if (ask.handoff) return { lead: `Wants to send work to ${ask.handoff.machine}`, detail: ask.handoff.task ?? null, code: false };
  const what = ask.title || ask.tool;
  switch (ask.kind) {
    case "shell": return { lead: "Wants to run", detail: what, code: true };
    case "edit": return { lead: "Wants to edit", detail: what, code: true };
    case "read": return { lead: "Wants to read", detail: what, code: true };
    case "web": return { lead: "Wants to open", detail: what, code: true };
    default: return { lead: `Wants to use ${ask.tool}`, detail: ask.title ?? null, code: !!ask.title };
  }
}

/** A rule from the Allowed list, as the server sends it (`PermissionRuleView`). */
export interface AllowedRule {
  id: string;
  kind: PermissionKindName | string;
  tool: string;
  patterns: readonly string[];
  createdAt: string;
}

/**
 * One row of the Allowed list, in plain words: "Run `bun test*` without asking". `broad` is set when the rule covers
 * every use of the kind of thing (no pattern), which the list tints as a warning.
 */
export function allowedRuleWording(rule: Pick<AllowedRule, "kind" | "tool" | "patterns">): { lead: string; code: string | null; tail: string; broad: boolean } {
  const patterns = rule.patterns.filter((pattern) => pattern !== "*");
  const broad = patterns.length === 0;
  const tail = " without asking";
  // A canvas action's Always: one pattern, "kind:canvasId:action" (CanvasActionGate on the server).
  if (rule.tool === "fleet_canvas_act" && patterns.length === 1) {
    const [kind, , ...action] = patterns[0]!.split(":");
    if (kind && action.length > 0) return { lead: "Run", code: action.join(":"), tail: ` on the ${kind} canvas without asking`, broad: false };
  }
  // A view's Always (views from MCP tools): one pattern, "server:tool" (McpViewGate on the server).
  if (rule.tool === "mcp_view" && patterns.length === 1) {
    const [server, ...tool] = patterns[0]!.split(":");
    if (server && tool.length > 0) return { lead: `Let the ${server} view call`, code: tool.join(":"), tail, broad: false };
  }
  const code = broad ? null : patterns.join(", ");
  switch (rule.kind) {
    case "shell": return { lead: broad ? "Run any command" : "Run", code, tail, broad };
    case "edit": return { lead: broad ? "Edit files" : "Edit", code, tail, broad };
    case "web": return { lead: broad ? "Go online" : "Go online:", code, tail, broad };
    // Another tool: named, with the patterns when there are any.
    default: return { lead: "Use", code: broad ? rule.tool : `${rule.tool} on ${patterns.join(", ")}`, tail, broad };
  }
}
