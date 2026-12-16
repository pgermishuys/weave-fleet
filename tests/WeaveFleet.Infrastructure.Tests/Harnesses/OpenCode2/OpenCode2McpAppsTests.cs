using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using WeaveFleet.Domain.Harnesses;
using WeaveFleet.Infrastructure.Harnesses.OpenCode2;

namespace WeaveFleet.Infrastructure.Tests.Harnesses.OpenCode2;

/// <summary>
/// Views from MCP tools on OpenCode 2 (2.5.0 and later, flag <c>mcp_apps</c>): Fleet starts V2 with the flag when the
/// owner switched views on, reads a view's resource and passes on its tool calls through V2's experimental MCP App
/// routes, and V2's ask for a view's call says which view asks. Invented server: harbor-metrics.
/// </summary>
public sealed class OpenCode2McpAppsTests
{
    private const string Session = "ses_views";

    [Theory]
    [InlineData(null, "mcp_apps")]
    [InlineData("", "mcp_apps")]
    [InlineData("artifacts", "artifacts,mcp_apps")]
    [InlineData("artifacts,-mcp_apps", "artifacts,mcp_apps")]
    [InlineData("mcp_apps, all", "all,mcp_apps")]
    public void The_flag_is_added_to_whatever_flags_the_user_set(string? flags, string expected)
        => McpAppsFlags.With(flags).ShouldBe(expected);

    [Fact]
    public async Task A_views_resource_is_read_from_V2_s_app_route_in_the_sessions_folder()
    {
        var api = new StubHandler(_ => Json("""{"location":{"directory":"/work"},"data":{"server":"harbor-metrics","uri":"ui://harbor-metrics/latency","contents":[{"type":"text","uri":"ui://harbor-metrics/latency","text":"<p>chart</p>","mimeType":"text/html;profile=mcp-app"}]}}"""));
        var (server, session) = Start(api, mcpApps: true);
        await using var _ = server;
        await using var __ = session;

        var read = await session.ReadMcpViewResourceAsync("harbor-metrics", "ui://harbor-metrics/latency", CancellationToken.None);

        read!.Value.GetProperty("contents")[0].GetProperty("text").GetString().ShouldBe("<p>chart</p>");
        var request = api.Requests.Single(r => r.Path.Contains("/mcp/", StringComparison.Ordinal));
        request.Method.ShouldBe(HttpMethod.Post);
        request.Path.ShouldBe("/api/experimental/mcp/harbor-metrics/app/resource");
        api.Uris.ShouldContain(u => u.Contains("location%5Bdirectory%5D=%2Fwork", StringComparison.Ordinal));
        using var body = JsonDocument.Parse(request.Body!);
        body.RootElement.GetProperty("sessionID").GetString().ShouldBe(Session);
        body.RootElement.GetProperty("uri").GetString().ShouldBe("ui://harbor-metrics/latency");
    }

    [Fact]
    public async Task V2_s_refusal_reaches_the_card_in_its_own_words()
    {
        var api = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("""{"_tag":"McpTool.AppRefusedError","message":"MCP server \"harbor-metrics\" offers no resources"}""", Encoding.UTF8, "application/json"),
        });
        var (server, session) = Start(api, mcpApps: true);
        await using var _ = server;
        await using var __ = session;

        var refused = await Should.ThrowAsync<McpViewRefusedException>(
            () => session.ReadMcpViewResourceAsync("harbor-metrics", "ui://harbor-metrics/latency", CancellationToken.None));

        refused.Message.ShouldBe("MCP server \"harbor-metrics\" offers no resources");
    }

    [Fact]
    public async Task A_views_tool_call_goes_to_V2_with_its_arguments_and_a_refusal_comes_back_as_a_failed_result()
    {
        var refuse = false;
        var api = new StubHandler(_ => refuse
            ? new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"message":"The user declined the request"}""", Encoding.UTF8, "application/json") }
            : Json("""{"location":{"directory":"/work"},"data":{"isError":false,"content":[{"type":"text","text":"Alert set"}]}}"""));
        var (server, session) = Start(api, mcpApps: true);
        await using var _ = server;
        await using var __ = session;
        using var args = JsonDocument.Parse("""{"service":"harbor-api","overMs":300}""");

        var result = await session.CallMcpViewToolAsync("harbor-metrics", "set_alert", args.RootElement, CancellationToken.None);
        refuse = true;
        var refused = await session.CallMcpViewToolAsync("harbor-metrics", "set_alert", args.RootElement, CancellationToken.None);

        result!.Value.GetProperty("content")[0].GetProperty("text").GetString().ShouldBe("Alert set");
        var request = api.Requests.First(r => r.Path == "/api/experimental/mcp/harbor-metrics/app/call");
        using var body = JsonDocument.Parse(request.Body!);
        body.RootElement.GetProperty("name").GetString().ShouldBe("set_alert");
        body.RootElement.GetProperty("arguments").GetProperty("overMs").GetInt32().ShouldBe(300);
        refused!.Value.GetProperty("isError").GetBoolean().ShouldBeTrue();
        refused.Value.GetProperty("content")[0].GetProperty("text").GetString().ShouldBe("The user declined the request");
    }

    [Fact]
    public async Task A_server_started_without_views_hands_Fleet_none_and_asks_V2_nothing()
    {
        var api = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var (server, session) = Start(api, mcpApps: false);
        await using var _ = server;
        await using var __ = session;

        (await session.ReadMcpViewResourceAsync("harbor-metrics", "ui://harbor-metrics/latency", CancellationToken.None)).ShouldBeNull();
        (await session.CallMcpViewToolAsync("harbor-metrics", "get_latency", null, CancellationToken.None)).ShouldBeNull();
        api.Requests.ShouldNotContain(r => r.Path.Contains("/mcp/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task V2_s_ask_for_a_views_call_names_the_view()
    {
        var gate = new TaskCompletionSource<HttpResponseMessage>();
        var api = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            var path when path.EndsWith("/app/call", StringComparison.Ordinal) => gate.Task.GetAwaiter().GetResult(),
            $"/api/session/{Session}" when request.Method == HttpMethod.Get
                => Json("{\"data\":{\"id\":\"" + Session + "\",\"permissions\":[{\"action\":\"*\",\"resource\":\"*\",\"effect\":\"allow\"}]}}"),
            _ => new HttpResponseMessage(HttpStatusCode.NoContent),
        });
        var (server, session) = Start(api, mcpApps: true);
        await using var _ = server;
        await using var __ = session;
        await session.ApplyPermissionsAsync(new PermissionPolicy(PermissionLevels.Ask), CancellationToken.None);

        // V2 asks under the tool's own name while the view's call waits, with metadata.app.
        var call = Task.Run(() => session.CallMcpViewToolAsync("harbor-metrics", "set_alert", null, CancellationToken.None));
        await WaitForAsync(() => api.Requests.Any(r => r.Path.EndsWith("/app/call", StringComparison.Ordinal)));
        session.OnEvent(Event("permission.asked", $$$"""
            {"id":"per_view","sessionID":"{{{Session}}}","action":"harbor-metrics_set_alert","resources":["*"],"save":["*"],
             "metadata":{"input":{"overMs":300},"app":true} }
            """));
        session.OnEvent(Event("permission.asked", $$$"""
            {"id":"per_model","sessionID":"{{{Session}}}","action":"harbor-metrics_get_latency","resources":["*"],"save":["*"],
             "metadata":{"input":{"window":"24h"} } }
            """));
        gate.SetResult(Json("""{"data":{"isError":false,"content":[]}}"""));
        await call;

        var asks = (await ReadAvailableAsync(session)).Where(e => e.Type == EventTypes.PermissionAsked).Select(e => e.Payload!.Value).ToList();
        asks.Single(a => a.GetProperty("id").GetString() == "per_view").GetProperty("view").GetString().ShouldBe("harbor-metrics");
        var model = asks.Single(a => a.GetProperty("id").GetString() == "per_model");
        (model.TryGetProperty("view", out var view) && view.ValueKind != JsonValueKind.Null).ShouldBeFalse("the agent's own call of an MCP tool isn't a view's");
    }

    [Theory]
    [InlineData("harbor-metrics", "set_alert", "harbor-metrics_set_alert")]
    [InlineData("acme.tools", "do it", "acme_tools_do_it")]
    public void The_name_V2_asks_under_is_server_and_tool_made_safe(string server, string tool, string expected)
        => OpenCode2HarnessSession.McpToolAction(server, tool).ShouldBe(expected);

    private static (OpenCode2Server Server, OpenCode2HarnessSession Session) Start(StubHandler api, bool mcpApps)
    {
        var client = new OpenCode2HttpClient(
            new HttpClient(api) { BaseAddress = new Uri("http://127.0.0.1:1/") },
            new HttpClient(api) { BaseAddress = new Uri("http://127.0.0.1:1/") },
            NullLogger<OpenCode2HttpClient>.Instance);
        var server = new OpenCode2Server("local-user", client, "token", process: null, NullLogger.Instance,
            OpenCode2ServerSetup.None with { McpApps = mcpApps });
        var session = new OpenCode2HarnessSession(
            "opencode2-1",
            new OpenCode2SessionInfo { Id = Session },
            new OpenCode2SessionContext("fleet-1", "local-user", "/work", null, null),
            server,
            _ => Task.FromResult(server),
            analytics: null,
            NullLogger.Instance);
        return (server, session);
    }

    private static HttpResponseMessage Json(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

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
