namespace WeaveFleet.Domain.Harnesses;

/// <summary>
/// The harness wouldn't read a resource for an MCP tool's view: the server isn't connected, it has no such resource,
/// or the user said no. The message says why in words the card can show.
/// </summary>
public sealed class McpViewRefusedException(string message, Exception? inner = null) : Exception(message, inner);
