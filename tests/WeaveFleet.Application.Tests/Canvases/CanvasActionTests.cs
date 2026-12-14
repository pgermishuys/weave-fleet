using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using WeaveFleet.Application.Browser;
using WeaveFleet.Application.Canvases;
using WeaveFleet.Application.Machines;
using WeaveFleet.Application.Sessions;
using WeaveFleet.Application.Tests.Browser;
using WeaveFleet.Domain.Entities;
using WeaveFleet.Domain.Events;
using WeaveFleet.Domain.Harnesses;
using WeaveFleet.Domain.Repositories;
using WeaveFleet.Testing.Fakes;
using WeaveFleet.Testing.Fakes.Repositories;

namespace WeaveFleet.Application.Tests.Canvases;

/// <summary>
/// A kind's declared actions: the Browser kind's Start, Restart, Stop and Output (the app strip's buttons), the agent's
/// <c>fleet_canvas_act</c> on them, and an action that declares <c>asks</c>, which waits for the user.
/// </summary>
public sealed class CanvasActionTests : IDisposable
{
    private const string Token = "token-1";
    private const string HarnessSession = "oc-1";
    private const string SessionId = "ses-1";
    private const string Owner = "owner-user";

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("fleet-canvas-act-");
    private readonly InMemoryCanvasRepository _repository = new();
    private readonly ScopedUser _user = new();
    private readonly FakeAppRunner _runner = new();
    private readonly InMemoryAppRunRepository _runs = new();
    private readonly InMemorySessionRepository _sessions = new();
    private readonly InMemoryUserPreferenceRepository _preferences = new();
    private readonly FakeTimeProvider _time = new();
    private readonly FleetSessionEvents _events = new();
    private readonly Channel<HarnessEvent> _raised = Channel.CreateUnbounded<HarnessEvent>();
    private readonly MachineHandoffAsks _asks;
    private readonly SessionPermissionRules _rules = new(new MemoryRuleRepository(), new FakeEventBroadcaster());
    private readonly CanvasKindRegistry _registry;
    private readonly CanvasService _canvases;
    private readonly AppRunService _apps;
    private readonly CanvasActionService _actions;
    private readonly CanvasBridge _bridge;

    public CanvasActionTests()
    {
        _repository.AddSession(SessionId);
        _runs.AddSession(SessionId);
        _sessions.Seed(new Session { Id = SessionId, Directory = _folder.FullName });
        _preferences.SetAsync(CanvasKindsFeature.PreferenceKey, "true").GetAwaiter().GetResult();
        _events.Attach(SessionId, _raised.Writer);
        _asks = new MachineHandoffAsks(_events, new SessionActivityTracker(), _time);
        _registry = new CanvasKindRegistry([.. CanvasKindRegistry.Default.All, new AskingKind()]);
        _canvases = new CanvasService(_repository, new FakeEventBroadcaster(), _user, _registry);
        _apps = new AppRunService(_runner, _runs, _sessions, _user);
        _actions = new CanvasActionService(_canvases, _registry, _apps);
        var callers = new FakeCallers();
        callers.Add(Token, HarnessSession, new HarnessCanvasCaller(SessionId, Owner));
        _bridge = new CanvasBridge(
            [callers], _user, _canvases, _apps, new CanvasKindsFeature(_preferences), _actions,
            new CanvasActionGate(_asks, _sessions, _preferences, _rules));
    }

    public void Dispose() => _folder.Delete(recursive: true);

    private async Task<Canvas> OpenAppCanvasAsync(string status = "running")
    {
        // The agent's calls run as the session's owner, who has to own the app.
        using var owner = _user.Begin(Owner);
        var started = await _apps.StartAsync(SessionId, "bun run dev");
        if (status == "stopped")
            await _apps.StopAsync(SessionId, started.App!.Id);
        var opened = await _canvases.OpenAsync(SessionId, CanvasKinds.Browser, "Shop", JsonNode.Parse($$"""{ "url": "http://localhost:5173/", "appId": "{{started.App!.Id}}" }"""));
        return opened.Value!.Canvas;
    }

    private async Task<Canvas> AddAskingCanvasAsync()
    {
        var canvas = new Canvas { Id = "cv_ask", SessionId = SessionId, UserId = Owner, Kind = AskingKind.Id, Title = "Deploys", StateJson = "{}", Version = 1, CreatedAt = "2026-12-13T10:00:00Z", UpdatedAt = "2026-12-13T10:00:00Z" };
        await _repository.InsertAsync(canvas, new CanvasRevision());
        return canvas;
    }

    private Task<CanvasResult<CanvasToolOutput>> ActAsync(string canvasId, string? action, JsonNode? input = null)
        => _bridge.ActAsync(Token, HarnessSession, canvasId, action, input);

    [Fact]
    public void The_Browser_kind_declares_the_strips_buttons_in_the_order_it_draws_them()
    {
        var declared = CanvasKindRegistry.Default.Find(CanvasKinds.Browser)!.Actions;

        declared.Select(action => (action.Name, action.Title, action.Icon, action.When, action.Toggle, action.Asks)).ShouldBe(
        [
            ("start", "Start", "play", CanvasActionWhen.NotLive, false, false),
            ("restart", "Restart", "rotate-ccw", CanvasActionWhen.Live, false, false),
            ("stop", "Stop", "square", CanvasActionWhen.Live, false, false),
            ("output", "Output", "scroll-text", CanvasActionWhen.Always, true, false),
        ]);
        CanvasKindRegistry.Default.Find(CanvasKinds.Page)!.Actions.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_running_app_offers_restart_stop_and_output_and_a_stopped_one_start_and_output()
    {
        using var owner = _user.Begin(Owner);
        var running = await OpenAppCanvasAsync();
        (await _actions.AvailableAsync(SessionId, running)).Select(action => action.Name).ShouldBe(["restart", "stop", "output"]);

        var stopped = (await _canvases.OpenAsync(SessionId, CanvasKinds.Browser, "Stopped", JsonNode.Parse("""{ "url": "http://localhost:5173/", "appId": "app_stopped" }"""))).Value!.Canvas;
        await _runs.UpsertAsync(new AppRun { Id = "app_stopped", SessionId = SessionId, UserId = Owner, Command = "bun run dev", Directory = _folder.FullName, Port = 41000, Status = "stopped", CreatedAt = "2026-12-13T10:00:00Z", UpdatedAt = "2026-12-13T10:00:00Z" });
        (await _actions.AvailableAsync(SessionId, stopped)).Select(action => action.Name).ShouldBe(["start", "output"]);
    }

    [Fact]
    public async Task A_browser_canvas_without_an_app_has_no_actions_and_the_agent_is_told_so()
    {
        var plain = (await _canvases.OpenAsync(SessionId, CanvasKinds.Browser, "Docs", JsonNode.Parse("""{ "url": "http://localhost:5173/" }"""))).Value!.Canvas;

        (await _actions.AvailableAsync(SessionId, plain)).ShouldBeEmpty();
        var refused = await ActAsync(plain.Id, "restart");

        refused.Error!.Kind.ShouldBe(CanvasErrorKind.Invalid);
        refused.Error.Message.ShouldContain("can't restart now");
        refused.Error.Message.ShouldContain("only while it shows an app Fleet runs");
        _runner.Restarted.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_agent_restarts_the_app_with_fleet_canvas_act()
    {
        var canvas = await OpenAppCanvasAsync();

        var done = await ActAsync(canvas.Id, "restart");

        done.IsSuccess.ShouldBeTrue(done.Error?.Message);
        done.Value!.Title.ShouldBe("Restart · Shop");
        done.Value.Output.ShouldStartWith("Restarted `bun run dev`");
        _runner.Restarted.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task An_action_that_doesnt_apply_now_is_refused_with_what_does()
    {
        var canvas = await OpenAppCanvasAsync();

        var refused = await ActAsync(canvas.Id, "start");

        refused.Error!.Message.ShouldContain("can't start now");
        refused.Error.Message.ShouldContain("Available: restart, stop, output.");
    }

    [Fact]
    public async Task Stop_stops_the_app_and_output_reads_what_it_printed()
    {
        var canvas = await OpenAppCanvasAsync();
        _runner.NextLogs.Add("ready on :5173");

        var stopped = await ActAsync(canvas.Id, "stop");

        stopped.Value!.Output.ShouldStartWith("Stopped app");
        _runner.Stopped.ShouldHaveSingleItem();
        (await ActAsync(canvas.Id, "output")).Value!.Output.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task The_agents_read_lists_the_actions_it_has()
    {
        var canvas = await OpenAppCanvasAsync();

        (await _bridge.ReadAsync(Token, HarnessSession, canvas.Id)).Value!.Output.ShouldContain("\nactions restart, stop, output");
    }

    [Fact]
    public async Task With_canvas_kinds_off_the_agent_has_no_act_but_the_user_still_has_the_actions()
    {
        await _preferences.SetAsync(CanvasKindsFeature.PreferenceKey, "false");
        var canvas = await OpenAppCanvasAsync();

        var refused = await ActAsync(canvas.Id, "restart");

        refused.Error.ShouldBe(new CanvasError(CanvasErrorKind.NotFound, CanvasKindsFeature.TurnedOffMessage));
        (await _bridge.ReadAsync(Token, HarnessSession, canvas.Id)).Value!.Output.ShouldNotContain("actions");
        using var owner = _user.Begin(Owner);
        (await _actions.ActAsUserAsync(SessionId, canvas.Id, "restart", null)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task The_users_click_runs_the_same_action_and_never_asks()
    {
        var canvas = await AddAskingCanvasAsync();

        var done = await _actions.ActAsUserAsync(SessionId, canvas.Id, "deploy", null);

        done.Value!.Summary.ShouldBe("Deployed as user");
        _raised.Reader.TryRead(out _).ShouldBeFalse("a click is the user's answer already");
    }

    [Fact]
    public async Task An_action_that_asks_waits_for_the_user_and_Allow_runs_it()
    {
        var canvas = await AddAskingCanvasAsync();
        var input = JsonNode.Parse("""{ "to": "staging" }""");

        var call = ActAsync(canvas.Id, "deploy", input);
        var ask = await AskedAsync();
        ask.Tool.ShouldBe("fleet_canvas_act");
        ask.Title.ShouldBe("Deploy · Deploys");
        ask.Id.ShouldStartWith(MachineHandoffAsks.CanvasActionIdPrefix);
        AskingKind.Ran.ShouldBeEmpty("nothing runs before the user answers");

        _asks.Answer(SessionId, ask.Id, PermissionReplies.Once).ShouldNotBeNull();
        var done = await call;

        done.Value!.Output.ShouldBe("Deployed as agent");
        AskingKind.Ran.ShouldBe(["deploy"]);
    }

    [Fact]
    public async Task Deny_refuses_the_action_with_words_for_the_agent()
    {
        var canvas = await AddAskingCanvasAsync();
        AskingKind.Ran.Clear();

        var call = ActAsync(canvas.Id, "deploy");
        var ask = await AskedAsync();
        _asks.Answer(SessionId, ask.Id, PermissionReplies.Reject);
        var refused = await call;

        refused.Error!.Kind.ShouldBe(CanvasErrorKind.Refused);
        refused.Error.Message.ShouldContain("The user said no to deploy");
        AskingKind.Ran.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_call_made_again_while_the_ask_waits_finds_the_same_ask_and_Always_stops_the_asking()
    {
        var canvas = await AddAskingCanvasAsync();

        var first = ActAsync(canvas.Id, "deploy");
        var ask = await AskedAsync();
        await Task.Run(() => _time.Advance(MachineHandoffAsks.Round));
        (await first).Value!.Choice.ShouldBe(PageChoiceOutput.StillWaiting);

        var again = ActAsync(canvas.Id, "deploy");
        _asks.Answer(SessionId, ask.Id, PermissionReplies.Always);
        (await again).IsSuccess.ShouldBeTrue();

        (await ActAsync(canvas.Id, "deploy")).IsSuccess.ShouldBeTrue("Always: no second ask for this canvas and action");
        var saved = (await _rules.ListAsync(SessionId)).ShouldHaveSingleItem("Always is a rule in the session's Allowed list, like any other");
        saved.Tool.ShouldBe(CanvasActionGate.RuleTool);
        saved.Patterns.ShouldBe([$"{AskingKind.Id}:{canvas.Id}:deploy"]);

        await _rules.RemoveAsync(SessionId, saved.Id);
        var again2 = ActAsync(canvas.Id, "deploy");
        (await AskedAsync()).Id.ShouldStartWith(MachineHandoffAsks.CanvasActionIdPrefix); // removing the rule makes it ask again
        _asks.EndAll(SessionId);
        await again2.WaitAsync(TimeSpan.FromSeconds(10));
        (await _raised.Reader.ReadAllRaisedAsync()).ShouldNotContain(EventTypes.PermissionAsked, "one ask, not two");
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
}

internal static class RaisedEvents
{
    /// <summary>The types of every event raised so far, without waiting for more.</summary>
    public static Task<List<string>> ReadAllRaisedAsync(this ChannelReader<HarnessEvent> reader)
    {
        var types = new List<string>();
        while (reader.TryRead(out var next))
            types.Add(next.Type);
        return Task.FromResult(types);
    }
}

/// <summary>A kind whose one action asks the user first, to prove the asks path: no shipped kind asks yet.</summary>
internal sealed class AskingKind : ICanvasKind
{
    public const string Id = "asking";

    /// <summary>The actions that ran, in order.</summary>
    public static List<string> Ran { get; } = [];

    public string Kind => Id;
    public string AllowedOp => CanvasOpNames.SetPage;
    public bool AnnouncesSessionPages => false;
    public string EmptyState() => "{}";
    public CanvasOp OpFromState(JsonNode? state) => throw new NotSupportedException();
    public IReadOnlyList<CanvasOp> Replace(string stateJson, CanvasChange target) => throw new NotSupportedException();
    public CanvasResult<CanvasChange> Apply(string stateJson, IReadOnlyList<CanvasOp> ops) => throw new NotSupportedException();
    public string RenderBody(Canvas canvas) => "";
    public string? AppId(Canvas canvas) => null;
    public int? PreviewPort(Canvas canvas) => null;
    public string? FleetPagePath(Canvas canvas) => null;

    public IReadOnlyList<CanvasAction> Actions { get; } = [new("deploy", "Deploy", "Deploys the current build.", "play", Asks: true)];

    public Task<IReadOnlyList<CanvasAction>> AvailableAsync(Canvas canvas, string sessionId, CanvasActionContext context) => Task.FromResult(Actions);

    public Task<CanvasResult<CanvasActionOutcome>> ActAsync(
        Canvas canvas, string sessionId, CanvasAction action, JsonNode? input, CanvasActor actor, CanvasActionContext context)
    {
        Ran.Add(action.Name);
        return Task.FromResult(CanvasResult.Ok(new CanvasActionOutcome($"Deployed as {actor.ToString().ToLowerInvariant()}")));
    }
}
