namespace WeaveFleet.Infrastructure.Harnesses.OpenCode2;

/// <summary>
/// V2's MCP Apps (views from MCP tools) are behind its <c>mcp_apps</c> flag, off in releases. Fleet turns it on through
/// <c>OPENCODE_FLAGS</c> for a server whose owner switched views on in Labs, keeping whatever flags the user set there.
/// </summary>
internal static class McpAppsFlags
{
    public const string Variable = "OPENCODE_FLAGS";

    public const string Flag = "mcp_apps";

    /// <summary><paramref name="flags"/> (a comma-separated list, maybe none) with <see cref="Flag"/> on.</summary>
    public static string With(string? flags)
    {
        var list = (flags ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(flag => !string.Equals(flag, Flag, StringComparison.Ordinal) && !string.Equals(flag, "-" + Flag, StringComparison.Ordinal))
            .ToList();
        list.Add(Flag);
        return string.Join(',', list);
    }
}
