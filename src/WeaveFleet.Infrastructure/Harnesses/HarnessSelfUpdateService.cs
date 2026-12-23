using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WeaveFleet.Application.Configuration;
using WeaveFleet.Application.Harnesses;
using WeaveFleet.Domain.Repositories;
using WeaveFleet.Infrastructure.Updates;
using WeaveFleet.Infrastructure.Users;

namespace WeaveFleet.Infrastructure.Harnesses;

/// <summary>
/// "Update harnesses too" (Labs): updates OpenCode 2 and Claude Code by itself, one after the other, when the rule this
/// machine follows for Fleet's own updates says it may (<see cref="SelfUpdateService.RuleAllowsNowAsync"/>). A machine on
/// Ask me never does, nor does the desktop app, which always asks. With the switch off it only reads the preference.
/// </summary>
internal sealed partial class HarnessSelfUpdateService(
    SelfUpdateService fleet,
    IHarnessUpdateService updates,
    HarnessAvailabilityCache availability,
    FleetOptions options,
    IServiceScopeFactory scopes,
    TimeProvider time,
    ILogger<HarnessSelfUpdateService> logger) : BackgroundService
{
    /// <summary>The harnesses that update by themselves.</summary>
    internal static readonly string[] Harnesses = ["opencode2", "claude-code"];

    /// <summary>How often it looks for newer versions while nothing is in use; the versions npm gave are kept as long.</summary>
    internal static readonly TimeSpan LookEvery = HarnessUpdateService.LatestVersionTtl;

    private DateTimeOffset _nextLook = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // In cloud mode the harnesses are the server's, not the user's.
        if (options.Desktop.Enabled || options.Cloud.Enabled)
            return;

        using var timer = new PeriodicTimer(SelfUpdateService.Tick, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                await TickAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>One look: updates each harness that has a newer version, while the rule still allows it.</summary>
    internal async Task TickAsync(CancellationToken ct)
    {
        try
        {
            if (time.GetUtcNow() < _nextLook)
                return;
            var preferences = await PreferencesAsync().ConfigureAwait(false);
            if (!HarnessPreferences.UpdateThemselves(preferences))
                return;

            foreach (var harness in Harnesses.Where(harness => HarnessPreferences.IsEnabled(harness, preferences)))
            {
                // Asked before each: someone may have come back during the last one. Fleet's own update goes first, since
                // its restart would cut a harness's updater off.
                if (!await fleet.RuleAllowsNowAsync().ConfigureAwait(false) || fleet.StagedUpdate() is not null)
                    return;
                if (await updates.UpdateByItselfAsync(harness, ct).ConfigureAwait(false))
                {
                    LogUpdated(logger, harness);
                    availability.Forget();
                }
            }
            _nextLook = time.GetUtcNow() + LookEvery;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogTickFailed(logger, ex);
            _nextLook = time.GetUtcNow() + LookEvery;
        }
    }

    private async Task<IReadOnlyDictionary<string, string>> PreferencesAsync()
    {
        using var background = BackgroundUserContext.BeginScope("local-user");
        using var scope = scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IUserPreferenceRepository>().GetAllAsync().ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Updated harness {HarnessType} by itself.")]
    private static partial void LogUpdated(ILogger logger, string harnessType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Updating the harnesses by themselves failed; looking again in an hour.")]
    private static partial void LogTickFailed(ILogger logger, Exception exception);
}
