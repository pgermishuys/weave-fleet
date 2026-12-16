using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using WeaveFleet.Application.FleetTools;
using WeaveFleet.Domain.Events;
using WeaveFleet.Domain.Harnesses;
using WeaveFleet.Infrastructure.Harnesses;
using WeaveFleet.Infrastructure.Harnesses.Acp;
using WeaveFleet.Infrastructure.Harnesses.Copilot;

namespace WeaveFleet.Infrastructure.Tests.Harnesses.Acp;

/// <summary>
/// Views from MCP tools on GitHub Copilot (weave-copilot 0.3.0): the opt-in at initialize, the view a call's update
/// names, the view's reads and calls through <c>_fleet/mcp_app/*</c>, and weave-copilot's ask for a view's call, which
/// the card names. Invented server: harbor-metrics.
/// </summary>
public sealed class AcpMcpViewsTests
{
    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static AcpHarnessSession NewSession(FakeAcpAgent agent) =>
        new("copilot", "copilot-1", "fleet-1", "acp-1", "/work", agent, NullLogger.Instance);

    [Fact]
    public void Views_are_asked_for_at_initialize_only_when_the_switch_is_on()
    {
        var on = CopilotHarnessRuntime.InitializeRequest(mcpApps: true);
        var off = CopilotHarnessRuntime.InitializeRequest(mcpApps: false);

        on["clientCapabilities"]!["_meta"]!["mcpApps"]!.GetValue<bool>().ShouldBeTrue();
        on["clientCapabilities"]!["terminal"]!.GetValue<bool>().ShouldBeFalse();
        off["clientCapabilities"]!.AsObject().ContainsKey("_meta").ShouldBeFalse();
    }

    [Fact]
    public void A_call_whose_update_names_a_view_carries_it_as_the_metadata_the_card_reads_without_its_html()
    {
        var mapper = new AcpMapper("s1");
        mapper.Update(J("""{"sessionUpdate":"tool_call","toolCallId":"c1","title":"get_latency","kind":"other","status":"in_progress","_meta":{"toolName":"get_latency"}}"""));

        var done = mapper.Update(J("""
            {"sessionUpdate":"tool_call_update","toolCallId":"c1","status":"completed",
             "content":[{"type":"content","content":{"type":"text","text":"p95 now 212 ms"}}],
             "rawOutput":{"content":"p95 now 212 ms","detailedContent":"p95 now 212 ms"},
             "_meta":{"uiResource":{"uri":"ui://harbor-metrics/latency","mimeType":"text/html;profile=mcp-app","text":"<p>chart</p>","server":"harbor-metrics","tool":"get_latency"}}}
            """));

        var metadata = done.First(e => e.Type == EventTypes.MessagePartUpdated).Payload!.Value.GetProperty("part").GetProperty("state").GetProperty("metadata");
        var app = metadata.GetProperty("mcpApp");
        app.GetProperty("server").GetString().ShouldBe("harbor-metrics");
        app.GetProperty("resourceUri").GetString().ShouldBe("ui://harbor-metrics/latency");
        app.GetProperty("content")[0].GetProperty("text").GetString().ShouldBe("p95 now 212 ms");
        metadata.GetRawText().ShouldNotContain("<p>chart</p>", Case.Sensitive, "the card reads the view through the session; history keeps no copy of its html");
        mapper.Messages().Single().Parts.OfType<ToolUsePart>().Single().Metadata!.Value.GetProperty("mcpApp").GetProperty("server").GetString().ShouldBe("harbor-metrics");
    }

    [Fact]
    public void The_tools_own_result_is_what_the_view_gets_when_the_agent_passes_it()
    {
        var metadata = AcpMapper.McpAppMetadata(J("""
            {"_meta":{"uiResource":{"uri":"ui://harbor-metrics/latency","server":"harbor-metrics","tool":"get_latency"},
              "mcpResult":{"content":[{"type":"text","text":"p95 now 212 ms"}],"structuredContent":{"points":[180,212]},"_meta":{"cursor":"a"}}}}
            """), "ignored")!.Value.GetProperty("mcpApp");

        metadata.GetProperty("structuredContent").GetProperty("points")[1].GetInt32().ShouldBe(212);
        metadata.GetProperty("meta").GetProperty("cursor").GetString().ShouldBe("a");
        metadata.GetProperty("content")[0].GetProperty("text").GetString().ShouldBe("p95 now 212 ms");
    }

    [Fact]
    public void A_result_too_large_to_pass_falls_back_to_the_text()
    {
        var metadata = AcpMapper.McpAppMetadata(J("""
            {"rawOutput":{"content":"p95 now 212 ms"},
             "_meta":{"uiResource":{"uri":"ui://harbor-metrics/latency","server":"harbor-metrics","tool":"get_latency"},
              "mcpResult":{"omitted":"tooLarge","size":2000000}}}
            """), null)!.Value.GetProperty("mcpApp");

        metadata.GetProperty("content")[0].GetProperty("text").GetString().ShouldBe("p95 now 212 ms");
        metadata.TryGetProperty("structuredContent", out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData("""{"status":"completed"}""")]
    [InlineData("""{"_meta":{"uiResource":{"uri":"https://harbor.example/x","server":"harbor-metrics"}}}""")]
    [InlineData("""{"_meta":{"uiResource":{"uri":"ui://harbor-metrics/latency"}}}""")]
    public void A_call_without_a_ui_view_has_none(string update)
        => AcpMapper.McpAppMetadata(J(update), "text").ShouldBeNull();

    [Fact]
    public async Task A_views_read_and_call_go_to_weave_copilot_for_the_session_and_a_refusal_comes_back_as_the_views_failed_result()
    {
        await using var agent = new FakeAcpAgent();
        agent.Handle = (method, parameters) => method switch
        {
            "_fleet/mcp_app/read" => Task.FromResult<JsonNode?>(JsonNode.Parse("""{"contents":[{"uri":"ui://harbor-metrics/latency","mimeType":"text/html","text":"<p>chart</p>"}]}""")),
            "_fleet/mcp_app/call" when parameters.GetProperty("tool").GetString() == "set_alert" => throw new AcpException("Denied", -32003),
            "_fleet/mcp_app/call" => Task.FromResult<JsonNode?>(JsonNode.Parse("""{"content":[{"type":"text","text":"ok"}]}""")),
            _ => Task.FromResult<JsonNode?>(new JsonObject()),
        };
        await using var session = NewSession(agent);
        using var args = JsonDocument.Parse("""{"window":"7d"}""");

        var read = await session.ReadMcpViewResourceAsync("harbor-metrics", "ui://harbor-metrics/latency", CancellationToken.None);
        var called = await session.CallMcpViewToolAsync("harbor-metrics", "get_latency", args.RootElement, CancellationToken.None);
        var refused = await session.CallMcpViewToolAsync("harbor-metrics", "set_alert", null, CancellationToken.None);

        read!.Value.GetProperty("contents")[0].GetProperty("text").GetString().ShouldBe("<p>chart</p>");
        called!.Value.GetProperty("content")[0].GetProperty("text").GetString().ShouldBe("ok");
        refused!.Value.GetProperty("isError").GetBoolean().ShouldBeTrue();
        refused.Value.GetProperty("content")[0].GetProperty("text").GetString().ShouldBe("The user said no to this call.");
        var call = agent.Received.First(r => r.Method == "_fleet/mcp_app/call").Params;
        call.GetProperty("sessionId").GetString().ShouldBe("acp-1");
        call.GetProperty("server").GetString().ShouldBe("harbor-metrics");
        call.GetProperty("tool").GetString().ShouldBe("get_latency");
        call.GetProperty("arguments").GetProperty("window").GetString().ShouldBe("7d");
        agent.Received.First(r => r.Method == "_fleet/mcp_app/read").Params.GetProperty("uri").GetString().ShouldBe("ui://harbor-metrics/latency");
    }

    [Fact]
    public async Task An_agent_without_views_hands_Fleet_none_and_views_off_for_the_session_says_so()
    {
        await using var agent = new FakeAcpAgent();
        var off = false;
        agent.Handle = (_, _) => throw (off
            ? new AcpException("MCP App views are off for this session", -32000)
            : new AcpException("Method not found", -32601));
        await using var session = NewSession(agent);

        (await session.ReadMcpViewResourceAsync("harbor-metrics", "ui://harbor-metrics/latency", CancellationToken.None)).ShouldBeNull();
        (await session.CallMcpViewToolAsync("harbor-metrics", "get_latency", null, CancellationToken.None)).ShouldBeNull();
        off = true;
        var refused = await Should.ThrowAsync<McpViewRefusedException>(
            () => session.ReadMcpViewResourceAsync("harbor-metrics", "ui://harbor-metrics/latency", CancellationToken.None));
        refused.Message.ShouldBe("MCP App views are off for this session");
    }

    [Fact]
    public async Task Weave_copilots_ask_for_a_views_call_names_the_view_shows_its_arguments_and_leaves_the_session_idle()
    {
        await using var agent = new FakeAcpAgent();
        await using var session = NewSession(agent);
        await session.ApplyPermissionsAsync(new PermissionPolicy(PermissionLevels.Ask), CancellationToken.None);

        // Between turns: a view's call, not the agent's.
        var answered = agent.AskAsync("session/request_permission", new JsonObject
        {
            ["sessionId"] = "acp-1",
            ["toolCall"] = new JsonObject
            {
                ["toolCallId"] = "app-call-1", ["title"] = "harbor-metrics view wants to call set_alert", ["kind"] = "other",
                ["rawInput"] = new JsonObject { ["overMs"] = 300 },
                ["_meta"] = new JsonObject { ["toolName"] = "set_alert", ["mcpApp"] = new JsonObject { ["server"] = "harbor-metrics", ["tool"] = "set_alert" } },
            },
            ["options"] = new JsonArray(
                new JsonObject { ["optionId"] = "allow", ["name"] = "Allow", ["kind"] = "allow_once" },
                new JsonObject { ["optionId"] = "deny", ["name"] = "Deny", ["kind"] = "reject_once" }),
        });
        var seen = await ReadAsync(session, events => events.Any(e => e.Type == EventTypes.PermissionAsked));
        var ask = PermissionEvents.ReadAsk(seen.Last(e => e.Type == EventTypes.PermissionAsked))!;
        await session.ReplyToPermissionAsync(ask.Id, PermissionReplies.Once, null, CancellationToken.None);

        ask.View.ShouldBe("harbor-metrics");
        ask.Title.ShouldBe("""{"overMs":300}""");
        (await answered).GetProperty("outcome").GetProperty("optionId").GetString().ShouldBe("allow");
        (await ReadAsync(session, Idle)).ShouldContain(e => e.Type == EventTypes.PermissionReplied);
    }

    [Fact]
    public async Task Views_switched_since_the_process_started_take_a_new_process_on_the_next_prompt()
    {
        await using var first = new FakeAcpAgent();
        first.Handle = EndTurn;
        await using var second = new FakeAcpAgent();
        second.Handle = EndTurn;
        var on = false;
        var tools = new FleetToolSwitches(SessionMessages: false, Memory: false, WorkflowStep: false, Browser: false);
        await using var session = new AcpHarnessSession("copilot", "copilot-1", "fleet-1", "acp-1", "/work", first, NullLogger.Instance)
        {
            McpServers = new JsonArray(),
            FleetTools = tools,
            ReadFleetTools = () => Task.FromResult<FleetToolSwitches?>(tools),
            McpViews = false,
            ReadMcpViews = () => Task.FromResult(on),
            Relaunch = _ => Task.FromResult<IAcpAgent>(second),
        };

        await session.SendPromptAsync("one", null, CancellationToken.None);
        await ReadAsync(session, Idle);
        first.IsRunning.ShouldBeTrue("nothing changed: same process");

        on = true;
        await session.SendPromptAsync("two", null, CancellationToken.None);
        await ReadAsync(session, Idle);

        first.IsRunning.ShouldBeFalse();
        second.Received.Select(r => r.Method).ShouldBe(["session/load", "session/prompt"]);
        session.McpViews.ShouldBeTrue();
    }

    private static Task<JsonNode?> EndTurn(string method, JsonElement _) => Task.FromResult<JsonNode?>(new JsonObject { ["stopReason"] = "end_turn" });

    private static async Task<List<HarnessEvent>> ReadAsync(AcpHarnessSession session, Func<List<HarnessEvent>, bool> until)
    {
        var seen = new List<HarnessEvent>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var evt in session.SubscribeAsync(timeout.Token))
        {
            seen.Add(evt);
            if (until(seen))
                break;
        }

        return seen;
    }

    private static bool Idle(List<HarnessEvent> seen)
        => seen.Any(e => e.Type == EventTypes.SessionStatus && e.Payload!.Value.GetProperty("status").GetProperty("type").GetString() == "idle");
}
