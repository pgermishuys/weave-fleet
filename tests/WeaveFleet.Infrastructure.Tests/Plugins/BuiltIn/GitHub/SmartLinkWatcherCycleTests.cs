using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using WeaveFleet.Application.GitHub;
using WeaveFleet.Application.Workspaces;
using WeaveFleet.Domain.Entities;
using WeaveFleet.Domain.Repositories;
using WeaveFleet.Infrastructure.GitHub;
using WeaveFleet.Infrastructure.Plugins.BuiltIn.GitHub;
using WeaveFleet.Testing.Fakes;
using WeaveFleet.Testing.Fakes.Repositories;
using WeaveFleet.Testing.Fixtures;

namespace WeaveFleet.Infrastructure.Tests.Plugins.BuiltIn.GitHub;

public enum GraphQlLimit
{
    None,
    ErrorsInOk,
    Forbidden,
}

/// <summary>How many requests a watcher cycle sends to GitHub.</summary>
public sealed class SmartLinkWatcherCycleTests : IDisposable
{
    private const string UserId = "test-user";
    private const string BranchX = "/repos/acme/rocket/pulls?head=acme%3Afeature%2Fx&state=all&per_page=5";
    private const string BranchY = "/repos/acme/rocket/pulls?head=acme%3Afeature%2Fy&state=all&per_page=5";
    private const string BranchRelease = "/repos/acme/rocket/pulls?head=acme%3Arelease&state=all&per_page=5";
    private const string PullRequest7 = "/repos/acme/rocket/pulls/7";
    private const string CheckRuns = "/repos/acme/rocket/commits/abc123/check-runs?per_page=100";
    private const string CommitStatus = "/repos/acme/rocket/commits/abc123/status?per_page=100";

    private readonly RealGitRepository _git = new();
    private readonly StubClock _clock = new(DateTimeOffset.Parse("2026-09-14T09:00:00Z", CultureInfo.InvariantCulture));
    private readonly FakeGitHub _gitHub = new();
    private readonly InMemorySmartLinkRepository _links = new();
    private readonly FakeEventBroadcaster _broadcaster = new();
    private readonly SmartLinkDetector _detector;
    private readonly SmartLinkWatcherService _watcher;

    public SmartLinkWatcherCycleTests()
    {
        _git.Git("remote", "add", "origin", "https://github.com/acme/rocket.git");
        _detector = new SmartLinkDetector(_clock);

        var httpClientFactory = new TestHttpClientFactory(_gitHub);
        var credentials = new InMemoryUserCredentialRepository();
        credentials.Seed(new UserCredential
        {
            Id = "cred-1",
            UserId = UserId,
            Namespace = "github",
            Kind = "oauth-access-token",
            Label = "GitHub",
            EncryptedValue = "ENC:token",
            DisplayHint = "...oken",
            CreatedAt = "2026-01-01T00:00:00Z",
            UpdatedAt = "2026-01-01T00:00:00Z",
        });

        var services = new ServiceCollection();
        services.AddSingleton<ISmartLinkRepository>(_links);
        services.AddSingleton(new GitHubService(httpClientFactory, new FakePluginStateStore(), credentials, new FakeCredentialProtector()));
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        _watcher = new SmartLinkWatcherService(
            scopeFactory,
            new GitHubApiProxy(httpClientFactory),
            _detector,
            _broadcaster,
            new RepositoryService(scopeFactory, NullLogger<RepositoryService>.Instance),
            NullLogger<SmartLinkWatcherService>.Instance,
            _clock);
    }

    public void Dispose()
    {
        _watcher.Dispose();
        _git.Dispose();
    }

    [Fact]
    public async Task Sessions_on_one_branch_and_links_to_one_pull_request_share_each_request()
    {
        OnBranch("s1", "feature/x");
        OnBranch("s2", "feature/x");
        OnBranch("s3", "feature/y");
        _links.Seed(Link("s4", 7));

        await _watcher.RunCycleAsync(CancellationToken.None);

        _gitHub.Count(BranchX).ShouldBe(1);
        _gitHub.Count(BranchY).ShouldBe(1);
        _gitHub.Count(PullRequest7).ShouldBe(1);
        _gitHub.Count(CheckRuns).ShouldBe(1);
        _gitHub.Count("/graphql").ShouldBe(1);
        _links.All.Where(l => l.ResourceId == "acme/rocket#7").Select(l => (l.SessionId, l.EnrichmentStatus))
            .ShouldBe([("s4", "resolved"), ("s1", "resolved"), ("s2", "resolved")], ignoreOrder: true);
    }

    [Fact]
    public async Task After_startup_branches_are_looked_up_only_for_busy_sessions()
    {
        OnBranch("s1", "feature/x");
        OnBranch("s3", "feature/y");

        await _watcher.RunCycleAsync(CancellationToken.None);
        _clock.Now = _clock.Now.AddMinutes(3);
        _detector.Observe("s1", UserId, "session.status", null);
        await _watcher.RunCycleAsync(CancellationToken.None);

        _gitHub.Count(BranchX).ShouldBe(2);
        _gitHub.Count(BranchY).ShouldBe(1);
    }

    [Fact]
    public async Task A_link_on_a_quiet_session_waits_for_the_longer_interval()
    {
        var link = Link("s1", 7);
        link.EnrichmentStatus = SmartLinkEnrichmentStatuses.Resolved;
        link.LastCheckedAt = _clock.Now.AddMinutes(-1).UtcDateTime.ToString("O");
        _links.Seed(link);

        await _watcher.RunCycleAsync(CancellationToken.None);
        _gitHub.Count(PullRequest7).ShouldBe(0);

        _detector.Observe("s1", UserId, "session.status", null);
        await _watcher.RunCycleAsync(CancellationToken.None);
        _gitHub.Count(PullRequest7).ShouldBe(1);
    }

    [Fact]
    public async Task A_refused_token_backs_off_instead_of_retrying_every_cycle()
    {
        _gitHub.Unauthorized = true;
        _links.Seed(Link("s1", 7));

        await _watcher.RunCycleAsync(CancellationToken.None);
        _clock.Now = _clock.Now.AddSeconds(10);
        await _watcher.RunCycleAsync(CancellationToken.None);

        _gitHub.Count(PullRequest7).ShouldBe(1);
        _links.All.Single().EnrichmentStatus.ShouldBe(SmartLinkEnrichmentStatuses.NotConnected);
    }

    [Theory]
    [InlineData(GraphQlLimit.ErrorsInOk)]
    [InlineData(GraphQlLimit.Forbidden)]
    public async Task A_spent_graphql_quota_backs_off_until_it_resets(GraphQlLimit limit)
    {
        _gitHub.GraphQl = limit;
        _gitHub.GraphQlResetAt = _clock.Now.AddMinutes(30);
        OnBranch("s1", "feature/x");

        await _watcher.RunCycleAsync(CancellationToken.None);
        _clock.Now = _clock.Now.AddMinutes(3);
        _detector.Observe("s1", UserId, "session.status", null);
        await _watcher.RunCycleAsync(CancellationToken.None);

        _gitHub.Count("/graphql").ShouldBe(1);
        _gitHub.Count(PullRequest7).ShouldBeGreaterThan(1); // The REST lookups carry on.

        _clock.Now = _clock.Now.AddMinutes(40);
        _gitHub.GraphQl = GraphQlLimit.None;
        _detector.Observe("s1", UserId, "session.status", null);
        await _watcher.RunCycleAsync(CancellationToken.None);

        _gitHub.Count("/graphql").ShouldBe(2);
    }

    [Fact]
    public async Task A_manual_refresh_that_finds_nothing_new_still_reports_the_check()
    {
        _links.Seed(Link("s1", 7));
        await _watcher.RunCycleAsync(CancellationToken.None);
        var link = _links.All.Single();
        var broadcasts = _broadcaster.Broadcasts.Count;

        // What the Refresh button does: clear last_checked_at so the link is due now.
        _clock.Now = _clock.Now.AddHours(15);
        link.LastCheckedAt = null;
        await _watcher.RunCycleAsync(CancellationToken.None);

        link.LastCheckedAt.ShouldNotBeNull();
        _broadcaster.Broadcasts.Count.ShouldBe(broadcasts + 1);
    }

    [Fact]
    public async Task An_automatic_check_that_finds_nothing_new_still_reports_the_check()
    {
        _links.Seed(Link("s1", 7));
        await _watcher.RunCycleAsync(CancellationToken.None);
        var link = _links.All.Single();
        var firstCheck = link.LastCheckedAt;
        var broadcasts = _broadcaster.Broadcasts.Count;

        _detector.Observe("s1", UserId, "session.status", null);
        _clock.Now = _clock.Now.AddMinutes(1);
        await _watcher.RunCycleAsync(CancellationToken.None);

        link.LastCheckedAt.ShouldNotBe(firstCheck);
        _broadcaster.Broadcasts.Count.ShouldBe(broadcasts + 1);
    }

    [Fact]
    public async Task A_new_session_on_a_reused_branch_name_does_not_get_a_pull_request_that_closed_before_it_started()
    {
        // The clock is 2026-09-14; the session started then. Pull request 3 merged in August, 7 opened after the session began.
        _links.BranchTargets.Add(new SmartLinkBranchTarget("s1", UserId, "release", _git.Path, null, "2026-09-14T08:30:00.0000000Z"));

        await _watcher.RunCycleAsync(CancellationToken.None);

        _links.All.Where(l => l.SessionId == "s1").Select(l => l.ResourceId).ShouldBe(["acme/rocket#7"]);
    }

    [Fact]
    public async Task A_fork_pull_request_checked_out_with_gh_is_found_by_the_pull_ref_the_branch_tracks()
    {
        // `gh pr checkout 9` for a fork whose branch maintainers can't edit: the local branch tracks refs/pull/9/head of
        // the base repository, so no pull request has head acme:fix-typo and the branch-name lookup finds none.
        _git.Git("config", "branch.fix-typo.remote", "origin");
        _git.Git("config", "branch.fix-typo.merge", "refs/pull/9/head");
        OnBranch("s1", "fix-typo");

        await _watcher.RunCycleAsync(CancellationToken.None);

        _links.All.Where(l => l.SessionId == "s1").Select(l => l.ResourceId).ShouldBe(["acme/rocket#9"]);
    }

    [Fact]
    public async Task A_pull_request_whose_only_failing_check_is_a_legacy_commit_status_reads_as_failing()
    {
        _gitHub.Statuses = [new JsonObject { ["context"] = "ci/external", ["state"] = "failure", ["target_url"] = "https://ci.example.test/1" }];
        _links.Seed(Link("s1", 7));

        await _watcher.RunCycleAsync(CancellationToken.None);

        CiStatusOf(_links.All.Single()).ShouldBe("failure");
    }

    [Fact]
    public async Task A_check_run_past_the_first_thirty_still_counts()
    {
        // 35 passing runs except #31; GitHub sends 30 a page unless per_page=100 is asked for.
        _gitHub.CheckRunCount = 35;
        _gitHub.FailingCheckRun = 31;
        _links.Seed(Link("s1", 7));

        await _watcher.RunCycleAsync(CancellationToken.None);

        CiStatusOf(_links.All.Single()).ShouldBe("failure");
    }

    private static string? CiStatusOf(SmartLink link)
        => JsonNode.Parse(link.MetadataJson!)!["ci"]!["ciStatus"]!.GetValue<string>();

    private void OnBranch(string sessionId, string branch)
        => _links.BranchTargets.Add(new SmartLinkBranchTarget(sessionId, UserId, branch, _git.Path, null));

    private static SmartLink Link(string sessionId, int number) => new()
    {
        Id = Guid.NewGuid().ToString(),
        SessionId = sessionId,
        Url = $"https://github.com/acme/rocket/pull/{number}",
        ProviderId = "github",
        ResourceType = GitHubLinkReference.PullRequest,
        ResourceId = $"acme/rocket#{number}",
        Title = $"acme/rocket#{number}",
        UserId = UserId,
        Relationship = SmartLinkRelationships.Pinned,
    };

    private sealed class StubClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class TestHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    /// <summary>
    /// Answers as GitHub would for one open pull request, #7 from feature/x, and counts requests by path
    /// and query.
    /// </summary>
    private sealed class FakeGitHub : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, int> _counts = new(StringComparer.Ordinal);

        public bool Unauthorized { get; set; }

        public GraphQlLimit GraphQl { get; set; }

        public JsonObject[] Statuses { get; set; } = [];

        public int CheckRunCount { get; set; }

        public int FailingCheckRun { get; set; }

        public DateTimeOffset GraphQlResetAt { get; set; }

        public int Count(string pathAndQuery) => _counts.GetValueOrDefault(pathAndQuery);

        private JsonObject CheckRunsBody(string pathAndQuery)
        {
            var runs = new JsonArray();
            var page = pathAndQuery.Contains("per_page=100", StringComparison.Ordinal) ? 100 : 30;
            for (var i = 1; i <= Math.Min(CheckRunCount, page); i++)
            {
                runs.Add((JsonNode)new JsonObject
                {
                    ["id"] = i,
                    ["name"] = $"job {i}",
                    ["status"] = "completed",
                    ["conclusion"] = i == FailingCheckRun ? "failure" : "success",
                    ["html_url"] = "https://github.com",
                });
            }

            return new JsonObject { ["total_count"] = CheckRunCount, ["check_runs"] = runs };
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var pathAndQuery = request.RequestUri!.PathAndQuery;
            _counts.AddOrUpdate(pathAndQuery, 1, (_, count) => count + 1);

            if (Unauthorized)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));

            if (pathAndQuery == "/graphql" && GraphQl != GraphQlLimit.None)
            {
                var limited = new HttpResponseMessage(GraphQl == GraphQlLimit.Forbidden ? HttpStatusCode.Forbidden : HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        GraphQl == GraphQlLimit.Forbidden
                            ? "{\"message\":\"API rate limit exceeded\"}"
                            : "{\"errors\":[{\"type\":\"RATE_LIMITED\",\"message\":\"API rate limit exceeded\"}]}",
                        Encoding.UTF8,
                        "application/json"),
                };
                limited.Headers.Add("x-ratelimit-remaining", "0");
                limited.Headers.Add("x-ratelimit-reset", GraphQlResetAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
                return Task.FromResult(limited);
            }

            JsonNode body = pathAndQuery switch
            {
                BranchRelease => new JsonArray
                {
                    new JsonObject { ["number"] = 3, ["state"] = "closed", ["closed_at"] = "2026-08-02T10:00:00Z", ["merged_at"] = "2026-08-02T10:00:00Z" },
                    new JsonObject { ["number"] = 7, ["state"] = "open", ["closed_at"] = null },
                },
                BranchX => new JsonArray { new JsonObject { ["number"] = 7 } },
                PullRequest7 => new JsonObject
                {
                    ["number"] = 7,
                    ["title"] = "Ship it",
                    ["state"] = "open",
                    ["merged"] = false,
                    ["draft"] = false,
                    ["html_url"] = "https://github.com/acme/rocket/pull/7",
                    ["head"] = new JsonObject { ["sha"] = "abc123", ["ref"] = "feature/x" },
                    ["base"] = new JsonObject { ["ref"] = "main" },
                },
                CheckRuns => CheckRunsBody(pathAndQuery),
                CommitStatus => new JsonObject { ["state"] = "failure", ["statuses"] = new JsonArray(Statuses.Select(x => (JsonNode)x.DeepClone()).ToArray()) },
                "/graphql" => new JsonObject
                {
                    ["data"] = new JsonObject
                    {
                        ["repository"] = new JsonObject
                        {
                            ["pullRequest"] = new JsonObject { ["reviewThreads"] = new JsonObject { ["nodes"] = new JsonArray() } },
                        },
                    },
                },
                _ => new JsonArray(),
            };

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            });
        }
    }
}
