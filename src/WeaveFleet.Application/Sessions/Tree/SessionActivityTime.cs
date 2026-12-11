using System.Globalization;

namespace WeaveFleet.Application.Sessions.Tree;

/// <summary>
/// How <c>sessions.last_activity_at</c> is written: UTC to the millisecond, <c>yyyy-MM-ddTHH:mm:ss.fffZ</c>, the same
/// as migration 079's backfill, so the column sorts as text. Other session times use other ISO forms; read them with
/// <see cref="TryParse"/>.
/// </summary>
public static class SessionActivityTime
{
    private const string Pattern = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    public static string Format(DateTimeOffset at) => at.UtcDateTime.ToString(Pattern, CultureInfo.InvariantCulture);

    /// <summary>An ISO 8601 time in any of the forms Fleet stores, cut to the millisecond (what <see cref="Format"/> keeps).</summary>
    public static bool TryParse(string? value, out DateTimeOffset at)
    {
        if (!string.IsNullOrEmpty(value)
            && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            at = new DateTimeOffset(parsed.UtcTicks - parsed.UtcTicks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
            return true;
        }

        at = default;
        return false;
    }

    /// <summary>Now, or <paramref name="createdAt"/> when it reads as a time: what a new session's last activity starts at.</summary>
    public static string ForCreated(string? createdAt)
        => Format(TryParse(createdAt, out var at) ? at : DateTimeOffset.UtcNow);
}
