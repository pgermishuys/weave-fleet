using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using WeaveFleet.Application.Configuration;
using WeaveFleet.Application.Harnesses;
using WeaveFleet.Application.Machines;
using WeaveFleet.Application.Updates;
using WeaveFleet.Domain.Repositories;
using WeaveFleet.Infrastructure.Harnesses;
using WeaveFleet.Infrastructure.Updates;
using WeaveFleet.Testing.Fakes;

namespace WeaveFleet.Infrastructure.Tests.Harnesses;

/// <summary>"Update harnesses too": off, nothing happens; on, OpenCode 2 and Claude Code follow the machine's own update rule.</summary>
public sealed class HarnessSelfUpdateServiceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("fleet-harness-self-update-").FullName;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeHarnessUpdateService _updates = new();
    private readonly Preferences _preferences = new() { Values = { ["harnessUpdates.auto"] = "true" } };
    private readonly UpdateRuleStore _rules;
    private readonly HarnessSelfUpdateService _service;
    private string? _staged;
    private int _working;

    public HarnessSelfUpdateServiceTests()
    {
        File.WriteAllText(Path.Combine(_root, "VERSION"), "0.59.0");
        _time.SetLocalTimeZone(TimeZoneInfo.Utc);
        _rules = new UpdateRuleStore(Path.Combine(_root, "fleet.update.json"));
        _rules.SetRule(UpdateRules.Idle);
        var scopes = new ServiceCollection().AddSingleton<IUserPreferenceRepository>(_preferences).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var restart = new UpdateRestartService(
            new FleetOptions(), new UpdateFiles(_root), null!, new UpdateRestartGate(), null!, new StubLifetime(), _time,
            NullLogger<UpdateRestartService>.Instance, _ => { }, name => name == UpdateRestartService.LauncherVariable ? "85" : null,
            () => _staged, Sessions, rules: _rules);
        var fleet = new SelfUpdateService(_rules, restart, scopes, _time, NullLogger<SelfUpdateService>.Instance, Sessions, harnessUpdates: _updates);
        _service = new HarnessSelfUpdateService(
            fleet, _updates, new HarnessAvailabilityCache(new FakeHarnessRegistry(), _time, NullLogger<HarnessAvailabilityCache>.Instance),
            new FleetOptions(), scopes, _time, NullLogger<HarnessSelfUpdateService>.Instance);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private Task<MachineSessionCounts> Sessions() => Task.FromResult(new MachineSessionCounts(_working, 0));

    /// <summary>Looks once, waits, and looks again: the first look starts the quiet time.</summary>
    private async Task QuietForAsync(TimeSpan quiet)
    {
        await _service.TickAsync(CancellationToken.None);
        _time.Advance(quiet);
        await _service.TickAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Both_update_once_nothing_has_been_in_use_for_15_minutes()
    {
        _working = 1;
        await QuietForAsync(TimeSpan.FromMinutes(20));
        _updates.UpdatedThemselves.ShouldBeEmpty("a session is working");

        _working = 0;
        await QuietForAsync(TimeSpan.FromMinutes(14));
        _updates.UpdatedThemselves.ShouldBeEmpty("quiet for 14 minutes only");

        _time.Advance(TimeSpan.FromMinutes(1));
        await _service.TickAsync(CancellationToken.None);
        _updates.UpdatedThemselves.ShouldBe(["opencode2", "claude-code"]);
    }

    [Theory]
    [InlineData("ask", null)]
    [InlineData(null, null)]
    [InlineData("overnight", null)] // it's noon
    [InlineData("idle", "harnessUpdates.auto=false")]
    [InlineData("idle", "harnessUpdates.auto=")]
    [InlineData("idle", "harnessUpdates.check=false")]
    public async Task Nothing_updates_by_itself_when_the_rule_or_a_switch_says_no(string? rule, string? preference)
    {
        _rules.SetRule(rule);
        if (preference?.Split('=') is [var key, var value]) _preferences.Values[key] = value;

        await QuietForAsync(TimeSpan.FromHours(1));

        _updates.UpdatedThemselves.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_harness_that_is_turned_off_is_left_alone()
    {
        _preferences.Values["claude-code.enabled"] = "false";

        await QuietForAsync(TimeSpan.FromMinutes(15));

        _updates.UpdatedThemselves.ShouldBe(["opencode2"]);
    }

    [Fact]
    public async Task The_second_waits_when_someone_comes_back_during_the_first()
    {
        _updates.UpdateItself = _ => { _working = 1; return true; };

        await QuietForAsync(TimeSpan.FromMinutes(15));

        _updates.UpdatedThemselves.ShouldBe(["opencode2"]);
        _working = 0;
        _updates.UpdateItself = _ => false;
        _time.Advance(TimeSpan.FromMinutes(15));
        await _service.TickAsync(CancellationToken.None);
        _updates.UpdatedThemselves.ShouldBe(["opencode2", "opencode2", "claude-code"]);
    }

    [Fact]
    public async Task Fleets_own_update_goes_first()
    {
        _staged = "99.0.0";

        await QuietForAsync(TimeSpan.FromMinutes(15));

        _updates.UpdatedThemselves.ShouldBeEmpty("Fleet is about to restart, which would cut the updater off");
    }

    [Fact]
    public async Task It_looks_once_an_hour_while_nothing_is_in_use()
    {
        await QuietForAsync(TimeSpan.FromMinutes(15));
        _updates.UpdatedThemselves.Clear();

        _time.Advance(TimeSpan.FromMinutes(59));
        await _service.TickAsync(CancellationToken.None);
        _updates.UpdatedThemselves.ShouldBeEmpty();

        _time.Advance(TimeSpan.FromMinutes(1));
        await _service.TickAsync(CancellationToken.None);
        _updates.UpdatedThemselves.ShouldBe(["opencode2", "claude-code"]);
    }

    private sealed class Preferences : IUserPreferenceRepository
    {
        public Dictionary<string, string> Values { get; } = [];
        public Task<string?> GetAsync(string key) => Task.FromResult(Values.GetValueOrDefault(key));
        public Task<IReadOnlyDictionary<string, string>> GetAllAsync() => Task.FromResult<IReadOnlyDictionary<string, string>>(Values);
        public Task SetAsync(string key, string value) { Values[key] = value; return Task.CompletedTask; }
    }

    private sealed class StubLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}
