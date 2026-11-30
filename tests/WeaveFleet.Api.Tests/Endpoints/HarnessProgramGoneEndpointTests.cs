using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using WeaveFleet.Api.Tests.Infrastructure;
using WeaveFleet.Application.Configuration;
using WeaveFleet.Application.Data;

namespace WeaveFleet.Api.Tests.Endpoints;

/// <summary>
/// A harness's program gone when Fleet starts it (removed after Fleet's availability check, or partway through an update):
/// sending a message says which harness Fleet couldn't start and where to reinstall it, not "An unexpected error occurred."
/// This is the real Claude Code adapter, with <c>claude</c> at a path that isn't there.
/// </summary>
public sealed class HarnessProgramGoneEndpointTests : IClassFixture<HarnessProgramGoneEndpointTests.Server>, IDisposable
{
    private const string UserId = "local-user";
    private const string SessionId = "session-claude-gone";

    private readonly HttpClient _client;

    public HarnessProgramGoneEndpointTests(Server server)
    {
        _client = server.Factory.CreateClient();
    }

    public void Dispose() => _client.Dispose();

    [Fact]
    public async Task A_message_to_a_claude_code_session_whose_claude_is_gone_says_fleet_could_not_start_claude_code()
    {
        var response = await _client.PostAsJsonAsync($"/api/sessions/{SessionId}/prompt", new { text = "Can you tidy up the changelog wording?" });

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict, body);
        using var json = JsonDocument.Parse(body);
        json.RootElement.GetProperty("error").GetString().ShouldBe(
            "Fleet couldn't start Claude Code: it isn't installed, or isn't where Fleet found it. "
            + "Reinstall it from Settings → Harnesses, then try again.");
    }

    public sealed class Server : IAsyncLifetime
    {
        private readonly string _folder = Path.Combine(Path.GetTempPath(), $"fleet-claude-gone-{Guid.NewGuid():N}");

        public ApiWebApplicationFactory Factory { get; } = new(authEnabled: false);

        public async Task InitializeAsync()
        {
            Directory.CreateDirectory(_folder);
            // Where claude was when Fleet found it; it isn't there now.
            Factory.Services.GetRequiredService<FleetOptions>().ClaudeCode.BinaryPath = Path.Combine(_folder, "bin", "claude");

            using var scope = Factory.Services.CreateScope();
            using var connection = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnection();
            const string createdAt = "2026-11-30T09:00:00.0000000Z";
            await connection.ExecuteAsync(
                "INSERT INTO workspaces (id, directory, source_directory, isolation_strategy, branch, created_at, cleaned_up_at, display_name, user_id) VALUES ('ws-1', @Directory, NULL, 'existing', NULL, @CreatedAt, NULL, 'Changelog', @UserId)",
                new { Directory = _folder, CreatedAt = createdAt, UserId });
            // Asleep: its last process is gone, so the message wakes it and Claude Code starts claude.
            await connection.ExecuteAsync(
                "INSERT INTO instances (id, port, pid, directory, url, status, created_at, stopped_at, user_id) VALUES ('inst-gone', 0, NULL, @Directory, '', 'stopped', @CreatedAt, @CreatedAt, @UserId)",
                new { Directory = _folder, CreatedAt = createdAt, UserId });
            await connection.ExecuteAsync(
                "INSERT INTO sessions (id, workspace_id, instance_id, project_id, opencode_session_id, title, status, directory, created_at, stopped_at, parent_session_id, activity_status, lifecycle_status, total_tokens, total_cost, harness_type, harness_resume_token, is_hidden, retention_status, archived_at, user_id) VALUES (@Id, 'ws-1', 'inst-gone', NULL, '', 'Changelog tidy', 'active', @Directory, @CreatedAt, NULL, NULL, 'idle', 'stopped', 0, 0, 'claude-code', NULL, 0, 'active', NULL, @UserId)",
                new { Id = SessionId, Directory = _folder, CreatedAt = createdAt, UserId });
        }

        public async Task DisposeAsync()
        {
            await Factory.DisposeAsync();
            try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
        }
    }
}
