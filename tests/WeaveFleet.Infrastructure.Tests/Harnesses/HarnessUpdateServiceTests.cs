using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using WeaveFleet.Application.Harnesses;
using WeaveFleet.Application.Sessions;
using WeaveFleet.Application.Updates;
using WeaveFleet.Domain.Harnesses;
using WeaveFleet.Infrastructure.Harnesses;
using WeaveFleet.Testing.Fakes;

namespace WeaveFleet.Infrastructure.Tests.Harnesses;

public sealed class HarnessUpdateServiceTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("fleet-harness-updates-").FullName;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly FakeHarnessRuntime _runtime = new("opencode")
    {
        Availability = HarnessAvailability.Ready("1.18.20", "/home/you/.opencode/bin/opencode"),
        LatestVersionPackage = "opencode-ai",
        MinimumVersion = "1.15.10",
        SelfUpdateCommand = (_, version) => new HarnessCommand("/bin/bash", ["-c", $"install {version}"], $"install {version}"),
        UpdateCommand = (availability, version) => availability.ExecutablePath is null
            ? null
            : new HarnessCommand(availability.ExecutablePath, ["upgrade", version ?? ""], $"{availability.ExecutablePath} upgrade {version}"),
    };

    private readonly SessionActivityTracker _activity = new();
    private readonly List<string> _lookups = [];
    private readonly List<HarnessCommand> _ran = [];

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task Says_an_update_is_available_when_npm_has_a_newer_version()
    {
        var service = NewService();

        var info = await DescribeWithLatestAsync(service);

        info.LatestVersion.ShouldBe("1.18.31");
        info.UpdateAvailable.ShouldBeTrue();
        info.MinimumVersion.ShouldBe("1.15.10");
        info.Command.ShouldBe("/home/you/.opencode/bin/opencode upgrade 1.18.31");
        info.Job.ShouldBeNull();
    }

    [Fact]
    public async Task Looks_the_latest_version_up_once_an_hour_and_not_at_all_when_checks_are_off()
    {
        var service = NewService();
        var harness = await InfoAsync();

        await service.DescribeAsync([harness], checkLatest: false, CancellationToken.None);
        _lookups.ShouldBeEmpty();

        await service.DescribeAsync([harness], checkLatest: true, CancellationToken.None);
        await service.PendingLookups;
        await service.DescribeAsync([harness], checkLatest: true, CancellationToken.None);
        _lookups.ShouldBe(["opencode-ai"]);
    }

    [Fact]
    public async Task Answers_without_waiting_for_npm_and_has_the_latest_version_next_time()
    {
        var npm = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = NewService(fetchLatest: _ => npm.Task);
        var harness = await InfoAsync();

        var first = service.DescribeAsync([harness], checkLatest: true, CancellationToken.None);
        first.IsCompletedSuccessfully.ShouldBeTrue();
        (await first)["opencode"].LatestVersion.ShouldBeNull();

        npm.SetResult("1.18.31");
        await service.PendingLookups;
        var next = (await service.DescribeAsync([harness], checkLatest: true, CancellationToken.None))["opencode"];
        next.LatestVersion.ShouldBe("1.18.31");
        next.UpdateAvailable.ShouldBeTrue();
    }

    [Fact]
    public async Task No_update_is_offered_when_the_install_is_current()
    {
        _runtime.Availability = HarnessAvailability.Ready("1.18.31", "/home/you/.opencode/bin/opencode");

        var info = await DescribeWithLatestAsync(NewService());

        info.UpdateAvailable.ShouldBeFalse();
    }

    [Fact]
    public async Task Waits_for_working_sessions_then_updates_and_checks_the_new_version()
    {
        _activity.Update("s1", ActivityStatuses.Busy, "local-user");
        _activity.Update("s2", ActivityStatuses.Busy, "local-user");
        var service = NewService(result: _ =>
        {
            _runtime.Availability = HarnessAvailability.Ready("1.18.31", "/home/you/.opencode/bin/opencode");
            return new HarnessUpdateService.UpdaterResult(0, "Installing opencode version: 1.18.31", TimedOut: false);
        });

        var started = await service.StartAsync("opencode", CancellationToken.None);

        started.Value!.Phase.ShouldBe(HarnessUpdatePhases.Waiting);
        (await JobAsync(service, job => job.WorkingSessions == 2)).Phase.ShouldBe(HarnessUpdatePhases.Waiting);
        _ran.ShouldBeEmpty();

        _activity.Update("s1", ActivityStatuses.Idle, "local-user");
        _activity.Update("s2", ActivityStatuses.WaitingInput, "local-user"); // waiting on a question isn't working

        var done = await JobAsync(service, job => job.Phase == HarnessUpdatePhases.Succeeded);
        done.Message.ShouldBe("Updated opencode from 1.18.20 to 1.18.31.");
        (done.FromVersion, done.ToVersion).ShouldBe(("1.18.20", "1.18.31"));
        done.Output.ShouldBe("Installing opencode version: 1.18.31");
        _ran.ShouldHaveSingleItem().Arguments.ShouldBe(["upgrade", "1.18.31"]);
        _runtime.AfterUpdateCalls.ShouldBe(1);
    }

    [Fact]
    public async Task A_failed_update_says_so_and_gives_the_command_to_run()
    {
        var service = NewService(result: _ => new HarnessUpdateService.UpdaterResult(1, "npm error code EACCES", TimedOut: false));

        await service.StartAsync("opencode", CancellationToken.None);
        var failed = await JobAsync(service, job => job.Phase == HarnessUpdatePhases.Failed);

        failed.Message.ShouldBe("The update failed (exit code 1). opencode is still on 1.18.20. Run it yourself: /home/you/.opencode/bin/opencode upgrade 1.18.31");
        failed.Output.ShouldBe("npm error code EACCES");
        _runtime.AfterUpdateCalls.ShouldBe(0);
    }

    [Fact]
    public async Task An_update_stopped_after_its_time_that_left_the_harness_missing_says_to_reinstall_it()
    {
        var service = NewService(result: _ =>
        {
            // The updater moved the old binary aside and was killed before the new one was in place.
            _runtime.Availability = HarnessAvailability.NotInstalled("opencode isn't installed.");
            return new HarnessUpdateService.UpdaterResult(-1, "moving the old version aside", TimedOut: true);
        });

        await service.StartAsync("opencode", CancellationToken.None);
        var failed = await JobAsync(service, job => job.Phase == HarnessUpdatePhases.Failed);

        failed.Message.ShouldBe("The update was stopped half way and opencode isn't there any more. Reinstall it: /home/you/.opencode/bin/opencode upgrade 1.18.31");
    }

    [Fact]
    public async Task An_update_stopped_after_its_time_that_left_the_harness_working_says_it_did_not_finish()
    {
        var service = NewService(result: _ => new HarnessUpdateService.UpdaterResult(-1, "", TimedOut: true));

        await service.StartAsync("opencode", CancellationToken.None);
        var failed = await JobAsync(service, job => job.Phase == HarnessUpdatePhases.Failed);

        failed.Message.ShouldBe("The update didn't finish within 5 minutes. Run it yourself: /home/you/.opencode/bin/opencode upgrade 1.18.31");
    }

    [Fact]
    public async Task An_update_that_leaves_the_version_unchanged_is_a_failure()
    {
        var service = NewService(result: _ => new HarnessUpdateService.UpdaterResult(0, "Claude is up to date!", TimedOut: false));

        await service.StartAsync("opencode", CancellationToken.None);
        var failed = await JobAsync(service, job => job.Phase == HarnessUpdatePhases.Failed);

        failed.Message.ShouldStartWith("The update finished, but opencode is still on 1.18.20.");
    }

    [Fact]
    public async Task A_waiting_update_can_be_cancelled_and_never_runs()
    {
        _activity.Update("s1", ActivityStatuses.Busy, "local-user");
        var service = NewService();
        await service.StartAsync("opencode", CancellationToken.None);

        service.Dismiss("opencode").IsSuccess.ShouldBeTrue();
        _activity.Update("s1", ActivityStatuses.Idle, "local-user");
        await Task.Delay(200);

        _ran.ShouldBeEmpty();
        (await service.DescribeAsync([await InfoAsync()], checkLatest: false, CancellationToken.None))["opencode"].Job.ShouldBeNull();
    }

    [Fact]
    public async Task One_update_at_a_time_and_a_running_one_cannot_be_stopped()
    {
        var release = new TaskCompletionSource();
        var service = NewService(resultAsync: async _ =>
        {
            await release.Task;
            return new HarnessUpdateService.UpdaterResult(1, "", TimedOut: false);
        });

        await service.StartAsync("opencode", CancellationToken.None);
        await JobAsync(service, job => job.Phase == HarnessUpdatePhases.Running);

        (await service.StartAsync("opencode", CancellationToken.None)).Error!.Code.ShouldBe("Harness.Conflict");
        service.Dismiss("opencode").Error!.Code.ShouldBe("Harness.Conflict");

        release.SetResult();
        await JobAsync(service, job => job.Phase == HarnessUpdatePhases.Failed);
        (await service.StartAsync("opencode", CancellationToken.None)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task A_harness_Fleet_cannot_update_is_refused()
    {
        _runtime.UpdateCommand = (_, _) => null;

        var started = await NewService().StartAsync("opencode", CancellationToken.None);

        started.Error!.Description.ShouldBe("Fleet can't update opencode. Update it the way you installed it.");
    }

    [Fact]
    public async Task An_update_nobody_asked_for_installs_the_version_it_found_and_leaves_one_line_instead_of_a_result()
    {
        var service = NewService(result: _ => Installed("1.18.31"));

        (await service.UpdateByItselfAsync("opencode", CancellationToken.None)).ShouldBeTrue();

        _ran.ShouldHaveSingleItem().Display.ShouldBe("install 1.18.31");
        _runtime.AfterUpdateCalls.ShouldBe(1);
        // A new service reads it from disk, as after a restart.
        var info = await DescribeWithLatestAsync(NewService());
        info.Job.ShouldBeNull();
        var last = info.LastUpdate.ShouldNotBeNull();
        (last.From, last.To).ShouldBe(("1.18.20", "1.18.31"));
        DateTimeOffset.Parse(last.At, System.Globalization.CultureInfo.InvariantCulture).ShouldBe(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));

        // Someone updated it since, so that line no longer says how it got here.
        Installed("1.18.40");
        (await DescribeWithLatestAsync(service)).LastUpdate.ShouldBeNull();
    }

    [Fact]
    public async Task An_update_the_user_starts_shows_its_result_and_isnt_recorded_as_automatic()
    {
        var service = NewService(result: _ => Installed("1.18.31"));

        await service.StartAsync("opencode", CancellationToken.None);
        await JobAsync(service, job => job.Phase == HarnessUpdatePhases.Succeeded);

        _ran.ShouldHaveSingleItem().Arguments.ShouldBe(["upgrade", "1.18.31"]);
        (await DescribeWithLatestAsync(service)).LastUpdate.ShouldBeNull();
    }

    [Fact]
    public async Task An_automatic_update_that_fails_says_so_and_isnt_tried_again_until_there_is_a_newer_version()
    {
        var latest = "1.18.31";
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var service = NewService(
            result: _ => new HarnessUpdateService.UpdaterResult(1, "curl: (6) Could not resolve host", TimedOut: false),
            fetchLatest: _ => Task.FromResult<string?>(latest),
            time: time);

        (await service.UpdateByItselfAsync("opencode", CancellationToken.None)).ShouldBeFalse();
        (await service.UpdateByItselfAsync("opencode", CancellationToken.None)).ShouldBeFalse();

        _ran.Count.ShouldBe(1);
        var info = await DescribeWithLatestAsync(service);
        info.LastUpdate.ShouldBeNull();
        info.Job.ShouldNotBeNull().Phase.ShouldBe(HarnessUpdatePhases.Failed);

        latest = "1.18.32";
        time.Advance(HarnessUpdateService.LatestVersionTtl);
        await service.UpdateByItselfAsync("opencode", CancellationToken.None);
        _ran.Select(command => command.Display).ShouldBe(["install 1.18.31", "install 1.18.32"]);
    }

    [Fact]
    public async Task Nothing_updates_by_itself_when_it_is_current_missing_or_left_to_the_user()
    {
        var service = NewService();

        Installed("1.18.31");
        (await service.UpdateByItselfAsync("opencode", CancellationToken.None)).ShouldBeFalse();
        _runtime.Availability = HarnessAvailability.NotInstalled("opencode isn't installed.");
        (await service.UpdateByItselfAsync("opencode", CancellationToken.None)).ShouldBeFalse();
        Installed("1.18.20");
        _runtime.SelfUpdateCommand = (_, _) => null;
        (await service.UpdateByItselfAsync("opencode", CancellationToken.None)).ShouldBeFalse();

        _ran.ShouldBeEmpty();
        (await DescribeWithLatestAsync(service)).Job.ShouldBeNull();
    }

    private HarnessUpdateService.UpdaterResult Installed(string version)
    {
        _runtime.Availability = HarnessAvailability.Ready(version, "/home/you/.opencode/bin/opencode");
        return new HarnessUpdateService.UpdaterResult(0, "", TimedOut: false);
    }

    private HarnessUpdateService NewService(
        Func<HarnessCommand, HarnessUpdateService.UpdaterResult>? result = null,
        Func<HarnessCommand, Task<HarnessUpdateService.UpdaterResult>>? resultAsync = null,
        Func<string, Task<string?>>? fetchLatest = null,
        TimeProvider? time = null)
    {
        var registry = new FakeHarnessRegistry();
        registry.Register(new FakeHarness("opencode", "opencode"));
        registry.Register(_runtime);
        return new HarnessUpdateService(registry, _activity, new NoHttpClientFactory(), new UpdateRuleStore(Path.Combine(_folder, "fleet.update.json")), NullLogger<HarnessUpdateService>.Instance, time)
        {
            WaitPoll = TimeSpan.FromMilliseconds(20),
            FetchLatest = (package, _) =>
            {
                lock (_lookups) _lookups.Add(package);
                return fetchLatest?.Invoke(package) ?? Task.FromResult<string?>("1.18.31");
            },
            RunUpdater = async (command, _, _) =>
            {
                lock (_ran) _ran.Add(command);
                if (resultAsync is not null) return await resultAsync(command);
                return (result ?? (_ => new HarnessUpdateService.UpdaterResult(0, "", TimedOut: false)))(command);
            },
        };
    }

    /// <summary>
    /// Describes the harness once npm has answered: the first description starts the lookup and doesn't wait for it
    /// (whether a lookup that answers at once lands in time for it is a race; the test below holds npm back).
    /// </summary>
    private async Task<HarnessUpdateInfo> DescribeWithLatestAsync(HarnessUpdateService service)
    {
        var harness = await InfoAsync();
        await service.DescribeAsync([harness], checkLatest: true, CancellationToken.None);
        await service.PendingLookups;
        return (await service.DescribeAsync([harness], checkLatest: true, CancellationToken.None))["opencode"];
    }

    private async Task<HarnessInfo> InfoAsync() =>
        HarnessInfo.From("opencode", "opencode", new HarnessCapabilities(), await _runtime.CheckAvailabilityAsync(CancellationToken.None));

    private async Task<HarnessUpdateJob> JobAsync(HarnessUpdateService service, Func<HarnessUpdateJob, bool> until)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        while (true)
        {
            var job = (await service.DescribeAsync([await InfoAsync()], checkLatest: false, CancellationToken.None))["opencode"].Job;
            if (job is not null && until(job)) return job;
            await Task.Delay(20, timeout.Token);
        }
    }

    [Fact]
    public async Task A_harness_Fleet_downloads_can_be_installed_from_Settings_and_reports_its_progress()
    {
        var installer = new FakeInstaller("0.2.0", async progress =>
        {
            progress.Report("Downloading weave-copilot 0.2.0… 50%");
            _runtime.Availability = HarnessAvailability.Ready("0.2.0", "/home/you/.weave/runtimes/copilot/weave-copilot");
            await Task.CompletedTask;
        });
        _runtime.Installer = installer;
        _runtime.Availability = HarnessAvailability.NotInstalled("weave-copilot isn't installed.");
        var service = NewService();

        var before = (await service.DescribeAsync([await InfoAsync()], checkLatest: false, CancellationToken.None))["opencode"];
        before.CanInstall.ShouldBeTrue();
        before.UpdateAvailable.ShouldBeFalse();
        before.InstallPlan.ShouldBe("Fleet downloads it.");

        (await service.StartAsync("opencode", CancellationToken.None)).IsSuccess.ShouldBeTrue();
        var job = await JobAsync(service, job => job.Phase == HarnessUpdatePhases.Succeeded);

        job.Message.ShouldBe("Installed opencode 0.2.0.");
        _ran.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_harness_Fleet_downloads_is_offered_the_pinned_version_when_it_is_older_and_a_failed_install_says_why()
    {
        _runtime.Installer = new FakeInstaller("0.2.0", _ => throw new HarnessInstallException("Couldn't download weave-copilot 0.2.0: GitHub answered 404. The release may not be published yet."));
        _runtime.Availability = HarnessAvailability.Ready("0.1.0", "/home/you/.weave/runtimes/copilot/weave-copilot");
        var service = NewService();

        var info = (await service.DescribeAsync([await InfoAsync()], checkLatest: false, CancellationToken.None))["opencode"];
        info.UpdateAvailable.ShouldBeTrue();
        info.LatestVersion.ShouldBe("0.2.0");
        info.CanInstall.ShouldBeFalse();

        await service.StartAsync("opencode", CancellationToken.None);
        var job = await JobAsync(service, job => job.Phase == HarnessUpdatePhases.Failed);
        job.Message.ShouldBe("Couldn't download weave-copilot 0.2.0: GitHub answered 404. The release may not be published yet.");
        job.Output.ShouldBeNull();
    }

    private sealed class FakeInstaller(string target, Func<IProgress<string>, Task> install) : IHarnessInstaller
    {
        public string TargetVersion => target;

        public string Plan => "Fleet downloads it.";

        public Task InstallAsync(IProgress<string> progress, CancellationToken ct) => install(progress);
    }

    private sealed class NoHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("Tests don't reach npm.");
    }
}
