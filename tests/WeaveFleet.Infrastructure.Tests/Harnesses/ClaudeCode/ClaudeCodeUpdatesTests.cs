using WeaveFleet.Infrastructure.Harnesses.ClaudeCode;

namespace WeaveFleet.Infrastructure.Tests.Harnesses.ClaudeCode;

/// <summary>How Fleet updates Claude Code by itself. Nothing runs; only the command is built.</summary>
public sealed class ClaudeCodeUpdatesTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("fleet-claude-update-").FullName;

    public void Dispose() => Directory.Delete(_home, recursive: true);

    [Fact]
    public void A_native_install_gets_the_installer_with_the_exact_version()
    {
        if (OperatingSystem.IsWindows()) return;
        var claude = Link(".local/bin/claude", ".local/share/claude/versions/2.1.350");

        var command = ClaudeCodeUpdates.PinnedCommand(claude, "2.1.354").ShouldNotBeNull();

        command.Display.ShouldBe("curl -fsSL https://claude.ai/install.sh | bash -s 2.1.354");
        command.Arguments.ShouldBe(["-c", command.Display]);
    }

    [Fact]
    public void A_native_install_that_has_the_version_on_disk_already_switches_to_it()
    {
        if (OperatingSystem.IsWindows()) return;
        var claude = Link(".local/bin/claude", ".local/share/claude/versions/2.1.350");
        File.WriteAllText(Path.Combine(_home, ".local/share/claude/versions/2.1.354"), "");

        var command = ClaudeCodeUpdates.PinnedCommand(claude, "2.1.354").ShouldNotBeNull();

        command.Executable.ShouldBe(claude);
        command.Arguments.ShouldBe(["install", "2.1.354"]);
    }

    [Fact]
    public void An_npm_install_gets_that_version_from_npm_in_the_Node_it_is_in()
    {
        if (OperatingSystem.IsWindows()) return;
        var claude = Link("node/bin/claude", "node/lib/node_modules/@anthropic-ai/claude-code/bin/claude.exe");
        var npm = Path.Combine(_home, "node", "bin", "npm");
        File.WriteAllText(npm, "");

        var command = ClaudeCodeUpdates.PinnedCommand(claude, "2.1.354").ShouldNotBeNull();

        command.Display.ShouldBe("npm install -g @anthropic-ai/claude-code@2.1.354");
        command.Executable.ShouldBe(npm);
        command.Arguments.ShouldBe(["install", "-g", "--prefix", Path.Combine(_home, "node"), "@anthropic-ai/claude-code@2.1.354"]);
    }

    [Fact]
    public void Any_other_install_is_left_to_claudes_own_updater()
    {
        if (OperatingSystem.IsWindows()) return;

        ClaudeCodeUpdates.PinnedCommand(Link("homebrew/bin/claude", "homebrew/Caskroom/claude-code/2.1.350/claude"), "2.1.354").ShouldBeNull();
        ClaudeCodeUpdates.PinnedCommand(Link(".bun/bin/claude", ".bun/install/global/node_modules/@anthropic-ai/claude-code/bin/claude.exe"), "2.1.354").ShouldBeNull();
        ClaudeCodeUpdates.PinnedCommand("/nowhere/claude", "2.1.354").ShouldBeNull();
        ClaudeCodeUpdates.PinnedCommand(Link("n/bin/claude", ".local/share/claude/versions/2.1.351"), "2.1.354; rm -rf ~").ShouldBeNull("not a version");
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("""{ "env": { "ANTHROPIC_BASE_URL": "http://localhost" } }""", false)]
    [InlineData("""{ "env": { "DISABLE_AUTOUPDATER": "1" } }""", true)]
    [InlineData("""{ "env": { "DISABLE_UPDATES": 1 } }""", true)]
    [InlineData("""{ "env": { "DISABLE_AUTOUPDATER": "0" } }""", false)]
    [InlineData("""{ "autoUpdatesChannel": "stable" }""", true)]
    [InlineData("""{ "autoUpdatesChannel": "latest" }""", false)]
    [InlineData("{ not json", true)]
    public void The_users_settings_decide_whether_Fleet_may(string? settings, bool leftAlone)
    {
        if (settings is not null) File.WriteAllText(Path.Combine(_home, "settings.json"), settings);

        ClaudeCodeUpdates.AreLeftToTheUser(_home, _ => null).ShouldBe(leftAlone);
    }

    [Theory]
    [InlineData("DISABLE_AUTOUPDATER")]
    [InlineData("DISABLE_UPDATES")]
    public void Fleets_own_environment_counts_since_claude_inherits_it(string variable)
        => ClaudeCodeUpdates.AreLeftToTheUser(_home, name => name == variable ? "true" : null).ShouldBeTrue();

    private string Link(string from, string to)
    {
        var (link, target) = (Path.Combine(_home, from), Path.Combine(_home, to));
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, "");
        File.CreateSymbolicLink(link, target);
        return link;
    }
}
