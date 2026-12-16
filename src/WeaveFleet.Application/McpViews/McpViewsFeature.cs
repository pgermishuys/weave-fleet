using WeaveFleet.Domain.Repositories;

namespace WeaveFleet.Application.McpViews;

/// <summary>
/// Whether views from MCP tools (MCP Apps) are on for the current user (Settings → Labs → Views from MCP tools). Off by
/// default; with it off Fleet asks no harness for a view, serves none, and starts OpenCode 2 as before.
/// </summary>
public sealed class McpViewsFeature(IUserPreferenceRepository preferences)
{
    public const string PreferenceKey = "McpViews";

    public const string TurnedOffMessage = "Views from MCP tools are off. Turn them on in Settings → Labs.";

    public async Task<bool> IsEnabledAsync()
        => string.Equals(await preferences.GetAsync(PreferenceKey).ConfigureAwait(false), "true", StringComparison.OrdinalIgnoreCase);
}
