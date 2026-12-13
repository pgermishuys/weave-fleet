using WeaveFleet.Application.Users;
using WeaveFleet.Domain.Repositories;

namespace WeaveFleet.Application.Canvases;

/// <summary>
/// Whether declared canvas kinds (Plan) are on for the current user (Settings → Labs → Canvas kinds). Off by default; with
/// it off the agent has no <c>fleet_canvas_kinds</c>, <c>fleet_canvas_open</c> or <c>fleet_canvas_write</c>, and Fleet answers
/// nothing about kinds.
/// </summary>
public sealed class CanvasKindsFeature(IUserPreferenceRepository preferences)
{
    public const string PreferenceKey = "CanvasKinds";

    public const string TurnedOffMessage = "Canvas kinds are turned off in Fleet's Settings (Labs).";

    /// <summary>Set to <c>1</c> for an OpenCode process started with canvas kinds on: its plugin adds the three tools.</summary>
    public const string EnvironmentVariable = "FLEET_CANVAS_KINDS";

    public async Task<bool> IsEnabledAsync()
        => string.Equals(await preferences.GetAsync(PreferenceKey).ConfigureAwait(false), "true", StringComparison.OrdinalIgnoreCase);
}
