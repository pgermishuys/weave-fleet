using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using WeaveFleet.Application.Configuration;
using WeaveFleet.Domain.Harnesses;
using WeaveFleet.Infrastructure.Harnesses.OpenCode2;

namespace WeaveFleet.Infrastructure.Tests.Harnesses.OpenCode2;

/// <summary>Which OpenCode 2 installs Fleet offers to update. Nothing runs; only the command is built.</summary>
public sealed class OpenCode2UpdateCommandTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("fleet-oc2-update-").FullName;

    public void Dispose() => Directory.Delete(_home, recursive: true);

    private string DefaultExecutable => Path.Combine(_home, ".opencode", "bin", "opencode2");

    [Fact]
    public void An_OpenCode_2_install_is_updated_with_its_installer()
    {
        var command = Runtime().GetUpdateCommand(HarnessAvailability.Ready("2.0.9", DefaultExecutable), "2.0.18");

        command.ShouldNotBeNull().Display.ShouldBe("curl -fsSL https://opencode.ai/v2/install | bash -s -- --no-modify-path --version 2.0.18");
    }

    [Fact]
    public void A_default_install_that_runs_OpenCode_1_now_isnt_offered_an_update()
    {
        // OpenCode 1's installer replaced the program the opencode2 shim runs; V2's installer would replace OpenCode 1 in turn.
        var replaced = HarnessAvailability.NotWorking("runs OpenCode 1.18.32 now", "1.18.32", DefaultExecutable);

        Runtime().GetUpdateCommand(replaced, "2.0.18").ShouldBeNull();
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData("opencode.json", """{ "model": "x/y" }""", true)]
    [InlineData("opencode.json", """{ "autoupdate": true }""", true)]
    [InlineData("opencode.json", """{ "autoupdate": false }""", false)]
    [InlineData("opencode.jsonc", """{ "autoupdate": "notify", /* tell me */ }""", false)]
    [InlineData("opencode.json", """{ "update": "disable" }""", false)]
    [InlineData("opencode.json", """{ "update": "auto", "autoupdate": false }""", true)]
    [InlineData("opencode.json", "{ not json", false)]
    public void It_updates_by_itself_to_that_version_unless_its_config_says_not_to(string? file, string? config, bool updates)
    {
        if (file is not null)
        {
            var folder = Directory.CreateDirectory(Path.Combine(_home, ".config", "opencode")).FullName;
            File.WriteAllText(Path.Combine(folder, file), config);
        }

        var command = Runtime().GetSelfUpdateCommand(HarnessAvailability.Ready("2.0.9", DefaultExecutable), "2.0.18");

        command?.Display.ShouldBe("curl -fsSL https://opencode.ai/v2/install | bash -s -- --no-modify-path --version 2.0.18");
        (command is not null).ShouldBe(updates);
    }

    [Fact]
    public void A_separate_install_reads_its_own_config_and_the_last_file_wins()
    {
        var install = new OpenCode2Install(_home, _ => null, [], (path, _) => Task.FromResult(HarnessAvailability.Ready(null, path)), windows: false);
        var separate = Path.Combine(install.SeparateBin, "opencode2");
        Directory.CreateDirectory(install.SeparateConfigDirectory);
        File.WriteAllText(Path.Combine(install.SeparateConfigDirectory, "opencode.json"), """{ "autoupdate": false }""");

        install.UpdatesAreLeftToTheUser(separate).ShouldBeTrue();
        install.UpdatesAreLeftToTheUser(DefaultExecutable).ShouldBeFalse();

        File.WriteAllText(Path.Combine(install.SeparateConfigDirectory, "opencode.jsonc"), """{ "autoupdate": true }""");
        install.UpdatesAreLeftToTheUser(separate).ShouldBeFalse();
    }

    [Fact]
    public void The_variable_that_turns_OpenCodes_updates_off_counts()
        => new OpenCode2Install(_home, name => name == "OPENCODE_DISABLE_AUTOUPDATE" ? "1" : null, [], (path, _) => Task.FromResult(HarnessAvailability.Ready(null, path)), windows: false)
            .UpdatesAreLeftToTheUser(DefaultExecutable).ShouldBeTrue();

    private OpenCode2HarnessRuntime Runtime()
    {
        var services = new ServiceCollection().AddHttpClient().BuildServiceProvider();
        return new OpenCode2HarnessRuntime(
            services.GetRequiredService<IHttpClientFactory>(),
            new FleetOptions { DatabasePath = Path.Combine(_home, "fleet.db") },
            services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OpenCode2HarnessRuntime>.Instance,
            NullLoggerFactory.Instance,
            analytics: null,
            new OpenCode2Install(_home, _ => null, [], (path, _) => Task.FromResult(HarnessAvailability.Ready(null, path)), windows: false));
    }
}
