/** What went wrong, in a line for the person holding the phone: the error's own message, cut short. */
export function errorSummary(error: unknown, max = 200): string {
  const message = (error instanceof Error ? error.message : typeof error === "string" ? error : "").replace(/\s+/g, " ").trim();
  if (!message) return "Something went wrong while drawing it.";
  return message.length > max ? `${message.slice(0, max - 1).trimEnd()}…` : message;
}
