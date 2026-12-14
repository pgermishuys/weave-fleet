using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WeaveFleet.Application.Configuration;
using WeaveFleet.Application.Machines;
using WeaveFleet.Application.Updates;
using WeaveFleet.Domain.Repositories;
using WeaveFleet.Infrastructure.Users;

namespace WeaveFleet.Infrastructure.Updates;

/// <summary>
/// On the home Fleet: works out the rule each machine should follow (its own override,
/// else the default the user chose, else its kind's: a node updates when idle, a Fleet asks) and gives it to the ones
/// that follow another. Looks again every half minute and when a machine is added, so a machine that reports a
/// different rule (it was reinstalled, or someone changed it there) gets the right one back. A node keeps its rule on
/// its own disk, so it acts on it even when this Fleet is off.
/// </summary>
public sealed partial class UpdateRulePushService(
    RemoteMachineService machines,
    IUpdateNodes nodes,
    UpdateRuleStore rules,
    MachineIdentityStore identity,
    FleetOptions options,
    IServiceScopeFactory scopes,
    TimeProvider time,
    ILogger<UpdateRulePushService> logger) : BackgroundService
{
    /// <summary>The rule the user chose for every machine, unless one has its own.</summary>
    public const string DefaultKey = "FleetUpdateRule";

    /// <summary>A JSON object: machine id (<c>home</c> for this one) to its own rule.</summary>
    public const string OverridesKey = "FleetUpdateRules";

    /// <summary>A JSON object: machine id (<c>home</c> for this one) to the channel it follows, <c>stable</c> or <c>dev</c>. A machine with no entry keeps what it has.</summary>
    public const string ChannelsKey = "FleetUpdateChannels";

    public const string HomeKey = "home";

    public static readonly TimeSpan Every = TimeSpan.FromSeconds(30);

    /// <summary>The rule a machine follows: its override, the default, or what suits its kind.</summary>
    public static string Effective(string? overridden, string? chosenDefault, bool webApp)
        => UpdateRules.IsKnown(overridden) ? overridden!
            : UpdateRules.IsKnown(chosenDefault) ? chosenDefault!
            : webApp ? UpdateRules.Ask : UpdateRules.Idle;

    private readonly SemaphoreSlim _once = new(1, 1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Auth.Enabled || !options.Auth.TokenAuthEnabled)
            return;

        void Nudge(string machineId) => _ = SyncAsync(stoppingToken);
        machines.Changed += Nudge;
        try
        {
            using var timer = new PeriodicTimer(Every, time);
            do
            {
                await SyncAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            machines.Changed -= Nudge;
        }
    }

    /// <summary>One pass over this machine and the others. Returns how many rules it gave out.</summary>
    public async Task<int> SyncAsync(CancellationToken ct)
    {
        await _once.WaitAsync(ct);
        try
        {
            var (chosenDefault, overrides, channels) = await ReadSettingsAsync();

            var pushed = 0;
            var own = Effective(overrides.GetValueOrDefault(HomeKey), chosenDefault, options.ServeUi);
            // No stored rule already means ask: a Fleet nobody chose a rule for stays "default".
            if ((rules.Rule ?? UpdateRules.Ask) != own)
            {
                rules.SetRule(own);
                pushed++;
            }

            if (channels.GetValueOrDefault(HomeKey) is { } ownChannel && UpdateChannels.IsKnown(ownChannel)
                && UpdateChannels.Effective(rules.Channel, options.Update.Channel) != ownChannel)
            {
                rules.SetChannel(ownChannel);
                pushed++;
            }

            var self = identity.Get().Id;
            foreach (var machine in await machines.ListAsync())
            {
                if (machine.Id == self)
                    continue;
                var info = await nodes.ReadAsync(machine, ct);
                if (info is null)
                    continue;

                var wanted = Effective(overrides.GetValueOrDefault(machine.Id), chosenDefault, info.WebApp);
                if (info.Rule != wanted && await nodes.PushRuleAsync(machine, wanted, ct))
                {
                    LogPushed(machine.Name, wanted);
                    pushed++;
                }

                // A Fleet too old to report a channel is on stable.
                if (channels.GetValueOrDefault(machine.Id) is { } channel && UpdateChannels.IsKnown(channel)
                    && (info.Channel ?? UpdateChannels.Stable) != channel
                    && await nodes.PushChannelAsync(machine, channel, ct))
                {
                    LogChannelPushed(machine.Name, channel);
                    pushed++;
                }
            }

            return pushed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogSyncFailed(ex);
            return 0;
        }
        finally
        {
            _once.Release();
        }
    }

    private async Task<(string? Default, Dictionary<string, string> Overrides, Dictionary<string, string> Channels)> ReadSettingsAsync()
    {
        using var background = BackgroundUserContext.BeginScope("local-user");
        using var scope = scopes.CreateScope();
        var preferences = await scope.ServiceProvider.GetRequiredService<IUserPreferenceRepository>().GetAllAsync();
        return (preferences.GetValueOrDefault(DefaultKey), ReadMap(preferences, OverridesKey), ReadMap(preferences, ChannelsKey));
    }

    private static Dictionary<string, string> ReadMap(IReadOnlyDictionary<string, string> preferences, string key)
    {
        if (preferences.TryGetValue(key, out var json))
        {
            try
            {
                return JsonSerializer.Deserialize(json, InfrastructureJsonContext.Default.DictionaryStringString) ?? [];
            }
            catch (JsonException)
            {
                // A damaged value is no override.
            }
        }

        return [];
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Gave {Machine} the rule {Rule} for its updates.")]
    private partial void LogPushed(string machine, string rule);

    [LoggerMessage(Level = LogLevel.Information, Message = "Put {Machine} on the {Channel} update channel.")]
    private partial void LogChannelPushed(string machine, string channel);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Couldn't give the machines their update rules.")]
    private partial void LogSyncFailed(Exception ex);
}
