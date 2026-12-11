using System.Text.Json;
using System.Text.Json.Serialization;
using WeaveFleet.Application.Events;

namespace WeaveFleet.Application.Sessions.Tree;

/// <summary>The <c>session_changed</c> event: something the session tree shows about the session changed. Null project: Scratch.</summary>
public sealed record SessionChangedPayload(
    string SessionId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ProjectId);

/// <summary>The <c>session_activity</c> event: the session's last activity moved to <paramref name="At"/> (ISO 8601 UTC).</summary>
public sealed record SessionActivityPayload(string SessionId, string At);

/// <summary>
/// The events on the <c>sessions</c> topic that keep the sidebar's session tree up to date without polling, beside
/// <c>session_created</c>, <c>session_archived</c>, <c>session_unarchived</c>, <c>session_deleted</c> and
/// <c>activity_status</c>.
/// </summary>
public static class SessionTreeEvents
{
    public const string Topic = "sessions";

    /// <summary>Renamed, moved to another project, pinned or unpinned, moved out of or back under its parent, tags changed.</summary>
    public const string Changed = "session_changed";

    /// <summary>Its last activity moved (a turn started).</summary>
    public const string Activity = "session_activity";

    public static Task BroadcastChangedAsync(IEventBroadcaster broadcaster, string sessionId, string? projectId, string? userId, CancellationToken ct = default)
        => broadcaster.BroadcastAsync(Topic, Changed,
            JsonSerializer.SerializeToElement(new SessionChangedPayload(sessionId, projectId), ApplicationJsonContext.Default.SessionChangedPayload),
            userId, ct);

    public static Task BroadcastActivityAsync(IEventBroadcaster broadcaster, string sessionId, string at, string? userId, CancellationToken ct = default)
        => broadcaster.BroadcastAsync(Topic, Activity,
            JsonSerializer.SerializeToElement(new SessionActivityPayload(sessionId, at), ApplicationJsonContext.Default.SessionActivityPayload),
            userId, ct);
}
