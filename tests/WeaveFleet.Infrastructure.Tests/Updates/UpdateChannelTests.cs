using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using WeaveFleet.Application.Configuration;
using WeaveFleet.Application.Updates;
using WeaveFleet.Infrastructure.Updates;

namespace WeaveFleet.Infrastructure.Tests.Updates;

/// <summary>The update check on the Stable and Dev channels, against a fake feed.</summary>
public sealed class UpdateChannelTests : IDisposable
{
    private static readonly string Rid = UpdateCheckService.GetRuntimeIdentifier();
    private static readonly string Ext = Rid.StartsWith("win", StringComparison.Ordinal) ? "zip" : "tar.gz";

    private readonly string _root = Directory.CreateTempSubdirectory("fleet-channel-").FullName;
    private readonly Feed _feed = new();
    private readonly UpdateRuleStore _rules;
    private readonly UpdateStateHolder _state = new();
    private readonly List<UpdateState> _seen = [];

    public UpdateChannelTests()
    {
        _rules = new UpdateRuleStore(Path.Combine(_root, "fleet.update.json"));
        _state.StateChanged += _seen.Add;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string Archive(string version, string? rid = null) => $"fleet-v{version}-{rid ?? Rid}.{(rid is null ? Ext : rid.StartsWith("win", StringComparison.Ordinal) ? "zip" : "tar.gz")}";

    private async Task<UpdateState?> CheckAsync(string? channel)
    {
        if (channel is not null)
            _rules.SetChannel(channel);
        var options = new FleetOptions
        {
            DatabasePath = Path.Combine(_root, "fleet.db"),
            Update = new UpdateOptions { ReleasesBaseUrl = "http://feed.test" },
        };
        var factory = new Factory(_feed);
        var download = new UpdateDownloadService(factory, _state, NullLogger<UpdateDownloadService>.Instance);
        using var notes = new ReleaseNotesStore(factory, options, NullLogger<ReleaseNotesStore>.Instance, rules: _rules);
        using var check = new UpdateCheckService(factory, options, _state, download, notes, NullLogger<UpdateCheckService>.Instance, rules: _rules);
        // The version this build reports is whatever the test host stamps; the feed's versions sit well above it.
        await check.CheckForUpdateAsync(CancellationToken.None);
        return _seen.FirstOrDefault(s => s.Status == UpdateStatus.Available);
    }

    [Fact]
    public async Task A_stable_fleet_never_reads_or_takes_the_dev_release_even_when_it_is_in_the_list()
    {
        _feed.Stable = [Release("v99.0.0", prerelease: false)];
        _feed.Dev = DevRelease(Archive("99.0.1-dev.5"));
        // A stray prerelease named dev in the list is filtered like any prerelease.
        _feed.Stable.Add(Release("dev", prerelease: true, assets: [Archive("99.0.1-dev.5")]));

        var found = await CheckAsync(null);

        found!.LatestVersion.ShouldBe("99.0.0");
        found.DownloadUrl.ShouldBe($"http://feed.test/download/v99.0.0/{Archive("99.0.0")}");
        _feed.Requested.ShouldNotContain(p => p.Contains("tags/dev"));
    }

    [Fact]
    public async Task A_dev_fleet_takes_the_dev_build_when_it_is_newer_than_the_latest_stable_release()
    {
        _feed.Stable = [Release("v99.0.0")];
        _feed.Dev = DevRelease(Archive("99.0.1-dev.52"));

        var found = await CheckAsync("dev");

        found!.LatestVersion.ShouldBe("99.0.1-dev.52");
        found.AssetName.ShouldBe(Archive("99.0.1-dev.52"));
        found.DownloadUrl.ShouldBe($"http://feed.test/download/dev/{Archive("99.0.1-dev.52")}");
    }

    [Fact]
    public async Task A_dev_fleet_takes_a_stable_release_that_came_after_its_dev_builds()
    {
        _feed.Stable = [Release("v99.0.1")];
        _feed.Dev = DevRelease(Archive("99.0.1-dev.52"));

        var found = await CheckAsync("dev");

        found!.LatestVersion.ShouldBe("99.0.1");
        found.DownloadUrl.ShouldBe($"http://feed.test/download/v99.0.1/{Archive("99.0.1")}");
    }

    [Fact]
    public async Task While_a_build_runs_and_the_release_holds_two_versions_the_highest_for_this_platform_wins()
    {
        _feed.Stable = [Release("v99.0.0")];
        _feed.Dev = DevRelease(Archive("99.0.1-dev.9"), Archive("99.0.1-dev.10"), Archive("99.0.1-dev.99", Rid == "osx-arm64" ? "win-x64" : "osx-arm64"));

        var found = await CheckAsync("dev");

        found!.LatestVersion.ShouldBe("99.0.1-dev.10", "dev.10 is newer than dev.9 by number, and another platform's file is none of its business");
    }

    [Fact]
    public async Task A_dev_fleet_stays_on_stable_when_there_is_no_dev_release_or_none_for_its_platform()
    {
        _feed.Stable = [Release("v99.0.0")];

        (await CheckAsync("dev"))!.LatestVersion.ShouldBe("99.0.0", "no dev release");

        _seen.Clear();
        _feed.Dev = DevRelease(Archive("99.0.1-dev.3", Rid == "osx-arm64" ? "win-x64" : "osx-arm64"));
        (await CheckAsync("dev"))!.LatestVersion.ShouldBe("99.0.0", "no archive for this platform");
    }

    [Fact]
    public async Task A_dev_build_that_failed_to_start_here_is_not_fetched_again_but_a_newer_one_is()
    {
        _feed.Stable = [Release("v99.0.0")];
        _feed.Dev = DevRelease(Archive("99.0.1-dev.7"));
        Directory.CreateDirectory(Path.Combine(_root, "install"));
        File.WriteAllText(Path.Combine(_root, "install", "update-failed.json"), """{"from":"99.0.0","to":"99.0.1-dev.7","reason":"didn't start","at":"2026-12-14T08:00:00Z"}""");
        var files = new UpdateFiles(Path.Combine(_root, "install"));
        var options = new FleetOptions { DatabasePath = Path.Combine(_root, "fleet.db"), Update = new UpdateOptions { ReleasesBaseUrl = "http://feed.test", Channel = "dev" } };
        var factory = new Factory(_feed);
        var download = new UpdateDownloadService(factory, _state, NullLogger<UpdateDownloadService>.Instance);
        using var notes = new ReleaseNotesStore(factory, options, NullLogger<ReleaseNotesStore>.Instance, rules: _rules);
        using var check = new UpdateCheckService(factory, options, _state, download, notes, NullLogger<UpdateCheckService>.Instance, files, _rules);

        await check.CheckForUpdateAsync(CancellationToken.None);
        _state.State.AssetName.ShouldBeNull("nothing to download for the failed version");
        _state.State.LatestVersion.ShouldBe("99.0.1-dev.7");

        _feed.Dev = DevRelease(Archive("99.0.1-dev.8"));
        await check.CheckForUpdateAsync(CancellationToken.None);
        _seen.Last(s => s.Status == UpdateStatus.Available).AssetName.ShouldBe(Archive("99.0.1-dev.8"));
    }

    [Fact]
    public void The_channel_a_machine_follows_is_the_one_set_then_the_configured_one_then_stable()
    {
        UpdateChannels.Effective("dev", "stable").ShouldBe("dev");
        UpdateChannels.Effective(null, "dev").ShouldBe("dev");
        UpdateChannels.Effective("nonsense", null).ShouldBe("stable");
        UpdateChannels.Effective(null, "nonsense").ShouldBe("stable");
    }

    [Fact]
    public void The_channel_is_kept_beside_the_rule_and_survives_a_restart()
    {
        _rules.Channel.ShouldBeNull();
        _rules.SetChannel("dev");
        _rules.SetRule("idle");

        var again = new UpdateRuleStore(Path.Combine(_root, "fleet.update.json"));
        again.Channel.ShouldBe("dev");
        again.Rule.ShouldBe("idle");
    }

    private static System.Text.Json.Nodes.JsonObject Release(string tag, bool prerelease = false, string[]? assets = null) => new()
    {
        ["tag_name"] = tag,
        ["html_url"] = $"https://github.com/acme/fleet/releases/tag/{tag}",
        ["body"] = "notes",
        ["published_at"] = "2026-12-14T08:00:00Z",
        ["draft"] = false,
        ["prerelease"] = prerelease,
        ["assets"] = new System.Text.Json.Nodes.JsonArray((assets ?? []).Select(a => (System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject { ["name"] = a }).ToArray()),
    };

    private static System.Text.Json.Nodes.JsonObject DevRelease(params string[] archives)
    {
        var release = Release("dev", prerelease: true, assets: [.. archives, .. archives.Select(a => a + ".sha256")]);
        release["body"] = "Changes since v99.0.0:\n- #1261 Sessions list keeps its scroll position";
        return release;
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Feed : HttpMessageHandler
    {
        public List<System.Text.Json.Nodes.JsonObject> Stable { get; set; } = [];
        public System.Text.Json.Nodes.JsonObject? Dev { get; set; }
        public List<string> Requested { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requested.Add(path);
            string? body = path switch
            {
                "/releases" => new System.Text.Json.Nodes.JsonArray(Stable.Select(r => (System.Text.Json.Nodes.JsonNode)r.DeepClone()).ToArray()).ToJsonString(),
                "/releases/tags/dev" => Dev?.ToJsonString(),
                _ => null,
            };
            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") });
        }
    }
}
