using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using WeaveFleet.Application.Machines;
using WeaveFleet.Application.McpViews;
using WeaveFleet.Application.Sessions;
using WeaveFleet.Domain.Entities;
using WeaveFleet.Domain.Events;
using WeaveFleet.Domain.Harnesses;
using WeaveFleet.Domain.Repositories;
using WeaveFleet.Testing.Fakes;
using WeaveFleet.Testing.Fakes.Repositories;

namespace WeaveFleet.Application.Tests.McpViews;

/// <summary>
/// Views from MCP tools: Fleet asks the session's harness for a call's view, keeps it, and passes on what the view asks
/// of its server, asking the user first when the session's level wouldn't. Invented server: harbor-metrics.
/// </summary>
public sealed class McpViewServiceTests : IAsyncDisposable
{
    private const string SessionId = "ses-1";
    private const string Instance = "inst-1";
    private const string Server = "harbor-metrics";
    private const string Uri = "ui://harbor-metrics/latency";
    private const string Html = "<!doctype html><title>latency</title>";

    private readonly InMemoryUserPreferenceRepository _preferences = new();
    private readonly InMemorySessionRepository _sessions = new();
    private readonly MemoryViewStore _store = new();
    private readonly InstanceTracker _instances = new();
    private readonly FakeHarnessSession _harness = new(Instance);
    private readonly FakeTimeProvider _time = new();
    private readonly FleetSessionEvents _events = new();
    private readonly Channel<HarnessEvent> _raised = Channel.CreateUnbounded<HarnessEvent>();
    private readonly SessionActivityTracker _activity = new();
    private readonly MachineHandoffAsks _asks;
    private readonly SessionPermissionRules _rules = new(new MemoryRuleRepository(), new FakeEventBroadcaster());
    private readonly McpViewService _views;
    private readonly Session _session = new() { Id = SessionId, InstanceId = Instance, HarnessType = "opencode2" };
    private int _reads;

    public McpViewServiceTests()
    {
        _sessions.Seed(_session);
        _events.Attach(SessionId, _raised.Writer);
        _asks = new MachineHandoffAsks(_events, _activity, _time);
        _instances.Register(Instance, _harness);
        _harness.ReadMcpViewResourceBehavior = (_, _) =>
        {
            Interlocked.Increment(ref _reads);
            return Task.FromResult<JsonElement?>(Read(Html));
        };
        _harness.CallMcpViewToolBehavior = (_, name, _) => Task.FromResult<JsonElement?>(Json($$"""{"content":[{"type":"text","text":"ran {{name}}"}]}"""));
        _views = new McpViewService(
            new McpViewsFeature(_preferences), _store,
            new McpViewGate(_asks, _preferences, _sessions, _rules, _activity),
            _instances, _time, NullLogger<McpViewService>.Instance);
    }

    public ValueTask DisposeAsync() => _harness.DisposeAsync();

    private Task TurnOnAsync() => _preferences.SetAsync(McpViewsFeature.PreferenceKey, "true");

    [Fact]
    public async Task Off_by_default_nothing_is_asked_of_the_harness()
    {
        var result = await _views.OpenAsync(_session, "call-1", Server, Uri, CancellationToken.None);

        result.Problem.ShouldBe(McpViewProblem.TurnedOff);
        result.Reason.ShouldBe(McpViewsFeature.TurnedOffMessage);
        _reads.ShouldBe(0);
    }

    [Fact]
    public async Task A_running_session_gets_the_servers_view_kept_and_later_opens_reuse_the_copy()
    {
        await TurnOnAsync();

        var first = await _views.OpenAsync(_session, "call-1", Server, Uri, CancellationToken.None);
        var again = await _views.OpenAsync(_session, "call-1", Server, Uri, CancellationToken.None);

        first.Value.ShouldNotBeNull();
        first.Value.Live.ShouldBeTrue();
        first.Value.Kept.ShouldBeTrue();
        first.Value.Path.ShouldBe($"/pages/mcp/{first.Value.ViewId}/");
        McpViewIds.IsViewId(first.Value.ViewId).ShouldBeTrue();
        again.Value!.ViewId.ShouldBe(first.Value.ViewId);
        _reads.ShouldBe(1, "a view Fleet kept isn't fetched again");
        Encoding.UTF8.GetString((await _store.ReadHtmlAsync(first.Value.ViewId))!).ShouldBe(Html);
    }

    [Fact]
    public async Task A_session_that_isnt_running_shows_the_saved_copy_read_only_and_is_never_woken()
    {
        await TurnOnAsync();
        var kept = (await _views.OpenAsync(_session, "call-1", Server, Uri, CancellationToken.None)).Value!;
        _instances.Remove(Instance);

        var saved = await _views.OpenAsync(_session, "call-1", Server, Uri, CancellationToken.None);
        var call = await _views.CallToolAsync(_session, kept.ViewId, "get_latency", null, CancellationToken.None);
        var unknown = await _views.OpenAsync(_session, "call-2", Server, Uri, CancellationToken.None);

        saved.Value!.Live.ShouldBeFalse();
        saved.Value.ViewId.ShouldBe(kept.ViewId);
        call.Problem.ShouldBe(McpViewProblem.Unavailable);
        call.Reason!.ShouldContain("saved view");
        unknown.Problem.ShouldBe(McpViewProblem.Unavailable);
        unknown.Reason.ShouldBe("The session isn't running, and Fleet has no saved copy of this view.");
        _reads.ShouldBe(1);
    }

    [Fact]
    public async Task The_harnesss_reason_reaches_the_card_when_it_refuses()
    {
        await TurnOnAsync();
        _harness.ReadMcpViewResourceBehavior = (_, _) => throw new McpViewRefusedException("The harbor-metrics server isn't connected.");

        var result = await _views.OpenAsync(_session, "call-1", Server, Uri, CancellationToken.None);

        result.Problem.ShouldBe(McpViewProblem.Unavailable);
        result.Reason.ShouldBe("The harbor-metrics server isn't connected.");
    }

    [Fact]
    public async Task A_harness_that_cant_hand_Fleet_views_says_so()
    {
        await TurnOnAsync();
        _harness.ReadMcpViewResourceBehavior = null;

        var result = await _views.OpenAsync(_session, "call-1", Server, Uri, CancellationToken.None);

        result.Reason.ShouldBe("This session's harness can't hand Fleet a view.");
    }

    [Fact]
    public async Task Only_ui_resources_are_views()
    {
        await TurnOnAsync();

        var result = await _views.OpenAsync(_session, "call-1", Server, "file:///etc/passwd", CancellationToken.None);

        result.Problem.ShouldBe(McpViewProblem.Invalid);
        _reads.ShouldBe(0);
    }

    [Fact]
    public async Task A_view_over_a_megabyte_is_drawn_but_not_saved()
    {
        await TurnOnAsync();
        var big = "<!doctype html>" + new string('x', McpViewDocuments.MaxKeptBytes);
        _harness.ReadMcpViewResourceBehavior = (_, _) => Task.FromResult<JsonElement?>(Read(big));

        var result = await _views.OpenAsync(_session, "call-1", Server, Uri, CancellationToken.None);

        result.Value!.Kept.ShouldBeFalse();
        result.Value.Live.ShouldBeTrue();
    }

    [Fact]
    public async Task At_allow_everything_a_views_call_asks_first_naming_the_view_and_Allow_once_passes_it_on()
    {
        await TurnOnAsync();
        var view = (await _views.OpenAsync(_session, "call-1", Server, Uri, CancellationToken.None)).Value!;

        var call = _views.CallToolAsync(_session, view.ViewId, "set_alert", Json("""{"overMs":300}"""), CancellationToken.None);
        var ask = await AskedAsync();

        ask.View.ShouldBe(Server);
        ask.Tool.ShouldBe("harbor-metrics · set_alert");
        ask.Title.ShouldBe("""{"overMs":300}""");
        ask.Id.ShouldStartWith(MachineHandoffAsks.McpViewIdPrefix);
        call.IsCompleted.ShouldBeFalse("nothing reaches the server before the user answers");

        _asks.Answer(SessionId, ask.Id, PermissionReplies.Once).ShouldNotBeNull();
        var result = await call.WaitAsync(TimeSpan.FromSeconds(10));

        result.Value.GetProperty("content")[0].GetProperty("text").GetString().ShouldBe("ran set_alert");
    }

    [Fact]
    public async Task Always_lets_that_tool_of_that_view_run_unasked_for_the_session()
    {
        await TurnOnAsync();
        var view = (await _views.OpenAsync(_session, "call-1", Server, Uri, CancellationToken.None)).Value!;

        var first = _views.CallToolAsync(_session, view.ViewId, "get_latency", null, CancellationToken.None);
        _asks.Answer(SessionId, (await AskedAsync()).Id, PermissionReplies.Always);
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        var second = await _views.CallToolAsync(_session, view.ViewId, "get_latency", null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        second.Problem.ShouldBe(McpViewProblem.None);
        var rule = (await _rules.ListAsync(SessionId)).ShouldHaveSingleItem();
        rule.Tool.ShouldBe(McpViewGate.RuleTool);
        rule.Patterns.ShouldBe(["harbor-metrics:get_latency"]);
    }

    [Fact]
    public async Task Deny_goes_back_to_the_view_as_a_failed_result_and_the_server_is_never_called()
    {
        await TurnOnAsync();
        var view = (await _views.OpenAsync(_session, "call-1", Server, Uri, CancellationToken.None)).Value!;
        var called = false;
        _harness.CallMcpViewToolBehavior = (_, _, _) => { called = true; return Task.FromResult<JsonElement?>(null); };

        var call = _views.CallToolAsync(_session, view.ViewId, "set_alert", null, CancellationToken.None);
        _asks.Answer(SessionId, (await AskedAsync()).Id, PermissionReplies.Reject);
        var result = await call.WaitAsync(TimeSpan.FromSeconds(10));

        result.Value.GetProperty("isError").GetBoolean().ShouldBeTrue();
        result.Value.GetProperty("content")[0].GetProperty("text").GetString().ShouldBe("The user said no to this call.");
        called.ShouldBeFalse();
    }

    [Fact]
    public async Task At_Ask_the_harness_asks_itself_so_Fleet_doesnt_ask_twice()
    {
        await TurnOnAsync();
        await _preferences.SetAsync(SessionPermissions.LevelKey, PermissionLevels.Ask);
        var view = (await _views.OpenAsync(_session, "call-1", Server, Uri, CancellationToken.None)).Value!;

        var result = await _views.CallToolAsync(_session, view.ViewId, "set_alert", null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        result.Problem.ShouldBe(McpViewProblem.None);
        _raised.Reader.TryRead(out var raised).ShouldBeFalse($"no ask from Fleet, got {raised?.Type}");
    }

    [Fact]
    public async Task Answered_between_turns_the_session_goes_back_to_idle()
    {
        await TurnOnAsync();
        _activity.Update(SessionId, ActivityStatuses.Idle, "local-user");
        var view = (await _views.OpenAsync(_session, "call-1", Server, Uri, CancellationToken.None)).Value!;

        var call = _views.CallToolAsync(_session, view.ViewId, "get_latency", null, CancellationToken.None);
        var ask = await AskedAsync();
        _activity.Update(SessionId, ActivityStatuses.WaitingInput, "local-user"); // what the session's relay records from the ask
        _asks.Answer(SessionId, ask.Id, PermissionReplies.Once);
        await call.WaitAsync(TimeSpan.FromSeconds(10));

        var statuses = new List<string>();
        while (_raised.Reader.TryRead(out var next))
        {
            if (next.Type == EventTypes.SessionStatus)
                statuses.Add(next.Payload!.Value.GetRawText());
        }
        statuses.ShouldNotBeEmpty();
        statuses[^1].ShouldContain(ActivityStatuses.Idle);
    }

    [Fact]
    public async Task A_view_of_another_session_is_refused()
    {
        await TurnOnAsync();
        var view = (await _views.OpenAsync(_session, "call-1", Server, Uri, CancellationToken.None)).Value!;
        var other = new Session { Id = "ses-2", InstanceId = Instance, HarnessType = "opencode2" };

        var result = await _views.CallToolAsync(other, view.ViewId, "get_latency", null, CancellationToken.None);

        result.Problem.ShouldBe(McpViewProblem.NotFound);
    }

    private static JsonElement Read(string html)
        => Json(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["contents"] = new object[] { new Dictionary<string, string> { ["uri"] = Uri, ["mimeType"] = McpViewDocuments.MimeType, ["text"] = html } },
        }));

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private async Task<PermissionAsk> AskedAsync()
    {
        while (true)
        {
            var raised = await _raised.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            if (raised.Type == EventTypes.PermissionAsked)
                return raised.Payload!.Value.Deserialize<PermissionAsk>(WebJson)!;
        }
    }

    private sealed class MemoryViewStore : IMcpViewStore
    {
        private readonly ConcurrentDictionary<string, (McpView View, byte[] Html)> _views = new();

        public Task SaveAsync(McpView view, byte[] html, CancellationToken ct = default)
        {
            _views[view.ViewId] = (view, html);
            return Task.CompletedTask;
        }

        public Task<McpView?> FindAsync(string sessionId, string callId, CancellationToken ct = default)
            => Task.FromResult(_views.Values.Select(v => v.View).FirstOrDefault(v => v.SessionId == sessionId && v.CallId == callId));

        public Task<McpView?> GetAsync(string viewId, CancellationToken ct = default)
            => Task.FromResult(_views.TryGetValue(viewId, out var v) ? v.View : null);

        public Task<byte[]?> ReadHtmlAsync(string viewId, CancellationToken ct = default)
            => Task.FromResult(_views.TryGetValue(viewId, out var v) ? v.Html : null);

        public Task DeleteSessionAsync(string sessionId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class MemoryRuleRepository : ISessionPermissionRuleRepository
    {
        private readonly List<SessionPermissionRule> _rows = [];
        public Task<IReadOnlyList<SessionPermissionRule>> ListAsync(string sessionId) => Task.FromResult<IReadOnlyList<SessionPermissionRule>>([.. _rows.Where(r => r.SessionId == sessionId)]);
        public Task<bool> AddAsync(SessionPermissionRule rule) { _rows.Add(rule); return Task.FromResult(true); }
        public Task<bool> DeleteAsync(string sessionId, string ruleId) => Task.FromResult(_rows.RemoveAll(r => r.SessionId == sessionId && r.Id == ruleId) > 0);
        public Task<int> DeleteAllAsync(string sessionId) => Task.FromResult(_rows.RemoveAll(r => r.SessionId == sessionId));
        public Task CopyAsync(string fromSessionId, string toSessionId) => Task.CompletedTask;
        public Task<string?> OwnerAsync(string sessionId) => Task.FromResult<string?>("local-user");
    }
}
