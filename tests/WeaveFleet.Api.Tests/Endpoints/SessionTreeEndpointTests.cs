using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using WeaveFleet.Api.Tests.Infrastructure;
using WeaveFleet.Application.Data;
using WeaveFleet.Application.Sessions;
using WeaveFleet.Domain.Harnesses;

namespace WeaveFleet.Api.Tests.Endpoints;

/// <summary>
/// The sidebar's session tree (<c>GET /api/sessions/tree</c>, <c>/tree/search</c>) and the project list's counts. In
/// project Weave: Root1 (last active 12:00) started Kid, which started Grand (working now); Root1 also started Quiet;
/// Root2 (11:00) and Root3 (10:06) stand alone; Sub is Root1's subagent's hidden session. Elsewhere is in project Other
/// though Root1 started it, and Loose has no project.
/// </summary>
#pragma warning disable CA1001 // Type owns disposable fields — disposal handled by IAsyncLifetime.DisposeAsync
public sealed class SessionTreeEndpointTests : IClassFixture<SessionTreeEndpointTests.Server>, IAsyncLifetime
#pragma warning restore CA1001
{
    private const string Owner = "local-user";

    private readonly ApiWebApplicationFactory _factory;
    private HttpClient? _client;

    public SessionTreeEndpointTests(Server server)
    {
        _factory = server.Factory;
    }

    public Task InitializeAsync()
    {
        _client = _factory.CreateClient();
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        _client?.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task A_projects_roots_come_newest_activity_first_with_their_counts_and_whats_live_below_them()
    {
        var body = await GetJsonAsync("/api/sessions/tree?projectId=proj-1");

        body.GetProperty("nextBefore").ValueKind.ShouldBe(JsonValueKind.Null);
        var items = body.GetProperty("items").EnumerateArray().ToList();
        items.Select(Id).ShouldBe(["root1", "root2", "root3", "kid", "grand"]);

        var root1 = items[0];
        root1.GetProperty("childCount").GetInt32().ShouldBe(2);
        root1.GetProperty("descendantCount").GetInt32().ShouldBe(3);
        root1.GetProperty("liveCount").GetInt32().ShouldBe(1);
        root1.GetProperty("waitingCount").GetInt32().ShouldBe(0);
        root1.GetProperty("treeActivityAt").GetString().ShouldBe("2026-10-01T12:00:00.000Z");
        root1.GetProperty("treeParentId").ValueKind.ShouldBe(JsonValueKind.Null);
        // The list's row, as GET /api/sessions has it.
        root1.GetProperty("session").GetProperty("title").GetString().ShouldBe("Root1");
        root1.GetProperty("projectName").GetString().ShouldBe("Weave");
        root1.TryGetProperty("sessionStatus", out _).ShouldBeTrue();
        root1.TryGetProperty("capabilities", out _).ShouldBeTrue();

        items[3].GetProperty("treeParentId").GetString().ShouldBe("root1");
        items[4].GetProperty("treeParentId").GetString().ShouldBe("kid");
        items[4].GetProperty("activityStatus").GetString().ShouldBe("busy");
    }

    [Fact]
    public async Task Roots_page_on_with_the_cursor()
    {
        var first = await GetJsonAsync("/api/sessions/tree?projectId=proj-1&limit=2");
        first.GetProperty("items").EnumerateArray().Where(IsRoot).Select(Id).ShouldBe(["root1", "root2"]);
        var before = first.GetProperty("nextBefore").GetString().ShouldNotBeNull();

        var second = await GetJsonAsync($"/api/sessions/tree?projectId=proj-1&limit=2&before={Uri.EscapeDataString(before)}");
        second.GetProperty("items").EnumerateArray().Select(Id).ShouldBe(["root3"]);
        second.GetProperty("nextBefore").ValueKind.ShouldBe(JsonValueKind.Null);

        (await _client!.GetAsync("/api/sessions/tree?projectId=proj-1&before=nope")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_sessions_children_are_all_of_them_and_never_its_subagents()
    {
        var body = await GetJsonAsync("/api/sessions/tree?parentId=root1");

        body.GetProperty("items").EnumerateArray().Select(Id).ShouldBe(["quiet", "kid"]);
        body.GetProperty("items").EnumerateArray().ShouldAllBe(item => item.GetProperty("treeParentId").GetString() == "root1");
    }

    [Fact]
    public async Task Rows_by_id_come_in_the_order_asked_and_leave_out_what_isnt_in_the_tree()
    {
        var body = await GetJsonAsync("/api/sessions/tree?ids=grand,sub,nope,root2");

        var items = body.GetProperty("items").EnumerateArray().ToList();
        items.Select(Id).ShouldBe(["grand", "root2"]);
        items[0].GetProperty("treeParentId").GetString().ShouldBe("kid");
        body.GetProperty("nextBefore").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task A_session_started_from_another_project_and_one_without_a_project_are_roots_where_they_are()
    {
        (await GetJsonAsync("/api/sessions/tree?projectId=proj-2")).GetProperty("items").EnumerateArray().Select(Id)
            .ShouldBe(["elsewhere"]);
        (await GetJsonAsync("/api/sessions/tree?projectId=__scratch__")).GetProperty("items").EnumerateArray().Select(Id)
            .ShouldBe(["loose"]);
    }

    [Fact]
    public async Task Search_finds_titles_across_projects()
    {
        var body = await GetJsonAsync("/api/sessions/tree/search?q=ROOT");

        body.GetProperty("items").EnumerateArray().Select(Id).ShouldBe(["root1", "root2", "root3"]);
    }

    [Fact]
    public async Task Asking_for_nothing_in_particular_is_a_bad_request()
    {
        (await _client!.GetAsync("/api/sessions/tree")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Each_project_carries_its_tree_counts()
    {
        var projects = (await GetJsonAsync("/api/projects")).EnumerateArray()
            .ToDictionary(p => p.GetProperty("id").GetString()!);

        var weave = projects["proj-1"];
        weave.GetProperty("sessionCount").GetInt32().ShouldBe(7);
        weave.GetProperty("rootCount").GetInt32().ShouldBe(3);
        weave.GetProperty("liveCount").GetInt32().ShouldBe(1);
        weave.GetProperty("waitingCount").GetInt32().ShouldBe(0);
        weave.GetProperty("lastActivityAt").GetString().ShouldBe("2026-10-01T12:00:00.000Z");
        projects["proj-2"].GetProperty("rootCount").GetInt32().ShouldBe(1);
    }

    private static bool IsRoot(JsonElement item) => item.GetProperty("treeParentId").ValueKind == JsonValueKind.Null;

    private static string Id(JsonElement item) => item.GetProperty("session").GetProperty("id").GetString()!;

    private async Task<JsonElement> GetJsonAsync(string path)
    {
        var response = await _client!.GetAsync(path);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    public sealed class Server : IAsyncLifetime
    {
        public ApiWebApplicationFactory Factory { get; } = new(authEnabled: false, simulateLocalhostRequest: true);

        public async Task InitializeAsync()
        {
            using var scope = Factory.Services.CreateScope();
            using var connection = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnection();
            await connection.ExecuteAsync($"""
                INSERT INTO projects (id, name, type, position, created_at, updated_at, user_id)
                VALUES ('proj-1', 'Weave', 'user', 1, '2026-10-01', '2026-10-01', '{Owner}'),
                       ('proj-2', 'Other', 'user', 2, '2026-10-01', '2026-10-01', '{Owner}');
                INSERT INTO workspaces (id, directory, display_name, created_at, user_id)
                VALUES ('ws-1', '/ws', 'Work', '2026-10-01T00:00:00+00:00', '{Owner}');
                INSERT INTO instances (id, port, pid, directory, url, status, created_at, user_id)
                VALUES ('inst-1', 0, NULL, '/ws', '', 'stopped', '2026-10-01T00:00:00+00:00', '{Owner}');
                INSERT INTO sessions (
                    id, workspace_id, instance_id, opencode_session_id, title, status, directory, harness_type,
                    lifecycle_status, retention_status, created_at, user_id, parent_session_id, project_id,
                    spawned_by_session_id, spawn_kind, last_activity_at)
                VALUES ('root1', 'ws-1', 'inst-1', 'ses_r1', 'Root1', 'idle', '/ws', 'opencode', 'running', 'active',
                        '2026-10-01T10:00:00.0000000Z', '{Owner}', NULL, 'proj-1', NULL, NULL, '2026-10-01T12:00:00.000Z'),
                       ('kid', 'ws-1', 'inst-1', 'ses_k', 'Kid', 'idle', '/ws', 'opencode', 'running', 'active',
                        '2026-10-01T10:01:00.0000000Z', '{Owner}', NULL, 'proj-1', 'root1', 'api', NULL),
                       ('grand', 'ws-1', 'inst-1', 'ses_g', 'Grand', 'active', '/ws', 'opencode', 'running', 'active',
                        '2026-10-01T10:02:00.0000000Z', '{Owner}', NULL, 'proj-1', 'kid', 'api', NULL),
                       ('quiet', 'ws-1', 'inst-1', 'ses_q', 'Quiet', 'idle', '/ws', 'opencode', 'running', 'active',
                        '2026-10-01T10:03:00.0000000Z', '{Owner}', NULL, 'proj-1', 'root1', 'api', NULL),
                       ('root2', 'ws-1', 'inst-1', 'ses_r2', 'Root2', 'idle', '/ws', 'opencode', 'running', 'active',
                        '2026-10-01T10:05:00.0000000Z', '{Owner}', NULL, 'proj-1', NULL, NULL, '2026-10-01T11:00:00.000Z'),
                       ('root3', 'ws-1', 'inst-1', 'ses_r3', 'Root3', 'idle', '/ws', 'opencode', 'running', 'active',
                        '2026-10-01T10:06:00.0000000Z', '{Owner}', NULL, 'proj-1', NULL, NULL, NULL),
                       ('sub', 'ws-1', 'inst-1', 'ses_sub', 'Root sub', 'idle', '/ws', 'opencode', 'running', 'active',
                        '2026-10-01T10:07:00.0000000Z', '{Owner}', 'root1', 'proj-1', NULL, NULL, NULL),
                       ('elsewhere', 'ws-1', 'inst-1', 'ses_e', 'Elsewhere', 'idle', '/ws', 'opencode', 'running', 'active',
                        '2026-10-01T10:08:00.0000000Z', '{Owner}', NULL, 'proj-2', 'root1', 'api', NULL),
                       ('loose', 'ws-1', 'inst-1', 'ses_l', 'Loose', 'idle', '/ws', 'opencode', 'running', 'active',
                        '2026-10-01T10:09:00.0000000Z', '{Owner}', NULL, NULL, NULL, NULL, NULL);
                """);

            Factory.Services.GetRequiredService<SessionActivityTracker>().Update("grand", ActivityStatuses.Busy, Owner);
        }

        public async Task DisposeAsync() => await Factory.DisposeAsync();
    }
}
