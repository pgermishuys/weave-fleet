using System.Text.Json.Nodes;
using WeaveFleet.Infrastructure.Plugins.BuiltIn.GitHub;

namespace WeaveFleet.Infrastructure.Tests.Plugins.BuiltIn.GitHub;

public sealed class SmartLinkWatcherCiTests
{
    [Fact]
    public void build_ci_status_response_returns_none_when_no_check_runs()
    {
        var result = GitHubEndpointMappings.BuildCiStatusResponse("abc123", null);

        result.HeadSha.ShouldBe("abc123");
        result.CiStatus.ShouldBe("none");
        result.CheckRuns.ShouldBeEmpty();
    }

    [Fact]
    public void build_ci_status_response_returns_success_when_all_pass()
    {
        var checkRuns = BuildCheckRunsNode(
            ("build", "completed", "success"),
            ("tests", "completed", "success"));

        var result = GitHubEndpointMappings.BuildCiStatusResponse("abc123", checkRuns);

        result.CiStatus.ShouldBe("success");
        result.CheckRuns.Count.ShouldBe(2);
    }

    [Fact]
    public void build_ci_status_response_returns_failure_when_any_fails()
    {
        var checkRuns = BuildCheckRunsNode(
            ("build", "completed", "success"),
            ("tests", "completed", "failure"));

        var result = GitHubEndpointMappings.BuildCiStatusResponse("abc123", checkRuns);

        result.CiStatus.ShouldBe("failure");
    }

    [Fact]
    public void build_ci_status_response_returns_pending_when_in_progress()
    {
        var checkRuns = BuildCheckRunsNode(
            ("build", "in_progress", null),
            ("tests", "completed", "success"));

        var result = GitHubEndpointMappings.BuildCiStatusResponse("abc123", checkRuns);

        result.CiStatus.ShouldBe("pending");
    }

    [Fact]
    public void build_ci_status_response_failure_takes_priority_over_pending()
    {
        var checkRuns = BuildCheckRunsNode(
            ("build", "completed", "failure"),
            ("tests", "in_progress", null));

        var result = GitHubEndpointMappings.BuildCiStatusResponse("abc123", checkRuns);

        // Failure takes priority
        result.CiStatus.ShouldBe("failure");
    }

    [Fact]
    public void build_ci_status_response_maps_check_run_fields_correctly()
    {
        var checkRunsNode = new JsonObject
        {
            ["check_runs"] = new JsonArray
            {
                new JsonObject
                {
                    ["id"] = JsonValue.Create(12345L),
                    ["name"] = JsonValue.Create("build"),
                    ["status"] = JsonValue.Create("completed"),
                    ["conclusion"] = JsonValue.Create("failure"),
                    ["html_url"] = JsonValue.Create("https://github.com/actions/run/1"),
                    ["app"] = new JsonObject { ["slug"] = JsonValue.Create("github-actions") },
                    ["started_at"] = JsonValue.Create("2024-01-01T00:00:00Z"),
                    ["completed_at"] = JsonValue.Create("2024-01-01T00:05:00Z"),
                },
            },
        };

        var result = GitHubEndpointMappings.BuildCiStatusResponse("sha1", checkRunsNode);

        var cr = result.CheckRuns[0];
        cr.Id.ShouldBe(12345L);
        cr.Name.ShouldBe("build");
        cr.Status.ShouldBe("completed");
        cr.Conclusion.ShouldBe("failure");
        cr.HtmlUrl.ShouldBe("https://github.com/actions/run/1");
        cr.WorkflowName.ShouldBe("github-actions");
        cr.StartedAt.ShouldBe("2024-01-01T00:00:00Z");
        cr.CompletedAt.ShouldBe("2024-01-01T00:05:00Z");
    }

    [Fact]
    public void A_failing_commit_status_fails_the_aggregate_even_when_every_check_run_passes()
    {
        var statuses = new JsonObject { ["statuses"] = new JsonArray { new JsonObject { ["context"] = "ci/external", ["state"] = "error" } } };

        var result = GitHubEndpointMappings.BuildCiStatusResponse("abc123", BuildCheckRunsNode(("build", "completed", "success")), statuses);

        result.CiStatus.ShouldBe("failure");
        result.CheckRuns.Select(c => c.Name).ShouldBe(["build", "ci/external"]);
    }

    [Fact]
    public void A_pending_commit_status_makes_the_aggregate_pending_and_a_passing_one_counts_as_success()
    {
        JsonObject Statuses(string state) => new() { ["statuses"] = new JsonArray { new JsonObject { ["context"] = "ci/external", ["state"] = state } } };

        GitHubEndpointMappings.BuildCiStatusResponse("abc123", null, Statuses("pending")).CiStatus.ShouldBe("pending");
        GitHubEndpointMappings.BuildCiStatusResponse("abc123", null, Statuses("success")).CiStatus.ShouldBe("success");
    }

    private static JsonObject BuildCheckRunsNode(params (string name, string status, string? conclusion)[] runs)
    {
        var arr = new JsonArray();
        foreach (var (name, status, conclusion) in runs)
        {
            var obj = new JsonObject
            {
                ["id"] = JsonValue.Create(1L),
                ["name"] = JsonValue.Create(name),
                ["status"] = JsonValue.Create(status),
                ["html_url"] = JsonValue.Create("https://github.com"),
            };
            if (conclusion is not null)
                obj["conclusion"] = JsonValue.Create(conclusion);
            arr.Add((JsonNode)obj);
        }
        return new JsonObject { ["check_runs"] = arr };
    }

    [Fact]
    public void get_ci_failures_returns_empty_when_no_failures_key()
    {
        var metadata = new JsonObject();
        var result = SmartLinkWatcherService.GetCiFailures(metadata);
        result.ShouldBeEmpty();
    }

    [Fact]
    public void set_and_get_ci_failures_round_trips_correctly()
    {
        var metadata = new JsonObject();
        var failures = new List<SmartLinkWatcherService.CiFailure>
        {
            new("abc123", "build", 42, "failure", "https://github.com/actions/run/1", "error: build failed", "2024-01-01T00:00:00Z"),
            new("abc123", "tests", 43, "timed_out", "https://github.com/actions/run/2", null, "2024-01-01T00:01:00Z"),
        };

        SmartLinkWatcherService.SetCiFailures(metadata, failures);
        var result = SmartLinkWatcherService.GetCiFailures(metadata);

        result.Count.ShouldBe(2);

        result[0].Sha.ShouldBe("abc123");
        result[0].CheckRunName.ShouldBe("build");
        result[0].CheckRunId.ShouldBe(42);
        result[0].Conclusion.ShouldBe("failure");
        result[0].HtmlUrl.ShouldBe("https://github.com/actions/run/1");
        result[0].LogContent.ShouldBe("error: build failed");
        result[0].DetectedAt.ShouldBe("2024-01-01T00:00:00Z");

        result[1].CheckRunName.ShouldBe("tests");
        result[1].LogContent.ShouldBeNull();
    }

    [Fact]
    public void dedup_filters_already_stored_failures_by_sha_and_name()
    {
        var metadata = new JsonObject();
        var existing = new List<SmartLinkWatcherService.CiFailure>
        {
            new("sha1", "build", 10, "failure", "https://github.com", null, "2024-01-01T00:00:00Z"),
        };
        SmartLinkWatcherService.SetCiFailures(metadata, existing);

        var stored = SmartLinkWatcherService.GetCiFailures(metadata);

        // Same sha + name → should be filtered out
        var candidates = new List<(string Sha, string Name)>
        {
            ("sha1", "build"),  // already stored
            ("sha1", "tests"),  // new — different name
            ("sha2", "build"),  // new — different sha
        };

        var newFailures = candidates
            .Where(c => !stored.Any(f =>
                string.Equals(f.Sha, c.Sha, StringComparison.Ordinal) &&
                string.Equals(f.CheckRunName, c.Name, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        newFailures.Count.ShouldBe(2);
        newFailures.ShouldContain(c => c.Sha == "sha1" && c.Name == "tests");
        newFailures.ShouldContain(c => c.Sha == "sha2" && c.Name == "build");
    }
}
