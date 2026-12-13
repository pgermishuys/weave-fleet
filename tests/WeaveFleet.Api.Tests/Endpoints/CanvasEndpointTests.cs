using System.Data;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using WeaveFleet.Api.Tests.Infrastructure;
using WeaveFleet.Application.Data;
using WeaveFleet.Application.Events;

namespace WeaveFleet.Api.Tests.Endpoints;

/// <summary>
/// The user's canvas endpoints: list a session's open canvases and close one. Canvases are seeded
/// straight into the DB for the authenticated test user (sub=test-user) and for other-user.
/// </summary>
#pragma warning disable CA1001 // Type owns disposable fields — disposal handled by IAsyncLifetime.DisposeAsync
public sealed class CanvasEndpointTests : IClassFixture<CanvasEndpointTests.Server>, IAsyncLifetime
#pragma warning restore CA1001
{
    private const string ShopState = """{"url":"http://localhost:5173/","appId":"app_1"}""";
    private const string AdminState = """{"url":"http://localhost:3000/admin"}""";
    // A retired kind: a diagram saved before diagrams went away.
    private const string DiagramState = """{"direction":"LR","nodes":[{"id":"n1","label":"NuCode session"}],"edges":[]}""";

    private readonly ApiWebApplicationFactory _factory;
    private HttpClient? _client;
    private string? _csrfToken;

    public CanvasEndpointTests(Server server)
    {
        _factory = server.Factory;
    }

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true,
        });
        _csrfToken = await GetCsrfTokenAsync(_client);

        // The server is shared: put the canvases back as they were, as on a fresh one.
        using var scope = _factory.Services.CreateScope();
        using var connection = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnection();

        await connection.ExecuteAsync("DELETE FROM canvas_revisions; DELETE FROM canvases; DELETE FROM user_preferences WHERE key = 'CanvasKinds';");

        await InsertCanvasAsync(connection, "cv_diagram", "sess-diagram", "test-user", "diagram", "Session event flow", DiagramState, version: 2, createdAt: "2026-09-12T10:00:00.0000000Z");
        await InsertCanvasAsync(connection, "cv_shop", "sess-mine", "test-user", "browser", "Shop", ShopState, version: 2, createdAt: "2026-09-12T10:00:00.0000000Z");
        await InsertCanvasAsync(connection, "cv_admin", "sess-mine", "test-user", "browser", "Admin", AdminState, version: 1, createdAt: "2026-09-12T10:05:00.0000000Z");
        await InsertCanvasAsync(connection, "cv_closed", "sess-mine", "test-user", "browser", "Old tab", AdminState, version: 1, createdAt: "2026-09-12T09:00:00.0000000Z", closedAt: "2026-09-12T09:30:00.0000000Z");
        await InsertCanvasAsync(connection, "cv_mine_2", "sess-mine-2", "test-user", "browser", "Other session", AdminState, version: 1, createdAt: "2026-09-12T10:00:00.0000000Z");
        await InsertCanvasAsync(connection, "cv_other", "sess-other", "other-user", "browser", "Theirs", AdminState, version: 1, createdAt: "2026-09-12T10:00:00.0000000Z");
    }

    public Task DisposeAsync()
    {
        _client?.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task List_returns_the_open_canvases_oldest_first_with_their_full_state()
    {
        var response = await _client!.GetAsync("/api/sessions/sess-mine/canvases");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).ShouldBe(
            $$"""[{"canvasId":"cv_shop","kind":"browser","title":"Shop","version":2,"state":{{ShopState}}},{"canvasId":"cv_admin","kind":"browser","title":"Admin","version":1,"state":{{AdminState}}}]""");
    }

    [Fact]
    public async Task List_leaves_out_a_canvas_of_a_retired_kind_that_is_still_saved()
    {
        var response = await _client!.GetAsync("/api/sessions/sess-diagram/canvases");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).ShouldBe("[]");

        using var scope = _factory.Services.CreateScope();
        using var connection = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        (await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM canvases WHERE id = 'cv_diagram'")).ShouldBe(1);
    }

    [Fact]
    public async Task Focus_reopens_a_closed_canvas_and_returns_it()
    {
        var response = await FocusAsync("sess-mine", "cv_closed");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(JsonSerializerOptions.Web);
        body.GetProperty("canvasId").GetString().ShouldBe("cv_closed");
        (await ListCanvasIdsAsync("sess-mine")).ShouldBe(["cv_closed", "cv_shop", "cv_admin"]);
    }

    [Fact]
    public async Task Focus_returns_not_found_for_an_unknown_canvas_or_another_users_session()
    {
        (await FocusAsync("sess-mine", "cv_missing")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await FocusAsync("sess-mine", "cv_mine_2")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await FocusAsync("sess-other", "cv_other")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task List_returns_an_empty_array_for_a_session_without_canvases()
    {
        await CloseAsync("sess-mine-2", "cv_mine_2");

        var response = await _client!.GetAsync("/api/sessions/sess-mine-2/canvases");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).ShouldBe("[]");
    }

    [Fact]
    public async Task Close_removes_the_canvas_from_the_list_and_sends_canvas_closed()
    {
        var broadcaster = _factory.Services.GetRequiredService<IEventBroadcaster>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var events = broadcaster.SubscribeAsync(["session:sess-mine"], "test-user", cts.Token).GetAsyncEnumerator(cts.Token);
        // The subscription registers when the enumerator first runs, so start it before the request.
        var next = events.MoveNextAsync().AsTask();

        var response = await CloseAsync("sess-mine", "cv_shop");

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await next).ShouldBeTrue();
        events.Current.Type.ShouldBe("canvas.closed");
        events.Current.Payload.GetRawText().ShouldBe("""{"sessionId":"sess-mine","canvasId":"cv_shop"}""");

        var canvases = await ListCanvasIdsAsync("sess-mine");
        canvases.ShouldBe(["cv_admin"]);
    }

    [Fact]
    public async Task Close_is_idempotent()
    {
        (await CloseAsync("sess-mine", "cv_closed")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await CloseAsync("sess-mine", "cv_closed")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Close_returns_not_found_for_an_unknown_canvas_or_one_from_another_session()
    {
        (await CloseAsync("sess-mine", "cv_missing")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await CloseAsync("sess-mine", "cv_mine_2")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        (await ListCanvasIdsAsync("sess-mine-2")).ShouldBe(["cv_mine_2"]);
    }

    [Fact]
    public async Task Another_users_session_and_canvases_return_not_found()
    {
        (await _client!.GetAsync("/api/sessions/sess-other/canvases")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _client!.GetAsync("/api/sessions/sess-missing/canvases")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await CloseAsync("sess-other", "cv_other")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        using var scope = _factory.Services.CreateScope();
        using var connection = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        var closedAt = await connection.ExecuteScalarAsync<string?>("SELECT closed_at FROM canvases WHERE id = 'cv_other'");
        closedAt.ShouldBeNull();
    }

    // ── Declared kinds (Labs → Canvas kinds) ───────────────────────────────────

    private const string PlanState = """{"title":"Ship it","steps":[{"text":"Write","done":false},{"text":"Test","done":false}]}""";
    private const string TickFirst = """[{"op":"replace","path":"/steps/0/done","value":true}]""";

    private async Task SeedPlanAsync()
    {
        using var scope = _factory.Services.CreateScope();
        using var connection = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        await InsertCanvasAsync(connection, "cv_plan", "sess-mine", "test-user", "plan", "Ship it", PlanState, version: 3, createdAt: "2026-09-12T10:10:00.0000000Z");
    }

    private async Task TurnOnAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, "/api/preferences/CanvasKinds") { Content = JsonContent.Create(new { value = "true" }) };
        request.Headers.Add("X-CSRF-Token", _csrfToken);
        (await _client!.SendAsync(request)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    private async Task<HttpResponseMessage> PatchStateAsync(string canvasId, string patch, int ifVersion)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/api/sessions/sess-mine/canvases/{canvasId}/state")
        {
            Content = new StringContent($$"""{"patch":{{patch}},"ifVersion":{{ifVersion}}}""", System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-CSRF-Token", _csrfToken);
        return await _client!.SendAsync(request);
    }

    [Fact]
    public async Task With_Canvas_kinds_off_the_kind_list_is_empty_and_a_user_write_is_not_found()
    {
        await SeedPlanAsync();

        (await _client!.GetStringAsync("/api/canvas-kinds")).ShouldBe("[]");
        (await PatchStateAsync("cv_plan", TickFirst, 3)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    private async Task<HttpResponseMessage> ActAsync(string canvasId, string action)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/sessions/sess-mine/canvases/{canvasId}/actions/{action}");
        request.Headers.Add("X-CSRF-Token", _csrfToken);
        return await _client!.SendAsync(request);
    }

    [Fact]
    public async Task The_declared_actions_are_served_with_Canvas_kinds_off_because_the_app_strip_draws_them()
    {
        var kinds = await _client!.GetFromJsonAsync<JsonElement>("/api/canvas-actions", JsonSerializerOptions.Web);

        var browser = kinds.EnumerateArray().Single(kind => kind.GetProperty("kind").GetString() == "browser");
        browser.GetProperty("actions").EnumerateArray()
            .Select(action => $"{action.GetProperty("name").GetString()}:{action.GetProperty("title").GetString()}:{action.GetProperty("when").GetString()}:{action.GetProperty("toggle").GetBoolean()}")
            .ShouldBe(["start:Start:notLive:False", "restart:Restart:live:False", "stop:Stop:live:False", "output:Output:always:True"]);
        kinds.EnumerateArray().Select(kind => kind.GetProperty("kind").GetString()).ShouldNotContain("page");
    }

    [Fact]
    public async Task A_click_on_an_action_the_canvas_does_not_have_now_is_refused_with_words()
    {
        // The Admin tab shows no app Fleet runs, so it has no actions.
        var response = await ActAsync("cv_admin", "restart");

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadAsStringAsync()).ShouldContain("can't restart now");
        (await ActAsync("cv_nope", "restart")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_kind_list_has_each_declared_kind_with_Canvas_kinds_on()
    {
        await TurnOnAsync();

        var kinds = await _client!.GetFromJsonAsync<JsonElement>("/api/canvas-kinds", JsonSerializerOptions.Web);

        kinds.GetArrayLength().ShouldBe(1);
        kinds[0].GetProperty("id").GetString().ShouldBe("plan");
        kinds[0].GetProperty("title").GetString().ShouldBe("Plan");
        kinds[0].GetProperty("icon").GetString().ShouldBe("list-checks");
    }

    [Fact]
    public async Task A_user_write_at_the_current_version_saves_the_next_version_and_sends_canvas_updated()
    {
        await TurnOnAsync();
        await SeedPlanAsync();
        var broadcaster = _factory.Services.GetRequiredService<IEventBroadcaster>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var events = broadcaster.SubscribeAsync(["session:sess-mine"], "test-user", cts.Token).GetAsyncEnumerator(cts.Token);
        var next = events.MoveNextAsync().AsTask();

        var response = await PatchStateAsync("cv_plan", TickFirst, 3);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(JsonSerializerOptions.Web);
        body.GetProperty("version").GetInt32().ShouldBe(4);
        body.GetProperty("state").GetProperty("steps")[0].GetProperty("done").GetBoolean().ShouldBeTrue();
        (await next).ShouldBeTrue();
        events.Current.Type.ShouldBe("canvas.updated");
        events.Current.Payload.GetProperty("actor").GetString().ShouldBe("user");
        events.Current.Payload.GetProperty("version").GetInt32().ShouldBe(4);
    }

    [Fact]
    public async Task A_stale_user_write_is_a_409_with_the_current_state_and_changes_nothing()
    {
        await TurnOnAsync();
        await SeedPlanAsync();

        var response = await PatchStateAsync("cv_plan", TickFirst, 2);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(JsonSerializerOptions.Web);
        body.GetProperty("version").GetInt32().ShouldBe(3);
        body.GetProperty("state").GetProperty("steps")[0].GetProperty("done").GetBoolean().ShouldBeFalse();
        body.GetProperty("error").GetString()!.ShouldContain("version 3, not 2");
    }

    [Fact]
    public async Task A_user_patch_that_breaks_the_state_is_unprocessable_and_changes_nothing()
    {
        await TurnOnAsync();
        await SeedPlanAsync();

        var response = await PatchStateAsync("cv_plan", """[{"op":"replace","path":"/steps/0/done","value":"yes"}]""", 3);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await _client!.GetFromJsonAsync<JsonElement>("/api/sessions/sess-mine/canvases", JsonSerializerOptions.Web))
            .EnumerateArray().Single(c => c.GetProperty("canvasId").GetString() == "cv_plan").GetProperty("version").GetInt32().ShouldBe(3);
    }

    [Fact]
    public async Task A_user_write_to_another_users_session_is_not_found()
    {
        await TurnOnAsync();

        using var request = new HttpRequestMessage(HttpMethod.Patch, "/api/sessions/sess-other/canvases/cv_other/state")
        {
            Content = new StringContent($$"""{"patch":{{TickFirst}},"ifVersion":1}""", System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-CSRF-Token", _csrfToken);

        (await _client!.SendAsync(request)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    public sealed class Server : IAsyncLifetime
    {
        public ApiWebApplicationFactory Factory { get; } = new(authEnabled: true, useTestAuthentication: true);

        public async Task InitializeAsync()
        {
            using var scope = Factory.Services.CreateScope();
            using var connection = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnection();

            await connection.ExecuteAsync("""
                INSERT INTO workspaces (id, directory, display_name, created_at, user_id)
                VALUES ('ws-mine', '/ws-mine', 'Mine', '2026-09-01T00:00:00+00:00', 'test-user'),
                       ('ws-other', '/ws-other', 'Other', '2026-09-01T00:00:00+00:00', 'other-user');
                INSERT INTO instances (id, port, pid, directory, url, status, created_at, user_id)
                VALUES ('inst-mine', 0, NULL, '/ws-mine', '', 'stopped', '2026-09-01T00:00:00+00:00', 'test-user'),
                       ('inst-other', 0, NULL, '/ws-other', '', 'stopped', '2026-09-01T00:00:00+00:00', 'other-user');
                INSERT INTO sessions (
                    id, workspace_id, instance_id, opencode_session_id, title, status, directory,
                    lifecycle_status, retention_status, created_at, user_id)
                VALUES ('sess-mine', 'ws-mine', 'inst-mine', 'oc-mine', 'Mine', 'stopped', '/ws-mine',
                        'stopped', 'active', '2026-09-01T10:00:00+00:00', 'test-user'),
                       ('sess-mine-2', 'ws-mine', 'inst-mine', 'oc-mine-2', 'Mine too', 'stopped', '/ws-mine',
                        'stopped', 'active', '2026-09-01T11:00:00+00:00', 'test-user'),
                       ('sess-diagram', 'ws-mine', 'inst-mine', 'oc-diagram', 'Has a diagram', 'stopped', '/ws-mine',
                        'stopped', 'active', '2026-09-01T11:30:00+00:00', 'test-user'),
                       ('sess-other', 'ws-other', 'inst-other', 'oc-other', 'Other', 'stopped', '/ws-other',
                        'stopped', 'active', '2026-09-01T12:00:00+00:00', 'other-user');
                """);
        }

        public async Task DisposeAsync() => await Factory.DisposeAsync();
    }

    private async Task<HttpResponseMessage> CloseAsync(string sessionId, string canvasId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/sessions/{sessionId}/canvases/{canvasId}");
        request.Headers.Add("X-CSRF-Token", _csrfToken);
        return await _client!.SendAsync(request);
    }

    private async Task<HttpResponseMessage> FocusAsync(string sessionId, string canvasId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/sessions/{sessionId}/canvases/{canvasId}/focus");
        request.Headers.Add("X-CSRF-Token", _csrfToken);
        return await _client!.SendAsync(request);
    }

    private async Task<string[]> ListCanvasIdsAsync(string sessionId)
    {
        var response = await _client!.GetAsync($"/api/sessions/{sessionId}/canvases");
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var canvases = await response.Content.ReadFromJsonAsync<JsonElement[]>(JsonSerializerOptions.Web);
        return canvases.ShouldNotBeNull().Select(canvas => canvas.GetProperty("canvasId").GetString()!).ToArray();
    }

    private static Task<int> InsertCanvasAsync(
        IDbConnection connection,
        string id,
        string sessionId,
        string userId,
        string kind,
        string title,
        string stateJson,
        int version,
        string createdAt,
        string? closedAt = null)
        => connection.ExecuteAsync(
            """
            INSERT INTO canvases (id, session_id, user_id, kind, title, state_json, version, agent_seen_version, created_at, updated_at, closed_at)
            VALUES (@Id, @SessionId, @UserId, @Kind, @Title, @StateJson, @Version, @Version, @CreatedAt, @CreatedAt, @ClosedAt)
            """,
            new
            {
                Id = id,
                SessionId = sessionId,
                UserId = userId,
                Kind = kind,
                Title = title,
                StateJson = stateJson,
                Version = version,
                CreatedAt = createdAt,
                ClosedAt = closedAt,
            });

    private static async Task<string> GetCsrfTokenAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/user/me");
        response.EnsureSuccessStatusCode();

        var csrfToken = response.Headers.TryGetValues("Set-Cookie", out var setCookies)
            ? ExtractCookieValue(setCookies, ".WeaveFleet.CSRF")
            : null;

        csrfToken.ShouldNotBeNull();
        return csrfToken;
    }

    private static string? ExtractCookieValue(IEnumerable<string> setCookies, string cookieName)
    {
        foreach (var header in setCookies)
        {
            if (!header.StartsWith(cookieName + "=", StringComparison.Ordinal))
                continue;

            var endIndex = header.IndexOf(';', StringComparison.Ordinal);
            return endIndex >= 0
                ? header.Substring(cookieName.Length + 1, endIndex - cookieName.Length - 1)
                : header[(cookieName.Length + 1)..];
        }

        return null;
    }
}
