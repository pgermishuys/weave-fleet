using System.ComponentModel;
using System.Data;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using WeaveFleet.Api.Tests.Infrastructure;
using WeaveFleet.Application.Data;
using WeaveFleet.Application.Sessions;
using WeaveFleet.Domain.Harnesses;

namespace WeaveFleet.Api.Tests.Endpoints;

public sealed class SessionCommandEndpointTests : IClassFixture<SessionCommandEndpointTests.Server>, IAsyncLifetime, IDisposable
{
    private const string _userId = "local-user";
    private readonly string _sessionId = $"session-cmd-{Guid.NewGuid():N}";
    private readonly string _instanceId = $"instance-cmd-{Guid.NewGuid():N}";

    private readonly ApiWebApplicationFactory _factory;
    private HttpClient? _client;
    private SlowFakeHarnessSession? _slowSession;

    public SessionCommandEndpointTests(Server server)
    {
        _factory = server.Factory;
    }

    public async Task InitializeAsync()
    {
        _slowSession = new SlowFakeHarnessSession(_instanceId);

        _client = _factory.CreateClient();

        // Register the slow session in the InstanceTracker
        var tracker = _factory.Services.GetRequiredService<InstanceTracker>();
        tracker.Register(_instanceId, _slowSession);

        // Seed DB with instance and session
        using var scope = _factory.Services.CreateScope();
        var connectionFactory = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>();
        using var connection = connectionFactory.CreateConnection();

        var createdAt = "2026-01-01T00:00:00.0000000Z";
        await InsertWorkspaceAsync(connection, $"ws-{_sessionId}", "/tmp/cmd-test", createdAt);
        await InsertInstanceAsync(connection, _instanceId, "/tmp/cmd-test", createdAt);
        await InsertSessionAsync(connection, _sessionId, _instanceId, "/tmp/cmd-test", createdAt);
    }

    public Task DisposeAsync()
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _client?.Dispose();
    }

    [Fact]
    public async Task Command_answers_once_the_harness_has_it()
    {
        var response = await _client!.PostAsJsonAsync(
            $"/api/sessions/{_sessionId}/command",
            new { command = "start-work" });

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        // Answered only once the harness had it: a refusal before then reaches the composer (below).
        _slowSession!.Taken.ShouldBeTrue();
        _slowSession.SendCommandCalls.Count.ShouldBe(1);
    }

    public static TheoryData<string, int, string> Refusals => new()
    {
        { "not-installed", 409, "Fleet couldn't start" },
        { "timeout", 500, "didn't answer in time" },
        { "busy", 500, "still working" },
        { "invalid", 500, "No such command." },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task A_command_the_harness_refused_says_why_as_a_prompt_does(string refusal, int status, string says)
    {
        _slowSession!.Refusal = refusal switch
        {
            "not-installed" => new Win32Exception(2, "No such file or directory"),
            "timeout" => new TimeoutException("The harness didn't answer."),
            "busy" => new HarnessBusyException("The agent is still working on the last message."),
            _ => new InvalidOperationException("No such command."),
        };

        var response = await _client!.PostAsJsonAsync(
            $"/api/sessions/{_sessionId}/command",
            new { command = "review" });

        ((int)response.StatusCode).ShouldBe(status);
        (await response.Content.ReadAsStringAsync()).ShouldContain(says);
    }

    [Fact]
    public async Task A_command_the_harness_has_but_did_not_answer_for_is_accepted()
    {
        // It may still run: an error would put "/review" back in the box, and sending it again would run it twice.
        _slowSession!.Refusal = new PromptUnconfirmedException("No answer yet.", new TimeoutException());

        var response = await _client!.PostAsJsonAsync(
            $"/api/sessions/{_sessionId}/command",
            new { command = "review" });

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task Command_accepts_namespaced_command_with_colon()
    {
        var response = await _client!.PostAsJsonAsync(
            $"/api/sessions/{_sessionId}/command",
            new { command = "weave:start" });

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        await WaitForDispatchAsync();

        _slowSession!.SendCommandCalls.Count.ShouldBe(1);
        _slowSession.SendCommandCalls[0].Command.ShouldBe("weave:start");
    }

    [Fact]
    public async Task Command_passes_cancellation_token_none_to_orchestrator()
    {
        var response = await _client!.PostAsJsonAsync(
            $"/api/sessions/{_sessionId}/command",
            new { command = "start-work" });

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        // Wait for the fire-and-forget task to execute
        await WaitForDispatchAsync();

        _slowSession!.SendCommandCalls.Count.ShouldBe(1);
        // The cancellation token passed should not be cancelled even after the HTTP response completes
        _slowSession.LastCancellationToken.IsCancellationRequested.ShouldBeFalse();
    }

    private async Task WaitForDispatchAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (_slowSession!.SendCommandCalls.Count == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
    }

    public sealed class Server : IAsyncLifetime
    {
        public ApiWebApplicationFactory Factory { get; } = new(authEnabled: false);

        // Warm the command route, so the first test doesn't pay for the server's start-up.
        public async Task InitializeAsync()
        {
            using var client = Factory.CreateClient();
            await client.PostAsJsonAsync("/api/sessions/warm-up/command", new { command = "warm-up" });
        }

        public async Task DisposeAsync() => await Factory.DisposeAsync();
    }

    private static Task<int> InsertWorkspaceAsync(IDbConnection connection, string id, string directory, string createdAt) =>
        connection.ExecuteAsync(
            "INSERT INTO workspaces (id, directory, source_directory, isolation_strategy, branch, created_at, cleaned_up_at, display_name, user_id) VALUES (@Id, @Directory, @SourceDirectory, @IsolationStrategy, @Branch, @CreatedAt, @CleanedUpAt, @DisplayName, @UserId)",
            new
            {
                Id = id,
                Directory = directory,
                SourceDirectory = (string?)null,
                IsolationStrategy = "existing",
                Branch = (string?)null,
                CreatedAt = createdAt,
                CleanedUpAt = (string?)null,
                DisplayName = id,
                UserId = _userId
            });

    private static Task<int> InsertInstanceAsync(IDbConnection connection, string id, string directory, string createdAt) =>
        connection.ExecuteAsync(
            "INSERT INTO instances (id, port, pid, directory, url, status, created_at, stopped_at, user_id) VALUES (@Id, @Port, @Pid, @Directory, @Url, @Status, @CreatedAt, @StoppedAt, @UserId)",
            new
            {
                Id = id,
                Port = 0,
                Pid = (int?)null,
                Directory = directory,
                Url = string.Empty,
                Status = "running",
                CreatedAt = createdAt,
                StoppedAt = (string?)null,
                UserId = _userId
            });

    private static Task<int> InsertSessionAsync(IDbConnection connection, string id, string instanceId, string directory, string createdAt) =>
        connection.ExecuteAsync(
            "INSERT INTO sessions (id, workspace_id, instance_id, project_id, opencode_session_id, title, status, directory, created_at, stopped_at, parent_session_id, activity_status, lifecycle_status, total_tokens, total_cost, harness_type, harness_resume_token, is_hidden, retention_status, archived_at, user_id) VALUES (@Id, @WorkspaceId, @InstanceId, @ProjectId, @OpencodeSessionId, @Title, @Status, @Directory, @CreatedAt, @StoppedAt, @ParentSessionId, @ActivityStatus, @LifecycleStatus, @TotalTokens, @TotalCost, @HarnessType, @HarnessResumeToken, @IsHidden, @RetentionStatus, @ArchivedAt, @UserId)",
            new
            {
                Id = id,
                WorkspaceId = $"ws-{id}",
                InstanceId = instanceId,
                ProjectId = (string?)null,
                OpencodeSessionId = $"opencode-{id}",
                Title = id,
                Status = "active",
                Directory = directory,
                CreatedAt = createdAt,
                StoppedAt = (string?)null,
                ParentSessionId = (string?)null,
                ActivityStatus = "idle",
                LifecycleStatus = "running",
                TotalTokens = 0,
                TotalCost = 0d,
                HarnessType = "opencode",
                HarnessResumeToken = (string?)null,
                IsHidden = false,
                RetentionStatus = "active",
                ArchivedAt = (string?)null,
                UserId = _userId
            });

    /// <summary>
    /// A fake harness session that takes a moment to take a command, or refuses it with <see cref="Refusal"/>.
    /// </summary>
    private sealed class SlowFakeHarnessSession(string instanceId) : IHarnessSession
    {
        public string InstanceId { get; } = instanceId;
        public int? ProcessId => null;
        public string? ResumeToken => null;
        public string HarnessType => "opencode";
        public HarnessSessionStatus Status => HarnessSessionStatus.Running;

        public List<CommandOptions> SendCommandCalls { get; } = [];
        public CancellationToken LastCancellationToken { get; private set; }
        public Exception? Refusal { get; set; }
        public bool Taken { get; private set; }

        public async Task<string?> SendCommandAsync(CommandOptions options, CancellationToken ct)
        {
            SendCommandCalls.Add(options);
            LastCancellationToken = ct;
            await Task.Delay(TimeSpan.FromMilliseconds(300), CancellationToken.None);
            if (Refusal is not null)
                throw Refusal;
            Taken = true;
            return options.MessageId;
        }

        public Task SendPromptAsync(string text, PromptOptions? options, CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task DeleteAsync(CancellationToken ct) => Task.CompletedTask;
        public Task AbortAsync(CancellationToken ct) => Task.CompletedTask;
        public Task AnswerQuestionAsync(string requestId, IReadOnlyList<IReadOnlyList<string>> answers, CancellationToken ct) => Task.CompletedTask;
        public Task RejectQuestionAsync(string requestId, CancellationToken ct) => Task.CompletedTask;
        public Task<MessagePage> GetMessagesAsync(MessageQuery? query, CancellationToken ct) => Task.FromResult(new MessagePage([], false));
        public Task<HealthCheckResult> CheckHealthAsync(CancellationToken ct) => Task.FromResult(new HealthCheckResult(true, null));
        public Task<string?> AskOffTheRecordAsync(string prompt, CancellationToken ct) => Task.FromResult<string?>(null);

        public Task<string?> GetActivityStatusAsync(CancellationToken ct) => Task.FromResult<string?>("idle");
        public Task WaitForEventSubscriptionAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<AgentInfo>> GetAgentsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AgentInfo>>([]);
        public Task<IReadOnlyList<CommandInfo>> GetCommandsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<CommandInfo>>([]);
        public Task<IReadOnlyList<ProviderInfo>> GetProvidersAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderInfo>>([]);

        public async IAsyncEnumerable<HarnessEvent> SubscribeAsync([EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
