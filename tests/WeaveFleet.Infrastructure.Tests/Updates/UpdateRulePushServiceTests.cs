using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.AspNetCore.DataProtection;
using WeaveFleet.Application.Configuration;
using WeaveFleet.Application.Machines;
using WeaveFleet.Application.Updates;
using WeaveFleet.Domain.Entities;
using WeaveFleet.Domain.Repositories;
using WeaveFleet.Infrastructure.Updates;
using WeaveFleet.Testing.Fakes.Repositories;

namespace WeaveFleet.Infrastructure.Tests.Updates;

/// <summary>The home Fleet gives each machine the rule it should follow, and again when a machine reports another.</summary>
public sealed class UpdateRulePushServiceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("fleet-rule-push-").FullName;
    private readonly FakeTimeProvider _time = new();
    private readonly Dictionary<string, string> _preferences = [];
    private readonly Dictionary<string, (string? Rule, bool WebApp)> _nodes = [];
    private readonly List<string> _pushes = [];
    private readonly Dictionary<string, string?> _channels = [];
    private readonly UpdateRuleStore _ownRules;
    private readonly UpdateRulePushService _service;

    public UpdateRulePushServiceTests()
    {
        _ownRules = new UpdateRuleStore(Path.Combine(_root, "own.update.json"));
        var repository = new InMemoryRemoteMachineRepository();
        var protection = new EphemeralDataProtectionProvider();
        var identity = new MachineIdentityStore(Path.Combine(_root, "fleet.db"));
        var machines = new RemoteMachineService(repository, new NoHttp(), protection, identity, _time);
        foreach (var name in new[] { "falcon", "heron" })
        {
            _nodes[name] = (null, false);
            repository.UpsertAsync(new RemoteMachine { Id = $"id-{name}", Name = name, BaseUrl = $"https://{name}.test", EncryptedToken = protection.CreateProtector("MachineTokens").Protect("t") }).GetAwaiter().GetResult();
        }

        var services = new ServiceCollection().AddSingleton<IUserPreferenceRepository>(new Preferences(_preferences)).BuildServiceProvider();
        _service = new UpdateRulePushService(machines, new Nodes(this), _ownRules, identity, new FleetOptions { ServeUi = true }, services.GetRequiredService<IServiceScopeFactory>(), _time, NullLogger<UpdateRulePushService>.Instance);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(null, null, true, "ask")]
    [InlineData(null, null, false, "idle")]
    [InlineData(null, "overnight", false, "overnight")]
    [InlineData("ask", "idle", false, "ask")]
    [InlineData("nonsense", null, false, "idle")]
    public void A_machine_follows_its_override_then_the_default_then_what_suits_its_kind(string? overridden, string? chosen, bool webApp, string expected)
        => UpdateRulePushService.Effective(overridden, chosen, webApp).ShouldBe(expected);

    [Fact]
    public async Task With_no_preference_set_nodes_get_idle_unless_overridden_and_a_machine_reporting_another_rule_is_given_it_again()
    {
        _preferences[UpdateRulePushService.OverridesKey] = """{"id-heron":"ask"}""";

        (await _service.SyncAsync(default)).ShouldBe(2, "falcon and heron: this Fleet already asks");
        _pushes.OrderBy(p => p).ShouldBe(["id-falcon:idle", "id-heron:ask"]);
        _ownRules.Rule.ShouldBeNull("a full Fleet nobody chose a rule for stays on its default");

        _pushes.Clear();
        (await _service.SyncAsync(default)).ShouldBe(0, "they report what they were given");
        _pushes.ShouldBeEmpty();

        _nodes["falcon"] = ("ask", false);
        (await _service.SyncAsync(default)).ShouldBe(1);
        _pushes.ShouldBe(["id-falcon:idle"]);

        _preferences[UpdateRulePushService.DefaultKey] = "overnight";
        _pushes.Clear();
        await _service.SyncAsync(default);
        _pushes.ShouldBe(["id-falcon:overnight"]);
        _ownRules.Rule.ShouldBe("overnight");
    }

    [Fact]
    public async Task The_home_fleets_channel_choices_reach_each_machine_once_and_again_when_one_reports_another()
    {
        _preferences[UpdateRulePushService.DefaultKey] = "idle";
        _preferences[UpdateRulePushService.ChannelsKey] = """{"home":"dev","id-falcon":"dev"}""";
        await _service.SyncAsync(default);

        _ownRules.Channel.ShouldBe("dev");
        _pushes.Where(p => p.Contains("channel")).ShouldBe(["id-falcon:channel:dev"], "heron has no entry and keeps what it has");

        _pushes.Clear();
        await _service.SyncAsync(default);
        _pushes.ShouldBeEmpty("they report what they were given");

        _channels["id-falcon"] = null; // reinstalled: an old Fleet reports no channel, which is stable
        await _service.SyncAsync(default);
        _pushes.ShouldBe(["id-falcon:channel:dev"]);
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("The push talks through IUpdateNodes.");
    }

    private sealed class Nodes(UpdateRulePushServiceTests test) : IUpdateNodes
    {
        public Task<NodeUpdateInfo?> ReadAsync(RemoteMachine machine, CancellationToken ct)
        {
            var (rule, webApp) = test._nodes[machine.Name];
            return Task.FromResult<NodeUpdateInfo?>(new NodeUpdateInfo("0.59.0", null, 0, true, null, null, rule, webApp, 0, test._channels.GetValueOrDefault(machine.Id)));
        }

        public Task<bool> PushChannelAsync(RemoteMachine machine, string channel, CancellationToken ct)
        {
            test._pushes.Add($"{machine.Id}:channel:{channel}");
            test._channels[machine.Id] = channel;
            return Task.FromResult(true);
        }

        public Task<NodeApplyResult> ApplyAsync(RemoteMachine machine, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> PushRuleAsync(RemoteMachine machine, string rule, CancellationToken ct)
        {
            test._pushes.Add($"{machine.Id}:{rule}");
            test._nodes[machine.Name] = (rule, test._nodes[machine.Name].WebApp);
            return Task.FromResult(true);
        }
    }

    private sealed class Preferences(Dictionary<string, string> values) : IUserPreferenceRepository
    {
        public Task<string?> GetAsync(string key) => Task.FromResult(values.GetValueOrDefault(key));
        public Task<IReadOnlyDictionary<string, string>> GetAllAsync() => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(values));
        public Task SetAsync(string key, string value) { values[key] = value; return Task.CompletedTask; }
    }
}
