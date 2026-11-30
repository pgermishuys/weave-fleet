/**
 * Slash command parsing utilities.
 * Used to detect and parse /command-style input before routing to the SDK command API.
 */

import type { SlashCommand } from "./domain-events";
import { extractText } from "./markdown-utils";

/** A slash command as the user typed it: `/name arguments`. */
export function formatSlashCommand(command: SlashCommand): string {
  return command.arguments ? `/${command.name} ${command.arguments}` : `/${command.name}`;
}

export interface ParsedSlashCommand {
  /** The command name without the leading slash, e.g. "metrics" */
  command: string;
  /** Everything after the command name (trimmed), e.g. "arg1 arg2" */
  args: string;
}

/**
 * Parses a slash command string into its command name and arguments.
 * Returns null if the text does not start with a slash or has no command name.
 */
export function parseSlashCommand(text: string): ParsedSlashCommand | null {
  const trimmed = text.trimStart();
  if (!trimmed.startsWith("/")) return null;

  // Strip the leading slash and split on whitespace
  const withoutSlash = trimmed.slice(1);
  const spaceIndex = withoutSlash.search(/\s/);

  let command: string;
  let args: string;

  if (spaceIndex === -1) {
    command = withoutSlash;
    args = "";
  } else {
    command = withoutSlash.slice(0, spaceIndex);
    args = withoutSlash.slice(spaceIndex + 1).trim();
  }

  // A first word that can't be a command name ("/tmp/notes are stale", "/src/index.ts fails") is a message, not a
  // command. The rule is the server's (CommandOptions.Validate), so nothing that reaches /command is refused for its name.
  if (!isCommandName(command)) return null;

  return { command, args };
}

/** The longest command name the server takes. */
const MAX_COMMAND_NAME_LENGTH = 64;

/** Letters, digits, hyphens, underscores and colons ("review", "plugin:deploy"), as `CommandOptions.Validate` allows. */
const COMMAND_NAME = /^[\p{L}\p{Nd}_:-]+$/u;

/** Whether `name` is something a harness could have as a command, as against a path or any other word. */
export function isCommandName(name: string): boolean {
  return name.length > 0 && name.length <= MAX_COMMAND_NAME_LENGTH && COMMAND_NAME.test(name);
}

/**
 * Returns true if the given text represents a slash command (starts with /).
 */
export function isSlashCommand(text: string): boolean {
  return text.trimStart().startsWith("/");
}

/**
 * Extracts the slash command text from a render node (e.g. the children of an
 * inline `<code>` element). Returns the trimmed slash command string (e.g.
 * `"/start-work"` or `"/compact arg1 arg2"`) if the node's text content is
 * exactly a valid slash command, or `null` otherwise.
 *
 * Uses `extractText` from markdown-utils to recursively flatten node trees
 * to a plain string before parsing.
 */
export function extractSlashCommandText(children: unknown): string | null {
  const text = extractText(children).trim();
  if (!text) return null;
  const parsed = parseSlashCommand(text);
  if (!parsed) return null;
  // Rebuild the full command string (slash + command + optional args)
  const full = parsed.args ? `/${parsed.command} ${parsed.args}` : `/${parsed.command}`;
  // Only return if the original text matches the reconstructed command exactly
  // (guards against prose like "run /start-work now" slipping through)
  if (text !== full) return null;
  return full;
}
