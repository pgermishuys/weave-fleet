using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using WeaveFleet.Api.Auth;
using WeaveFleet.Api.Tests.Infrastructure;
using WeaveFleet.Application.Browser;
using WeaveFleet.Application.Canvases;
using WeaveFleet.Application.Data;
using WeaveFleet.Application.FleetTools;
using WeaveFleet.Application.Memory;
using WeaveFleet.Application.Pages;
using WeaveFleet.Application.Sessions;
using WeaveFleet.Application.Users;
using WeaveFleet.Domain.Entities;
using WeaveFleet.Domain.Repositories;

namespace WeaveFleet.Api.Tests.Endpoints;

/// <summary>
/// Fleet's MCP server, at <c>/mcp</c> under a harness process's <c>/agent/{token}</c> prefix, on a Fleet that requires its
/// access token. The harness's side (which session a token and a call are) is faked; its own rules are covered in the
/// Infrastructure tests.
/// </summary>
#pragma warning disable CA1001 // Type owns disposable fields — disposal handled by IAsyncLifetime.DisposeAsync
public sealed class McpEndpointTests : IClassFixture<McpEndpointTests.Server>, IAsyncLifetime
#pragma warning restore CA1001
{
    private const string Token = "bridge-1";
    private const string HarnessSessionId = "cc-1";
    private const string SessionId = "sess-owner";
    private const string Owner = "owner-user";
    private const string Url = $"/agent/{Token}/mcp";

    private readonly ApiWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public McpEndpointTests(Server server)
    {
        _factory = server.Factory;
        _client = _factory.CreateClient();
    }

    /// <summary>Every test starts with the switches at their defaults, no canvases, and the session not in a workflow.</summary>
    public async Task InitializeAsync()
    {
        using var scope = _factory.Services.CreateScope();
        using var connection = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        await connection.ExecuteAsync("""
            DELETE FROM user_preferences;
            DELETE FROM canvases;
            UPDATE sessions SET workflow_run_id = NULL;
            """);
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        return Task.CompletedTask;
    }

#pragma warning disable CA1001 // Type owns disposable fields — disposal handled by IAsyncLifetime.DisposeAsync
    public sealed class Server : IAsyncLifetime
#pragma warning restore CA1001
    {
        public ApiWebApplicationFactory Factory { get; } = CreateFactory(simulateLocalhost: true);

        public Task InitializeAsync() => SeedSessionAsync(Factory);

        public async Task DisposeAsync() => await Factory.DisposeAsync();
    }

    // ── The handshake ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Initialize_answers_in_the_clients_version_with_the_tools_capability()
    {
        var result = await ResultAsync(1, "initialize", new { protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = new { name = "claude-code", version = "2.1.290" } });

        result.GetProperty("protocolVersion").GetString().ShouldBe("2025-11-25");
        result.GetProperty("capabilities").GetProperty("tools").GetProperty("listChanged").GetBoolean().ShouldBeFalse();
        result.GetProperty("serverInfo").GetProperty("name").GetString().ShouldBe("fleet");
    }

    [Fact]
    public async Task A_version_Fleet_doesnt_know_is_answered_in_the_newest_it_does()
    {
        var result = await ResultAsync(1, "initialize", new { protocolVersion = "2099-01-01" });

        result.GetProperty("protocolVersion").GetString().ShouldBe(WeaveFleet.Api.Endpoints.McpEndpoints.LatestProtocolVersion);
    }

    [Fact]
    public async Task A_response_is_JSON_RPC_with_the_requests_id()
    {
        var response = await PostAsync("""{"jsonrpc":"2.0","id":"ping-7","method":"ping"}""");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/json");
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("jsonrpc").GetString().ShouldBe("2.0");
        body.GetProperty("id").GetString().ShouldBe("ping-7");
        body.GetProperty("result").EnumerateObject().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_notification_is_accepted_with_nothing_to_say()
    {
        var response = await PostAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await response.Content.ReadAsStringAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_method_Fleet_doesnt_have_is_not_found()
    {
        // Claude Code 2.1.290 tries the 2026-07-28 discovery first, and falls back to initialize on this.
        var error = await ErrorAsync(1, "server/discover", new { });

        error.GetProperty("code").GetInt32().ShouldBe(-32601);
    }

    [Fact]
    public async Task A_request_that_isnt_JSON_is_a_parse_error_with_no_id()
    {
        var body = await (await PostAsync("{not json")).Content.ReadFromJsonAsync<JsonElement>();

        body.GetProperty("error").GetProperty("code").GetInt32().ShouldBe(-32700);
        body.GetProperty("id").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task A_batch_is_an_invalid_request()
    {
        var body = await (await PostAsync("""[{"jsonrpc":"2.0","id":1,"method":"ping"}]""")).Content.ReadFromJsonAsync<JsonElement>();

        body.GetProperty("error").GetProperty("code").GetInt32().ShouldBe(-32600);
    }

    // ── Who can reach it ───────────────────────────────────────────────────────

    [Theory]
    [InlineData("POST")]
    [InlineData("GET")]
    [InlineData("DELETE")]
    public async Task Without_an_agents_prefix_there_is_no_MCP_server(string method)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), "/mcp")
        {
            Content = method == "GET" ? null : new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Encoding.UTF8, "application/json"),
        };

        var response = await _client!.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await response.Content.ReadAsStringAsync()).ShouldNotContain("fleet_canvas");
    }

    [Fact]
    public async Task A_token_no_process_has_is_not_found()
    {
        using var content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Encoding.UTF8, "application/json");

        (await _client!.PostAsync("/agent/not-a-token/mcp", content)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_valid_token_from_another_machine_is_not_found()
    {
        await using var factory = CreateFactory(simulateLocalhost: false);
        using var client = factory.CreateClient();
        using var content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Encoding.UTF8, "application/json");

        (await client.PostAsync(Url, content)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task There_is_no_event_stream_to_open_or_session_to_end()
    {
        (await _client!.GetAsync(Url)).StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
        (await _client!.DeleteAsync(Url)).StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
    }

    // ── tools/list ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_list_has_the_tools_every_session_gets_with_the_plugins_descriptions_and_inputs()
    {
        var tools = await ToolsAsync();

        tools.Select(tool => tool.GetProperty("name").GetString()).ShouldBe(
        [
            "fleet_canvas_list", "fleet_canvas_read", "fleet_canvas_focus",
            "fleet_page_show", "fleet_app_start", "fleet_browser_open", "fleet_browser_read", "fleet_browser_act",
            "fleet_browser_screenshot", "fleet_session_read",
        ]);
        var page = tools.Single(tool => tool.GetProperty("name").GetString() == "fleet_page_show");
        page.GetProperty("description").GetString().ShouldBe(FleetToolCatalog.Find("fleet_page_show")!.Description);
        page.GetProperty("inputSchema").GetProperty("required").EnumerateArray().Select(name => name.GetString()).ShouldBe(["path", "placement", "title", "waitForChoice"]);
    }

    [Fact]
    public async Task Each_switch_adds_its_tools_and_Settings_Browser_off_takes_the_browsers_away()
    {
        await SetPreferencesAsync(
            (AgentMemory.PreferenceKey, "true"),
            (SessionMessages.PreferenceKey, "true"),
            (AgentBrowserSettings.EnabledKey, "false"));

        var names = (await ToolsAsync()).Select(tool => tool.GetProperty("name").GetString()).ToList();

        names.ShouldContain("fleet_memory_save");
        names.ShouldContain("fleet_memory_forget");
        names.ShouldContain("fleet_message");
        names.ShouldNotContain("fleet_browser_read");
        names.ShouldNotContain("fleet_browser_act");
        // Not a workflow step's session.
        names.ShouldNotContain("fleet_step_done");
    }

    [Fact]
    public async Task Canvas_kinds_adds_its_tools_when_it_is_on_and_takes_them_away_when_it_is_off()
    {
        string[] kindTools = ["fleet_canvas_kinds", "fleet_canvas_open", "fleet_canvas_write", "fleet_canvas_act"];
        try
        {
            await SetPreferencesAsync((CanvasKindsFeature.PreferenceKey, "true"));
            var on = await ToolsAsync();
            on.Select(tool => tool.GetProperty("name").GetString()).Where(kindTools.Contains).ShouldBe(kindTools);
            var write = on.Single(tool => tool.GetProperty("name").GetString() == "fleet_canvas_write");
            write.GetProperty("inputSchema").GetProperty("required").EnumerateArray().Select(n => n.GetString()).ShouldBe(["canvasId", "patch", "ifVersion"]);
        }
        finally
        {
            await SetPreferencesAsync((CanvasKindsFeature.PreferenceKey, "false"));
        }

        (await ToolsAsync()).Select(tool => tool.GetProperty("name").GetString()).ShouldNotContain(name => kindTools.Contains(name));
        // Off, a call to one is a tool Fleet doesn't have.
        (await ErrorAsync(5, "tools/call", new { name = "fleet_canvas_kinds", arguments = new { } })).GetProperty("code").GetInt32().ShouldBe(-32602);
    }

    [Fact]
    public async Task With_a_machine_to_hand_work_to_a_call_may_leave_machine_out_for_this_machine()
    {
        var machines = _factory.Services.GetRequiredService<IRemoteMachineRepository>();
        await machines.UpsertAsync(new RemoteMachine { Id = "lantern-id", Name = "lantern", BaseUrl = "http://lantern.test:6262", EncryptedToken = "x", AgentWork = MachineAgentWork.Ask });
        try
        {
            var tools = await ToolsAsync();
            foreach (var name in new[] { "fleet_message", "fleet_session_read" })
            {
                var schema = tools.Single(tool => tool.GetProperty("name").GetString() == name).GetProperty("inputSchema");
                // Claude Code and GitHub Copilot check a call against this list before Fleet sees it.
                schema.GetProperty("required").EnumerateArray().Select(n => n.GetString()).ShouldNotContain("machine", name);
                var machine = schema.GetProperty("properties").GetProperty("machine");
                machine.GetProperty("description").GetString()!.ShouldContain("Leave it out, or an empty string, for a session on this machine.");
            }

            // Left out, it's this machine, exactly as an empty string is.
            var read = tools.Single(tool => tool.GetProperty("name").GetString() == "fleet_session_read").GetProperty("inputSchema");
            var leftOut = new Dictionary<string, object> { ["sessionId"] = SessionId, ["before"] = "", ["limit"] = 5 };
            read.GetProperty("required").EnumerateArray().Select(n => n.GetString()!).ShouldBeSubsetOf(leftOut.Keys);
            var withoutMachine = await CallAsync("fleet_session_read", leftOut);
            var emptyMachine = await CallAsync("fleet_session_read", new Dictionary<string, object>(leftOut) { ["machine"] = "" });
            withoutMachine.GetRawText().ShouldBe(emptyMachine.GetRawText());
            withoutMachine.GetRawText().ShouldNotContain("lantern");
        }
        finally
        {
            await machines.DeleteAsync("lantern-id");
        }
    }

    // ── tools/call ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Memory_search_is_offered_only_with_memory_and_Search_older_notes_on_and_finds_a_note_by_its_words()
    {
        await SetPreferencesAsync((AgentMemory.PreferenceKey, "true"));
        (await ToolsAsync()).Select(tool => tool.GetProperty("name").GetString()).ShouldNotContain("fleet_memory_search");

        await SetPreferencesAsync((AgentMemory.PreferenceKey, "true"), (AgentMemory.SearchPreferenceKey, "true"));
        (await ToolsAsync()).Select(tool => tool.GetProperty("name").GetString()).ShouldContain("fleet_memory_search");

        await CallAsync("fleet_memory_save", new { text = "Cut a release by tagging main.", list = "machine", kind = "learned", replaces = "", how = "ran the workflow" });
        await CallAsync("fleet_memory_save", new { text = "Disk fills at /tmp.", list = "machine", kind = "learned", replaces = "" });

        var found = await CallAsync("fleet_memory_search", new { query = "release", list = "machine" });

        found.GetProperty("isError").GetBoolean().ShouldBeFalse();
        var text = found.GetProperty("content").EnumerateArray().Single().GetProperty("text").GetString()!;
        text.ShouldContain("Cut a release by tagging main.");
        text.ShouldContain("tested: ran the workflow");
        text.ShouldNotContain("Disk fills");
        var notes = await _factory!.Services.GetRequiredService<IMemoryStore>().ListAsync("owner-user");
        notes.Single(note => note.Text.StartsWith("Cut a release", StringComparison.Ordinal)).Found.ShouldBe(1);

        await SetPreferencesAsync((AgentMemory.PreferenceKey, "true"), (AgentMemory.SearchPreferenceKey, "false"));
        (await ErrorAsync(9, "tools/call", new { name = "fleet_memory_search", arguments = new { query = "release", list = "machine" } }))
            .GetProperty("code").GetInt32().ShouldBe(-32602);
    }

    [Fact]
    public async Task A_memory_save_keeps_how_the_note_is_known_and_still_saves_without_it()
    {
        await SetPreferencesAsync((AgentMemory.PreferenceKey, "true"));

        var tested = await CallAsync("fleet_memory_save", new { text = "Use gh for GitHub.", list = "machine", kind = "learned", replaces = "", how = "ran gh pr list" });
        var older = await CallAsync("fleet_memory_save", new { text = "Disk fills at /tmp.", list = "machine", kind = "learned", replaces = "" });

        tested.GetProperty("isError").GetBoolean().ShouldBeFalse();
        older.GetProperty("isError").GetBoolean().ShouldBeFalse();
        var notes = await _factory!.Services.GetRequiredService<IMemoryStore>().ListAsync("owner-user");
        notes.Single(note => note.Text == "Use gh for GitHub.").How.ShouldBe("ran gh pr list");
        notes.Single(note => note.Text == "Disk fills at /tmp.").How.ShouldBeNull();
    }

    [Fact]
    public async Task A_call_runs_the_tool_for_the_callers_session_and_keeps_its_card_for_the_harness()
    {
        var result = await CallAsync("fleet_browser_open", new { url = "http://localhost:5173/", title = "Flow" }, callId: "toolu_open");

        result.GetProperty("isError").GetBoolean().ShouldBeFalse();
        var text = result.GetProperty("content").EnumerateArray().ShouldHaveSingleItem();
        text.GetProperty("type").GetString().ShouldBe("text");
        text.GetProperty("text").GetString()!.ShouldStartWith("Showing http://localhost:5173/ in \"Flow\" (cv_");
        text.TryGetProperty("data", out _).ShouldBeFalse();

        // What the tool card shows: the plugins' title and metadata, by the harness's id for the call.
        var record = _factory!.Services.GetRequiredService<FleetToolCallRecords>().Take("toolu_open").ShouldNotBeNull();
        record.Title.ShouldBe("Flow · http://localhost:5173/");
        record.Metadata.GetProperty("canvasId").GetString()!.ShouldStartWith("cv_");
        record.Metadata.GetProperty("version").GetInt32().ShouldBe(1);

        using var scope = _factory.Services.CreateScope();
        using var connection = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        (await connection.ExecuteScalarAsync<string>("SELECT session_id FROM canvases WHERE title = 'Flow'")).ShouldBe(SessionId);
    }

    [Fact]
    public async Task A_screenshot_comes_back_as_an_image_the_model_sees_and_a_picture_the_conversation_shows()
    {
        var opened = await CallAsync("fleet_browser_open", new { url = "http://localhost:5173/", title = "Shop" }, callId: "toolu_browser");
        opened.GetProperty("isError").GetBoolean().ShouldBeFalse();
        var canvasId = _factory!.Services.GetRequiredService<FleetToolCallRecords>().Take("toolu_browser")!.Metadata.GetProperty("canvasId").GetString();

        var result = await CallAsync("fleet_browser_screenshot", new { canvasId, path = "", viewport = "desktop" }, callId: "toolu_shot");

        var content = result.GetProperty("content").EnumerateArray().ToList();
        content.Select(item => item.GetProperty("type").GetString()).ShouldBe(["text", "image"]);
        content[1].GetProperty("mimeType").GetString().ShouldBe("image/png");
        Convert.FromBase64String(content[1].GetProperty("data").GetString()!).ShouldBe(FakeScreenshotter.Png);

        var screenshot = _factory.Services.GetRequiredService<FleetToolCallRecords>().Take("toolu_shot")!.Metadata.GetProperty("screenshot");
        screenshot.EnumerateObject().Select(property => property.Name).ShouldBe(["sessionId", "id", "width", "height"]);
        screenshot.GetProperty("sessionId").GetString().ShouldBe(SessionId);
        screenshot.GetProperty("width").GetInt32().ShouldBe(1280);
    }

    [Fact]
    public async Task A_page_shown_in_the_conversation_is_named_in_the_call_s_metadata_for_the_conversation()
    {
        var folder = Directory.CreateTempSubdirectory("fleet-mcp-page-");
        try
        {
            var file = Path.Combine(folder.FullName, "times.html");
            await File.WriteAllTextAsync(file, "<!doctype html><title>CI</title><p>Times</p>");

            var result = await CallAsync("fleet_page_show", new { path = file, placement = "conversation", title = "CI test times" }, callId: "toolu_page");

            result.GetProperty("isError").GetBoolean().ShouldBeFalse();
            var record = _factory!.Services.GetRequiredService<FleetToolCallRecords>().Take("toolu_page").ShouldNotBeNull();
            record.Title.ShouldBe("CI test times");
            var page = record.Metadata.GetProperty("page");
            page.EnumerateObject().Select(property => property.Name).ShouldBe(["id", "entry"]);
            PageIds.IsValid(page.GetProperty("id").GetString()).ShouldBeTrue();
            page.GetProperty("entry").GetString().ShouldBe("times.html");
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task A_call_its_harness_names_no_id_for_is_kept_under_its_session_tool_and_arguments()
    {
        var folder = Directory.CreateTempSubdirectory("fleet-mcp-page-");
        try
        {
            var file = Path.Combine(folder.FullName, "times.html");
            await File.WriteAllTextAsync(file, "<!doctype html><title>CI</title><p>Times</p>");

            var result = await CallAsync("fleet_page_show", new { path = file, placement = "conversation", title = "CI test times" }, callId: null);

            result.GetProperty("isError").GetBoolean().ShouldBeFalse();
            var records = _factory!.Services.GetRequiredService<FleetToolCallRecords>();
            // The arguments as the harness reports them on the call's row, in its own order.
            var arguments = JsonSerializer.SerializeToElement(new { title = "CI test times", placement = "conversation", path = file });
            records.Take(SessionId, "fleet_page_show", JsonSerializer.SerializeToElement(new { path = file, placement = "tab", title = "CI test times" })).ShouldBeNull();
            var record = records.Take(SessionId, "fleet_page_show", arguments).ShouldNotBeNull();
            record.Title.ShouldBe("CI test times");
            PageIds.IsValid(record.Metadata.GetProperty("page").GetProperty("id").GetString()).ShouldBeTrue();
            records.Take(SessionId, "fleet_page_show", arguments).ShouldBeNull();
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task With_no_preference_set_a_page_that_waits_holds_the_call_until_the_user_sends_their_pick()
    {
        var page = (await ToolsAsync()).Single(tool => tool.GetProperty("name").GetString() == "fleet_page_show");
        page.GetProperty("inputSchema").GetProperty("properties").TryGetProperty("waitForChoice", out _).ShouldBeTrue();
        var folder = Directory.CreateTempSubdirectory("fleet-mcp-pick-");
        try
        {
            var file = Path.Combine(folder.FullName, "layouts.html");
            await File.WriteAllTextAsync(file, "<!doctype html><title>Layouts</title><button data-fleet-choice=\"b\">Layout B</button>");

            var call = CallAsync("fleet_page_show", new { path = file, placement = "tab", title = "Layouts", waitForChoice = true }, callId: "toolu_pick");
            var choices = _factory!.Services.GetRequiredService<PageChoices>();
            for (var tries = 0; choices.WaitingTitle(SessionId) is null && tries < 200; tries++)
                await Task.Delay(25);
            choices.WaitingTitle(SessionId).ShouldBe("Layouts");
            call.IsCompleted.ShouldBeFalse();

            choices.End(SessionId, "toolu_pick", PageChoiceAnswer.Picked("b", "Layout B")).ShouldBeTrue();
            var result = await call;

            result.GetProperty("isError").GetBoolean().ShouldBeFalse();
            var text = result.GetProperty("content").EnumerateArray().ShouldHaveSingleItem().GetProperty("text").GetString()!;
            text.ShouldStartWith("Showing \"Layouts\"");
            text.ShouldContain("\n\n{\"answered\":true,\"value\":\"b\",\"summary\":\"Layout B\"}");
            var record = _factory.Services.GetRequiredService<FleetToolCallRecords>().Take("toolu_pick").ShouldNotBeNull();
            record.Title.ShouldBe("Picked Layout B");
            record.Metadata.GetProperty("choice").GetProperty("summary").GetString().ShouldBe("Layout B");
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task A_harness_that_cuts_held_calls_is_not_offered_the_wait_and_is_told_why()
    {
        var folder = Directory.CreateTempSubdirectory("fleet-mcp-nowait-");
        try
        {
            var file = Path.Combine(folder.FullName, "layouts.html");
            await File.WriteAllTextAsync(file, "<!doctype html><title>Layouts</title>");

            var page = (await ToolsAsync(CutsCalls)).Single(tool => tool.GetProperty("name").GetString() == "fleet_page_show");
            var result = await ResultAsync(3, "tools/call", new
            {
                name = "fleet_page_show",
                arguments = new { path = file, placement = "tab", title = "Layouts", waitForChoice = true },
                _meta = new Dictionary<string, object> { ["test/callId"] = "toolu_nowait", ["test/cantWait"] = CutsCalls },
            });

            page.GetProperty("inputSchema").GetProperty("properties").TryGetProperty("waitForChoice", out _).ShouldBeFalse();
            result.GetProperty("content")[0].GetProperty("text").GetString()!.ShouldEndWith($"{CutsCalls} {PageBridge.DidNotWait}");
            _factory!.Services.GetRequiredService<PageChoices>().WaitingTitle(SessionId).ShouldBeNull();
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task A_tools_refusal_is_its_answer_for_the_model_to_read()
    {
        var result = await CallAsync("fleet_canvas_read", new { canvasId = "" });

        result.GetProperty("isError").GetBoolean().ShouldBeTrue();
        result.GetProperty("content")[0].GetProperty("text").GetString()!.ShouldContain("canvasId");
    }

    [Fact]
    public async Task A_tool_Fleet_doesnt_have_is_invalid_params()
    {
        var error = await ErrorAsync(5, "tools/call", new { name = "fleet_nothing", arguments = new { } });

        error.GetProperty("code").GetInt32().ShouldBe(-32602);
        error.GetProperty("message").GetString().ShouldBe("Unknown tool: fleet_nothing");
    }

    [Fact]
    public async Task A_tool_whose_switch_is_off_cant_be_called()
    {
        var error = await ErrorAsync(5, "tools/call", new { name = "fleet_memory_save", arguments = new { text = "x", list = "machine", kind = "learned", replaces = "" } });

        error.GetProperty("code").GetInt32().ShouldBe(-32602);
    }

    [Fact]
    public async Task A_subagents_call_cant_finish_a_step()
    {
        await SetPreferencesAsync(("Workflows", "true"));
        using (var scope = _factory!.Services.CreateScope())
        using (var connection = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnection())
            await connection.ExecuteAsync("UPDATE sessions SET workflow_run_id = 'run-1' WHERE id = @SessionId", new { SessionId });

        var result = await CallAsync("fleet_step_done", new { outcome = "ready", summary = "Done." }, callId: "toolu_sub", subagent: true);

        result.GetProperty("isError").GetBoolean().ShouldBeTrue();
        result.GetProperty("content")[0].GetProperty("text").GetString().ShouldBe(WeaveFleet.Application.Workflows.WorkflowStepBridge.NotAStepMessage);
    }

    // -----------------------------------------------------------------------

    [Fact]
    public async Task A_bearer_token_names_the_caller_on_a_plain_mcp_url_and_a_wrong_one_is_refused()
    {
        async Task<HttpStatusCode> PostBearerAsync(string token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", Encoding.UTF8, "application/json") };
            request.Headers.Authorization = new("Bearer", token);
            return (await _client!.SendAsync(request)).StatusCode;
        }

        (await PostBearerAsync(Token)).ShouldBe(HttpStatusCode.OK);
        (await PostBearerAsync("not-a-token")).ShouldBe(HttpStatusCode.NotFound);
    }

    private async Task<HttpResponseMessage> PostAsync(string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        return await _client!.PostAsync(Url, content);
    }

    private async Task<JsonElement> SendAsync(int id, string method, object parameters)
    {
        var response = await PostAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters }));
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("id").GetInt32().ShouldBe(id);
        return body;
    }

    private async Task<JsonElement> ResultAsync(int id, string method, object parameters)
        => (await SendAsync(id, method, parameters)).GetProperty("result");

    private async Task<JsonElement> ErrorAsync(int id, string method, object parameters)
        => (await SendAsync(id, method, parameters)).GetProperty("error");

    private const string CutsCalls = "This harness cuts a held call.";

    private async Task<List<JsonElement>> ToolsAsync(string? cantWait = null)
        => [.. (await ResultAsync(2, "tools/list", cantWait is null ? new { } : new { _meta = new Dictionary<string, object> { ["test/cantWait"] = cantWait } }))
            .GetProperty("tools").EnumerateArray()];

    /// <summary>
    /// A call as Claude Code makes it: the arguments, and its own id for the call in <c>_meta</c>. A null
    /// <paramref name="callId"/> is a call as GitHub Copilot makes it, which names no call.
    /// </summary>
    private Task<JsonElement> CallAsync(string name, object arguments, string? callId = "toolu_1", bool subagent = false)
        => ResultAsync(3, "tools/call", new
        {
            name,
            arguments,
            _meta = new Dictionary<string, object?> { ["test/callId"] = callId, ["test/subagent"] = subagent },
        });

    private async Task SetPreferencesAsync(params (string Key, string Value)[] preferences)
    {
        using var scope = _factory!.Services.CreateScope();
        using (scope.ServiceProvider.GetRequiredService<IBackgroundUserScope>().Begin(Owner))
        {
            var repository = scope.ServiceProvider.GetRequiredService<IUserPreferenceRepository>();
            foreach (var (key, value) in preferences)
                await repository.SetAsync(key, value);
        }
    }

    private static ApiWebApplicationFactory CreateFactory(bool simulateLocalhost)
        => new(
            authEnabled: false,
            tokenAuthEnabled: true,
            simulateLocalhostRequest: simulateLocalhost,
            host: "127.0.0.1",
            requireToken: true,
            configureTestServices: services =>
            {
                services.AddSingleton<ILocalTokenAuthService>(new StubLocalTokenAuthService());
                services.AddSingleton<IHarnessBridgeTokens>(new FakeBridgeTokens());
                services.AddSingleton<IHarnessMcpCalls>(new FakeMcpCalls());
                services.AddSingleton<IHarnessCanvasCallerResolver>(new FakeCallers());
                services.AddSingleton<IScreenshotter>(new FakeScreenshotter());
            });

    private static async Task SeedSessionAsync(ApiWebApplicationFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        using var connection = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        await connection.ExecuteAsync("""
            INSERT INTO workspaces (id, directory, display_name, created_at, user_id)
            VALUES ('ws-owner', '/ws-owner', 'Owner', '2026-09-01T00:00:00+00:00', 'owner-user');
            INSERT INTO instances (id, port, pid, directory, url, status, created_at, user_id)
            VALUES ('inst-owner', 0, NULL, '/ws-owner', '', 'running', '2026-09-01T00:00:00+00:00', 'owner-user');
            INSERT INTO sessions (
                id, workspace_id, instance_id, opencode_session_id, title, status, directory,
                lifecycle_status, retention_status, created_at, user_id)
            VALUES ('sess-owner', 'ws-owner', 'inst-owner', 'cc-1', 'Owner', 'active', '/ws-owner',
                    'running', 'active', '2026-09-01T10:00:00+00:00', 'owner-user');
            """);
    }

    private sealed class FakeBridgeTokens : IHarnessBridgeTokens
    {
        public bool IsKnown(string bridgeToken) => bridgeToken == Token;
    }

    /// <summary>
    /// A harness whose client names the call in <c>_meta["test/callId"]</c>, says when a subagent made it, and, in
    /// <c>_meta["test/cantWait"]</c>, why it cuts a held call.
    /// </summary>
    private sealed class FakeMcpCalls : IHarnessMcpCalls
    {
        public Task<HarnessMcpCall?> PlaceAsync(string bridgeToken, JsonElement meta, CancellationToken ct = default)
        {
            if (bridgeToken != Token)
                return Task.FromResult<HarnessMcpCall?>(null);
            var callId = meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty("test/callId", out var id) ? id.GetString() : null;
            var subagent = meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty("test/subagent", out var flag) && flag.GetBoolean();
            var cantWait = meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty("test/cantWait", out var why) ? why.GetString() : null;
            return Task.FromResult<HarnessMcpCall?>(new HarnessMcpCall(subagent ? "subagent" : HarnessSessionId, callId, cantWait));
        }
    }

    private sealed class FakeCallers : IHarnessCanvasCallerResolver
    {
        public Task<HarnessCanvasCaller?> ResolveAsync(string bridgeToken, string harnessSessionId, CancellationToken ct = default)
            => Task.FromResult(bridgeToken != Token
                ? null
                : harnessSessionId switch
                {
                    HarnessSessionId => new HarnessCanvasCaller(SessionId, Owner),
                    "subagent" => new HarnessCanvasCaller(SessionId, Owner, ViaParent: true),
                    _ => null,
                });
    }

    private sealed class FakeScreenshotter : IScreenshotter
    {
        public static readonly byte[] Png = [137, 80, 78, 71, 13, 10, 26, 10];

        public Task<ScreenshotOutcome> CaptureAsync(ScreenshotRequest request, CancellationToken ct = default)
            => Task.FromResult(ScreenshotOutcome.Ok(Png, request.Width, request.Height));
    }

    private sealed class StubLocalTokenAuthService : ILocalTokenAuthService
    {
        public string Token { get; } = "1234567890abcdef";

        public bool ValidateToken(string candidate) => string.Equals(candidate, Token, StringComparison.Ordinal);
    }
}
