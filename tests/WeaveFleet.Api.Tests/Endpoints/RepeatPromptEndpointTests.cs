using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using WeaveFleet.Api.Tests.Infrastructure;
using WeaveFleet.Application.Data;

namespace WeaveFleet.Api.Tests.Endpoints;

/// <summary>The repeat-prompt hint's API, against the messages table of a real server.</summary>
public sealed class RepeatPromptEndpointTests : IClassFixture<RepeatPromptEndpointTests.Server>
{
    private const string Review = "Review my changes for bugs, then run the tests and fix what fails";
    private readonly HttpClient _client;

    public RepeatPromptEndpointTests(Server server) => _client = server.Factory.CreateClient();

    [Fact]
    public async Task Check_says_nothing_until_a_prompt_has_been_sent_in_three_sessions_on_two_days_then_mute_stops_it()
    {
        (await CheckAsync("rp-2", "Explain how the session list is sorted and why it was built that way")).ValueKind
            .ShouldBe(JsonValueKind.Null);

        var match = await CheckAsync("rp-3", Review);
        match.GetProperty("sessions").GetInt32().ShouldBe(2);
        match.GetProperty("since").GetString().ShouldBe("2026-11-28");
        match.GetProperty("text").GetString().ShouldBe(Review);
        match.GetProperty("variables").GetArrayLength().ShouldBe(0);

        (await _client.PostAsJsonAsync("/api/prompts/repeats/mute", new { text = Review })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await CheckAsync("rp-3", Review)).ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task Check_needs_a_session_id()
    {
        var response = await _client.PostAsJsonAsync("/api/prompts/repeats/check", new { sessionId = "", text = Review });
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    private async Task<JsonElement> CheckAsync(string sessionId, string text)
    {
        var response = await _client.PostAsJsonAsync("/api/prompts/repeats/check", new { sessionId, text });
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("match");
    }

    public sealed class Server : IAsyncLifetime
    {
        public ApiWebApplicationFactory Factory { get; } = new(authEnabled: false);

        public async Task InitializeAsync()
        {
            using var scope = Factory.Services.CreateScope();
            using var connection = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnection();
            await connection.ExecuteAsync("""
                INSERT INTO workspaces (id, directory, display_name, created_at, user_id)
                VALUES ('rp-ws', '/ws', 'Work', '2026-11-01T00:00:00+00:00', 'local-user');
                INSERT INTO instances (id, port, pid, directory, url, status, created_at, user_id)
                VALUES ('rp-inst', 0, NULL, '/ws', '', 'running', '2026-11-01T00:00:00+00:00', 'local-user');
                INSERT INTO sessions (id, workspace_id, instance_id, opencode_session_id, title, status, directory,
                                      lifecycle_status, retention_status, created_at, user_id)
                VALUES ('rp-1', 'rp-ws', 'rp-inst', 'oc-1', 'One', 'active', '/ws', 'running', 'active', '2026-11-28T10:00:00+00:00', 'local-user'),
                       ('rp-2', 'rp-ws', 'rp-inst', 'oc-2', 'Two', 'active', '/ws', 'running', 'active', '2026-12-02T10:00:00+00:00', 'local-user'),
                       ('rp-3', 'rp-ws', 'rp-inst', 'oc-3', 'Three', 'active', '/ws', 'running', 'active', '2026-12-07T10:00:00+00:00', 'local-user');
                INSERT INTO messages (id, session_id, role, parts_json, timestamp, created_at)
                VALUES ('m1', 'rp-1', 'user', '[{"type":"text","text":"Review my changes for bugs, then run the tests and fix what fails"}]',
                        '2026-11-28T12:00:00+00:00', '2026-11-28T12:00:00+00:00'),
                       ('m2', 'rp-2', 'user', '[{"type":"text","text":"review my changes for bugs then run the tests and fix what fails."}]',
                        '2026-12-02T12:00:00+00:00', '2026-12-02T12:00:00+00:00');
                """);
        }

        public async Task DisposeAsync() => await Factory.DisposeAsync();
    }
}
