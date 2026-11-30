using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using WeaveFleet.Domain.Harnesses;
using WeaveFleet.Infrastructure.Harnesses.OpenCode2;

namespace WeaveFleet.Infrastructure.Tests.Harnesses.OpenCode2;

/// <summary>
/// An OpenCode 2 session's asks: decided for the session's permission level, put to the user as Fleet's
/// <c>permission.asked</c> when the level doesn't allow them, and answered on V2's reply endpoint.
/// </summary>
public sealed class OpenCode2PermissionTests
{
    private const string Session = "ses_permission_session";

    [Fact]
    public async Task An_ask_the_level_allows_is_answered_once_and_the_user_never_sees_it()
    {
        var (api, server, session) = Start();
        await using var _ = server;
        await using var __ = session;

        session.OnEvent(Asked("per_1", "shell", "ls"));

        await WaitForAsync(() => api.Requests.Any(r => r.Path.EndsWith("/permission/per_1/reply", StringComparison.Ordinal)));
        Decision(api, "per_1").ShouldBe("once");
        (await ReadAvailableAsync(session)).ShouldNotContain(e => e.Type == EventTypes.PermissionAsked);
    }

    [Fact]
    public async Task An_ask_the_level_doesnt_allow_waits_for_the_user_and_the_session_needs_them()
    {
        var (api, server, session) = Start();
        await using var _ = server;
        await using var __ = session;
        await session.ApplyPermissionsAsync(new PermissionPolicy(PermissionLevels.Ask), CancellationToken.None);

        session.OnEvent(Asked("per_1", "shell", "git push origin main", command: "git push origin main"));

        var events = await ReadAvailableAsync(session);
        var asked = events.Where(e => e.Type == EventTypes.PermissionAsked).ShouldHaveSingleItem().Payload!.Value;
        asked.GetProperty("id").GetString().ShouldBe("per_1");
        asked.GetProperty("sessionId").GetString().ShouldBe("fleet-1");
        asked.GetProperty("kind").GetString().ShouldBe(PermissionKinds.Shell);
        asked.GetProperty("title").GetString().ShouldBe("git push origin main");
        asked.GetProperty("always").EnumerateArray().Select(a => a.GetString()).ShouldBe(["git push *"]);
        asked.GetProperty("callId").GetString().ShouldBe("call_1");
        StatusesIn(events).ShouldBe([ActivityStatuses.WaitingInput]);
        api.Requests.ShouldNotContain(r => r.Path.Contains("/permission/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_ask_V2_no_longer_holds_is_settled_when_its_answer_finds_nothing_so_the_card_comes_down()
    {
        // The turn was interrupted: V2 dropped the ask without a reply event, and answers 404 to the user's answer.
        var (_, server, session) = Start(permissionReply: HttpStatusCode.NotFound);
        await using var _ = server;
        await using var __ = session;
        await session.ApplyPermissionsAsync(new PermissionPolicy(PermissionLevels.Ask), CancellationToken.None);
        session.OnEvent(Asked("per_1", "shell", "git push origin main"));
        await ReadAvailableAsync(session);

        await session.ReplyToPermissionAsync("per_1", PermissionReplies.Once, null, CancellationToken.None);

        (await ReadAvailableAsync(session)).ShouldContain(e => e.Type == EventTypes.PermissionReplied);
        await Should.ThrowAsync<KeyNotFoundException>(() => session.ReplyToPermissionAsync("per_1", PermissionReplies.Once, null, CancellationToken.None));
    }

    [Fact]
    public async Task An_ask_for_an_mcp_tool_shows_its_name_and_its_input_not_the_wildcard_resource()
    {
        var (_, server, session) = Start();
        await using var _ = server;
        await using var __ = session;
        await session.ApplyPermissionsAsync(new PermissionPolicy(PermissionLevels.Ask), CancellationToken.None);

        // What V2's MCP tools assert: the tool's name, resource "*", and the call's input under metadata.input.
        session.OnEvent(Event("permission.asked", $$$"""
            {"id":"per_mcp","sessionID":"{{{Session}}}","action":"tracker_create_issue","resources":["*"],"save":["*"],
             "metadata":{"input":{"title":"Fix login","labels":["bug"]}},"source":{"type":"tool","messageID":"msg_1","id":"call_1"}}
            """));

        var events = await ReadAvailableAsync(session);
        var asked = events.Where(e => e.Type == EventTypes.PermissionAsked).ShouldHaveSingleItem().Payload!.Value;
        asked.GetProperty("tool").GetString().ShouldBe("tracker_create_issue");
        asked.GetProperty("title").GetString().ShouldNotBe("*");
        asked.GetProperty("title").GetString()!.ShouldContain("Fix login");
    }

    [Fact]
    public async Task Dont_ask_again_answers_this_ask_once_and_the_next_matching_one_without_the_user()
    {
        var (api, server, session) = Start();
        await using var _ = server;
        await using var __ = session;
        await session.ApplyPermissionsAsync(new PermissionPolicy(PermissionLevels.Ask), CancellationToken.None);
        session.OnEvent(Asked("per_1", "shell", "git push origin main"));
        await ReadAvailableAsync(session);

        await session.ReplyToPermissionAsync("per_1", PermissionReplies.Always, null, CancellationToken.None);

        // V2's own "always" would outlive the session; Fleet keeps the rule and tells V2 "once".
        Decision(api, "per_1").ShouldBe("once");
        var answered = await ReadAvailableAsync(session);
        answered.ShouldContain(e => e.Type == EventTypes.PermissionReplied);
        StatusesIn(answered).ShouldBe([ActivityStatuses.Busy]);

        session.OnEvent(Asked("per_2", "shell", "git push origin other"));
        await WaitForAsync(() => api.Requests.Any(r => r.Path.EndsWith("/permission/per_2/reply", StringComparison.Ordinal)));
        (await ReadAvailableAsync(session)).ShouldNotContain(e => e.Type == EventTypes.PermissionAsked);
    }

    [Fact]
    public async Task Dont_ask_again_on_a_command_v2_could_not_analyse_allows_only_that_command()
    {
        var (api, server, session) = Start();
        await using var _ = server;
        await using var __ = session;
        await session.ApplyPermissionsAsync(new PermissionPolicy(PermissionLevels.Ask), CancellationToken.None);
        // V2 asks about a command its scanner can't read with an empty save list (opencode 291c51b70).
        session.OnEvent(Event("permission.asked", $$$"""
            {"id":"per_1","sessionID":"{{{Session}}}","action":"shell","resources":["eval \"$(curl -s x)\""],"metadata":{"reason":"unparseable"},
             "source":{"type":"tool","messageID":"msg_1","id":"call_1"}}
            """));
        var asked = (await ReadAvailableAsync(session)).Where(e => e.Type == EventTypes.PermissionAsked).ShouldHaveSingleItem().Payload!.Value;
        asked.GetProperty("always").EnumerateArray().Select(a => a.GetString()).ShouldBe(["eval \"$(curl -s x)\""]);

        await session.ReplyToPermissionAsync("per_1", PermissionReplies.Always, null, CancellationToken.None);

        // Not every shell command from now on: another unreadable command asks again.
        session.OnEvent(Event("permission.asked", $$$"""
            {"id":"per_2","sessionID":"{{{Session}}}","action":"shell","resources":["rm -rf $(pwd)"],"metadata":{"reason":"unparseable"},
             "source":{"type":"tool","messageID":"msg_1","id":"call_2"}}
            """));
        (await ReadAvailableAsync(session)).ShouldContain(e => e.Type == EventTypes.PermissionAsked);
        api.Requests.ShouldNotContain(r => r.Path.EndsWith("/permission/per_2/reply", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Dont_ask_again_on_an_ask_with_no_save_list_never_widens_to_every_resource()
    {
        var (api, server, session) = Start();
        await using var _ = server;
        await using var __ = session;
        await session.ApplyPermissionsAsync(new PermissionPolicy(PermissionLevels.Ask), CancellationToken.None);
        // A command V2's scanner can't read asks for every directory (external_directory on "*") with no save list.
        session.OnEvent(Event("permission.asked", $$$"""
            {"id":"per_1","sessionID":"{{{Session}}}","action":"external_directory","resources":["*"],
             "source":{"type":"tool","messageID":"msg_1","id":"call_1"}}
            """));
        (await ReadAvailableAsync(session)).Where(e => e.Type == EventTypes.PermissionAsked).ShouldHaveSingleItem();

        await session.ReplyToPermissionAsync("per_1", PermissionReplies.Always, null, CancellationToken.None);

        // Allowed once, not for every folder from now on: a folder outside the session's asks again.
        session.OnEvent(Event("permission.asked", $$$"""
            {"id":"per_2","sessionID":"{{{Session}}}","action":"external_directory","resources":["/etc/*"],"save":["/etc/*"],
             "source":{"type":"tool","messageID":"msg_1","id":"call_2"}}
            """));
        (await ReadAvailableAsync(session)).ShouldContain(e => e.Type == EventTypes.PermissionAsked);
        api.Requests.ShouldNotContain(r => r.Path.EndsWith("/permission/per_2/reply", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_refusal_carries_the_users_words_to_the_agent()
    {
        var (api, server, session) = Start();
        await using var _ = server;
        await using var __ = session;
        await session.ApplyPermissionsAsync(new PermissionPolicy(PermissionLevels.Ask), CancellationToken.None);
        session.OnEvent(Asked("per_1", "shell", "rm -rf dist"));

        await session.ReplyToPermissionAsync("per_1", PermissionReplies.Reject, "Leave dist alone", CancellationToken.None);

        var body = JsonDocument.Parse(api.Requests.Last(r => r.Path.EndsWith("/permission/per_1/reply", StringComparison.Ordinal)).Body!).RootElement;
        body.GetProperty("decision").GetString().ShouldBe("reject");
        body.GetProperty("message").GetString().ShouldBe("Leave dist alone");
    }

    [Fact]
    public async Task An_answer_to_an_ask_that_no_longer_waits_says_so()
    {
        var (_, server, session) = Start();
        await using var _ = server;
        await using var __ = session;

        await Should.ThrowAsync<KeyNotFoundException>(
            () => session.ReplyToPermissionAsync("per_missing", PermissionReplies.Once, null, CancellationToken.None));
    }

    [Fact]
    public async Task A_turn_that_ends_takes_its_asks_with_it()
    {
        var (_, server, session) = Start();
        await using var _ = server;
        await using var __ = session;
        await session.ApplyPermissionsAsync(new PermissionPolicy(PermissionLevels.Ask), CancellationToken.None);
        session.OnEvent(Asked("per_1", "shell", "sleep 100"));
        await ReadAvailableAsync(session);

        session.OnEvent(Event("session.execution.interrupted", $$"""{"sessionID":"{{Session}}"}"""));

        var replied = (await ReadAvailableAsync(session)).Where(e => e.Type == EventTypes.PermissionReplied).ShouldHaveSingleItem().Payload!.Value;
        replied.GetProperty("reply").GetString().ShouldBe(PermissionReplies.Gone);
        await Should.ThrowAsync<KeyNotFoundException>(
            () => session.ReplyToPermissionAsync("per_1", PermissionReplies.Once, null, CancellationToken.None));
    }

    [Fact]
    public async Task The_sessions_rules_follow_the_level_and_keep_the_step_tool_hidden()
    {
        var (api, server, session) = Start(hidesStepTool: true);
        await using var _ = server;
        await using var __ = session;

        await session.ApplyPermissionsAsync(new PermissionPolicy(PermissionLevels.Edits), CancellationToken.None);
        await session.ApplyPermissionsAsync(new PermissionPolicy(PermissionLevels.Edits), CancellationToken.None);

        // Set once: the same level again changes nothing.
        var patch = api.Requests.Where(r => r.Method == HttpMethod.Patch).ShouldHaveSingleItem();
        var rules = JsonDocument.Parse(patch.Body!).RootElement.GetProperty("permissions").EnumerateArray()
            .Select(rule => (rule.GetProperty("action").GetString(), rule.GetProperty("effect").GetString())).ToList();
        rules[0].ShouldBe(("*", "ask"));
        rules.ShouldContain(("read", "allow"));
        rules.ShouldContain(("edit", "allow"));
        rules.ShouldNotContain(("shell", "allow"));
        rules[^2].ShouldBe(("browser", "deny"));
        rules[^1].ShouldBe((WeaveFleet.Application.Workflows.FleetWorkflows.StepTool, "deny"));
    }

    [Theory]
    [InlineData(PermissionLevels.All)]
    [InlineData(PermissionLevels.Ask)]
    [InlineData(PermissionLevels.Edits)]
    public void Every_level_keeps_the_browser_tools_hidden(string level)
    {
        // V2 applies the last rule that matches, so the deny must follow the allow or ask for everything.
        var rules = OpenCode2HttpClient.RulesFor(level, hideStepTool: false);
        rules[^1].ShouldBe(OpenCode2HttpClient.DenyBrowser);
        rules[0].Action.ShouldBe("*");
    }

    [Theory]
    [InlineData(PermissionLevels.All)]
    [InlineData(PermissionLevels.Ask)]
    [InlineData(PermissionLevels.Edits)]
    public void An_attached_browser_leaves_no_browser_deny_for_2_4_to_refuse_its_calls_by(string level)
    {
        // OpenCode 2.4's browser plugin refuses a call that any browser deny other than its own grant covers, wherever
        // the deny sits in the list, so an attached session carries none; the allow Fleet adds is the plugin's grant shape.
        var rules = OpenCode2HttpClient.WithBrowser(OpenCode2HttpClient.RulesFor(level, hideStepTool: true), attached: true);

        rules.ShouldNotContain(OpenCode2HttpClient.DenyBrowser);
        rules[^1].ShouldBe(OpenCode2HttpClient.AllowBrowser);
        OpenCode2HttpClient.BrowserAllowed(rules).ShouldBeTrue();
        // Detached, the tools hide again.
        OpenCode2HttpClient.WithBrowser(rules, attached: false).ShouldContain(OpenCode2HttpClient.DenyBrowser);
    }

    [Theory]
    [InlineData(PermissionLevels.All, false)]
    [InlineData(PermissionLevels.Ask, true)]
    [InlineData(PermissionLevels.Edits, true)]
    public void Only_a_level_that_asks_asks_v2_for_anything(string level, bool asks)
        => OpenCode2HttpClient.RulesFor(level, hideStepTool: false)
            .Any(rule => rule is { Action: "*", Effect: "ask" }).ShouldBe(asks);

    [Fact]
    public void A_read_only_run_asks_for_everything_but_reading_and_fleet_session_read()
    {
        var rules = OpenCode2HttpClient.RulesFor(PermissionLevels.Ask, hideStepTool: false, readOnly: true);
        var allowed = rules.Where(rule => rule.Effect == "allow").Select(rule => rule.Action).ToList();

        rules[0].ShouldBe(new OpenCode2PermissionRule { Action = "*", Resource = "*", Effect = "ask" });
        allowed.ShouldContain("read");
        allowed.ShouldContain("grep");
        allowed.ShouldContain("fleet_session_read");
        allowed.ShouldNotContain("fleet_*");
        // V2 never asks about a plugin tool, so Fleet's own tools are denied (hidden), then fleet_session_read allowed again.
        var denyFleet = rules.ToList().FindIndex(rule => rule is { Action: "fleet_*", Effect: "deny" });
        denyFleet.ShouldBeGreaterThan(0);
        rules.ToList().FindIndex(rule => rule is { Action: "fleet_session_read", Effect: "allow" }).ShouldBeGreaterThan(denyFleet);
        allowed.ShouldNotContain("edit");
        allowed.ShouldNotContain("bash");
        rules[^1].ShouldBe(OpenCode2HttpClient.DenyBrowser);
    }

    [Fact]
    public async Task A_resync_while_an_ask_waits_still_reads_needs_you_and_busy_once_it_is_answered()
    {
        // ResyncActivityStatusAsync trusts this read after a reconnect: a pending ask must not read as Working.
        var api = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/session/active" => Json("{\"data\":{\"" + Session + "\":{}}}"),
            var path when path == $"/api/session/{Session}/form" => Json("""{"data":[]}"""),
            var path when path == $"/api/session/{Session}" && request.Method == HttpMethod.Get => Json("{\"data\":{\"id\":\"" + Session + "\"}}"),
            _ => new HttpResponseMessage(HttpStatusCode.NoContent),
        });
        var server = new OpenCode2Server("local-user", OpenCode2Fixtures.ClientServing("", api), "token", process: null, NullLogger.Instance);
        await using var session = new OpenCode2HarnessSession(
            "opencode2-1",
            new OpenCode2SessionInfo { Id = Session },
            new OpenCode2SessionContext("fleet-1", "local-user", "/work", null, null),
            server,
            _ => Task.FromResult(server),
            analytics: null,
            NullLogger.Instance);
        await session.ApplyPermissionsAsync(new PermissionPolicy(PermissionLevels.Ask), CancellationToken.None);

        (await session.GetActivityStatusAsync(CancellationToken.None)).ShouldBe(ActivityStatuses.Busy);

        session.OnEvent(Asked("per_1", "shell", "git push origin main", command: "git push origin main"));
        (await session.GetActivityStatusAsync(CancellationToken.None)).ShouldBe(ActivityStatuses.WaitingInput);
    }

    [Fact]
    public async Task A_resync_finds_an_ask_that_came_while_the_stream_was_down()
    {
        var (session, _) = StartWithPermissions($$$"""{"data":[{"id":"per_gap","sessionID":"{{{Session}}}","action":"shell","resources":["git push origin main"],"save":["git push *"],"metadata":{"command":"git push origin main"},"source":{"type":"tool","messageID":"msg_1","id":"call_1"}}]}""");
        await using var _ = session;
        await session.ApplyPermissionsAsync(new PermissionPolicy(PermissionLevels.Ask), CancellationToken.None);

        await session.ResyncAsync(new HashSet<string> { Session }, CancellationToken.None);

        var events = await ReadAvailableAsync(session);
        events.Where(e => e.Type == EventTypes.PermissionAsked).ShouldHaveSingleItem().Payload!.Value.GetProperty("id").GetString().ShouldBe("per_gap");
        StatusesIn(events).Last().ShouldBe(ActivityStatuses.WaitingInput);
    }

    [Fact]
    public async Task A_resync_drops_an_ask_that_was_answered_elsewhere_while_the_stream_was_down()
    {
        var (session, _) = StartWithPermissions("""{"data":[]}""");
        await using var _ = session;
        await session.ApplyPermissionsAsync(new PermissionPolicy(PermissionLevels.Ask), CancellationToken.None);
        session.OnEvent(Asked("per_1", "shell", "git push origin main"));
        await ReadAvailableAsync(session);

        await session.ResyncAsync(new HashSet<string> { Session }, CancellationToken.None);

        var replied = (await ReadAvailableAsync(session)).Where(e => e.Type == EventTypes.PermissionReplied).ShouldHaveSingleItem().Payload!.Value;
        replied.GetProperty("reply").GetString().ShouldBe(PermissionReplies.Gone);
        await Should.ThrowAsync<KeyNotFoundException>(
            () => session.ReplyToPermissionAsync("per_1", PermissionReplies.Once, null, CancellationToken.None));
    }

    private static (OpenCode2HarnessSession Session, StubHandler Api) StartWithPermissions(string permissionList)
    {
        var api = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/session/active" => Json("{\"data\":{\"" + Session + "\":{}}}"),
            var path when path == $"/api/session/{Session}/form" => Json("""{"data":[]}"""),
            var path when path == $"/api/session/{Session}/permission" && request.Method == HttpMethod.Get => Json(permissionList),
            var path when path.StartsWith($"/api/session/{Session}/message", StringComparison.Ordinal) => Json("""{"data":[]}"""),
            var path when path == $"/api/session/{Session}" && request.Method == HttpMethod.Get => Json("{\"data\":{\"id\":\"" + Session + "\"}}"),
            _ => new HttpResponseMessage(HttpStatusCode.NoContent),
        });
        var server = new OpenCode2Server("local-user", OpenCode2Fixtures.ClientServing("", api), "token", process: null, NullLogger.Instance);
        var session = new OpenCode2HarnessSession(
            "opencode2-1",
            new OpenCode2SessionInfo { Id = Session },
            new OpenCode2SessionContext("fleet-1", "local-user", "/work", null, null),
            server,
            _ => Task.FromResult(server),
            analytics: null,
            NullLogger.Instance);
        return (session, api);
    }

    private static HttpResponseMessage Json(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static (StubHandler Api, OpenCode2Server Server, OpenCode2HarnessSession Session) Start(bool hidesStepTool = false, HttpStatusCode permissionReply = HttpStatusCode.NoContent)
    {
        var permissions = hidesStepTool
            ? $$"""[{"action":"*","resource":"*","effect":"allow"},{"action":"{{WeaveFleet.Application.Workflows.FleetWorkflows.StepTool}}","resource":"*","effect":"deny"}]"""
            : """[{"action":"*","resource":"*","effect":"allow"}]""";
        var api = new StubHandler(request => request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == $"/api/session/{Session}"
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$$"""{"data":{"id":"{{{Session}}}","permissions":{{{permissions}}}}}""", Encoding.UTF8, "application/json"),
            }
            : new HttpResponseMessage(request.RequestUri!.AbsolutePath.Contains("/permission/", StringComparison.Ordinal) ? permissionReply : HttpStatusCode.NoContent));
        var server = new OpenCode2Server("local-user", OpenCode2Fixtures.ClientServing("", api), "token", process: null, NullLogger.Instance);
        var session = new OpenCode2HarnessSession(
            "opencode2-1",
            new OpenCode2SessionInfo { Id = Session },
            new OpenCode2SessionContext("fleet-1", "local-user", "/work", null, null),
            server,
            _ => Task.FromResult(server),
            analytics: null,
            NullLogger.Instance);
        return (api, server, session);
    }

    private static OpenCode2Event Asked(string id, string action, string resource, string? command = null)
        => Event("permission.asked", JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = id,
            ["sessionID"] = Session,
            ["action"] = action,
            ["resources"] = new[] { resource },
            ["save"] = new[] { string.Join(' ', resource.Split(' ').Take(2)) + " *" },
            ["metadata"] = command is null ? new Dictionary<string, object?>() : new Dictionary<string, object?> { ["command"] = command },
            ["source"] = new Dictionary<string, object?> { ["type"] = "tool", ["messageID"] = "msg_1", ["id"] = "call_1" },
        }));

    private static string? Decision(StubHandler api, string id)
        => JsonDocument.Parse(api.Requests.Last(r => r.Path.EndsWith($"/permission/{id}/reply", StringComparison.Ordinal)).Body!)
            .RootElement.GetProperty("decision").GetString();

    private static List<string?> StatusesIn(IEnumerable<HarnessEvent> events)
        => [.. events.Where(e => e.Type == EventTypes.SessionStatus)
            .Select(e => e.Payload!.Value.GetProperty("status").GetProperty("type").GetString())];

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The condition never held.");
            await Task.Delay(20);
        }
    }

    private static async Task<List<HarnessEvent>> ReadAvailableAsync(OpenCode2HarnessSession session)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var events = new List<HarnessEvent>();
        try
        {
            await foreach (var evt in session.SubscribeAsync(timeout.Token))
                events.Add(evt);
        }
        catch (OperationCanceledException)
        {
            // Read everything written so far.
        }

        return events;
    }

    private static OpenCode2Event Event(string type, string data) => new()
    {
        Id = $"evt_{Guid.NewGuid():N}",
        Created = 1_789_764_124_966,
        Type = type,
        Data = JsonDocument.Parse(data).RootElement.Clone(),
    };
}
