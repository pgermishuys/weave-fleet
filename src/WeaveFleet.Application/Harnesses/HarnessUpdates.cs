using WeaveFleet.Domain.Common;

namespace WeaveFleet.Application.Harnesses;

/// <summary>Where a harness's update stands. Sent to the client as <c>phase</c>.</summary>
public static class HarnessUpdatePhases
{
    /// <summary>Waiting for working sessions to finish before updating.</summary>
    public const string Waiting = "waiting";

    /// <summary>The updater is running.</summary>
    public const string Running = "running";

    /// <summary>The harness is on the new version.</summary>
    public const string Succeeded = "succeeded";

    /// <summary>The updater failed, timed out, or left the version unchanged.</summary>
    public const string Failed = "failed";
}

/// <summary>An update Fleet started for a harness, until the user dismisses its result.</summary>
/// <param name="Phase">One of <see cref="HarnessUpdatePhases"/>.</param>
/// <param name="Message">What happened, in a sentence; <see langword="null"/> while running.</param>
/// <param name="Output">The last lines the updater printed.</param>
/// <param name="WorkingSessions">While waiting: how many sessions are still working.</param>
/// <param name="FromVersion">The version before the update.</param>
/// <param name="ToVersion">The version after it, once it's done.</param>
public sealed record HarnessUpdateJob(
    string Phase,
    string? Message,
    string? Output,
    int WorkingSessions,
    string? FromVersion,
    string? ToVersion);

/// <summary>The last time Fleet updated a harness by itself.</summary>
/// <param name="At">When it finished (ISO 8601).</param>
public sealed record HarnessLastUpdate(string From, string To, string At);

/// <summary>A harness's update state, shown in Settings → Harnesses.</summary>
public sealed record HarnessUpdateInfo
{
    /// <summary>The newest release, when update checks are on and the lookup worked.</summary>
    public string? LatestVersion { get; init; }

    /// <summary>The installed version is older than <see cref="LatestVersion"/>, and Fleet can update it.</summary>
    public bool UpdateAvailable { get; init; }

    /// <summary>The oldest version Fleet works with, when the harness has one.</summary>
    public string? MinimumVersion { get; init; }

    /// <summary>Fleet downloads this harness itself, and it isn't installed: the install can start from here.</summary>
    public bool CanInstall { get; init; }

    /// <summary>For a harness Fleet downloads itself: what the install or update fetches and where it goes.</summary>
    public string? InstallPlan { get; init; }

    /// <summary>The update command as the user would type it, to show or copy.</summary>
    public string? Command { get; init; }

    /// <summary>The update Fleet is running or just ran.</summary>
    public HarnessUpdateJob? Job { get; init; }

    /// <summary>The update Fleet last made by itself, while the harness is still on the version it installed.</summary>
    public HarnessLastUpdate? LastUpdate { get; init; }
}

/// <summary>
/// Updates harnesses on the machine Fleet runs on: looks up their latest versions (cached for an hour) and runs a
/// harness's own updater when the user asks, or by itself when the machine's rule allows, once no session is working.
/// </summary>
public interface IHarnessUpdateService
{
    /// <summary>
    /// The update state for each harness in <paramref name="harnesses"/>. Looks the latest versions up again when
    /// <paramref name="checkLatest"/> and the cached answer is over an hour old, waiting a few seconds at most.
    /// </summary>
    Task<IReadOnlyDictionary<string, HarnessUpdateInfo>> DescribeAsync(
        IReadOnlyList<HarnessInfo> harnesses,
        bool checkLatest,
        CancellationToken ct);

    /// <summary>Starts updating the harness: it waits for working sessions, then runs the updater in the background.</summary>
    Task<Result<HarnessUpdateJob>> StartAsync(string harnessType, CancellationToken ct);

    /// <summary>
    /// Updates the harness without anyone asking, when a newer version is out and it lets Fleet
    /// (<see cref="IHarnessRuntime.GetSelfUpdateCommand"/>), and finishes when the update does. Each version is tried once.
    /// Whether it's on the new version now; a failure is left as the harness's <see cref="HarnessUpdateInfo.Job"/>.
    /// </summary>
    Task<bool> UpdateByItselfAsync(string harnessType, CancellationToken ct);

    /// <summary>An updater is running now: stopping Fleet would cut it off half way.</summary>
    bool IsUpdating { get; }

    /// <summary>Cancels an update still waiting for sessions, or dismisses a finished one. A running update can't be stopped.</summary>
    Result<Unit> Dismiss(string harnessType);
}
