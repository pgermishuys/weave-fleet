using System.Text.Json;
using System.Text.RegularExpressions;
using WeaveFleet.Domain.Harnesses;

namespace WeaveFleet.Infrastructure.Harnesses.ClaudeCode;

/// <summary>How Fleet updates Claude Code by itself: whether the user's settings let it, and how to install one exact version.</summary>
internal static partial class ClaudeCodeUpdates
{
    public const string InstallerUrl = "https://claude.ai/install.sh";
    private const string Package = "@anthropic-ai/claude-code";
    private static readonly string[] OffSwitches = ["DISABLE_AUTOUPDATER", "DISABLE_UPDATES"];

    /// <summary>
    /// Whether the user has turned Claude Code's updates off, in Fleet's environment (which Claude Code inherits) or in
    /// <c>settings.json</c>, or follows a channel other than latest, which installing the latest version would override.
    /// Settings that can't be read count: Fleet can't tell what they ask for.
    /// </summary>
    public static bool AreLeftToTheUser(string configDirectory, Func<string, string?> environment)
    {
        if (OffSwitches.Any(name => IsOn(environment(name))))
            return true;
        if (!HarnessSettingsFile.TryRead(Path.Combine(configDirectory, "settings.json"), out var settings))
            return true;
        if (settings is null)
            return false;

        using (settings)
        {
            var root = settings.RootElement;
            if (root.TryGetProperty("autoUpdatesChannel", out var channel) && channel.ToString() is not ("" or "latest"))
                return true;
            return root.TryGetProperty("env", out var variables)
                && variables.ValueKind == JsonValueKind.Object
                && OffSwitches.Any(name => variables.TryGetProperty(name, out var value) && IsOn(value.ToString()));
        }
    }

    /// <summary>
    /// The command that installs exactly <paramref name="version"/>: Claude Code's installer for a native install, npm for
    /// an npm one. <see langword="null"/> for an install Fleet can't pin (Windows, Homebrew, Bun, …), which its own updater updates.
    /// </summary>
    public static HarnessCommand? PinnedCommand(string executablePath, string version)
    {
        if (OperatingSystem.IsWindows() || !SafeVersion().IsMatch(version))
            return null;

        var program = Target(executablePath);
        // The native installer links ~/.local/bin/claude to <data>/claude/versions/<version>.
        if (program.Contains("/claude/versions/", StringComparison.Ordinal))
        {
            // With that version already on disk (the user went back to an older one), the installer says it's done and
            // leaves the link where it was; the installed claude moves it.
            if (File.Exists(Path.Combine(Path.GetDirectoryName(program)!, version)))
                return UpdateCommands.Native(executablePath, ["install", version]);

            var install = $"curl -fsSL {InstallerUrl} | bash -s {version}";
            return new HarnessCommand(ExecutableResolver.Resolve("bash"), ["-c", install], install);
        }

        // npm keeps global packages in <prefix>/lib/node_modules. The npm on PATH may belong to another Node, so name the prefix.
        var package = program.IndexOf($"/lib/node_modules/{Package}/", StringComparison.Ordinal);
        if (package < 0)
            return null;
        var prefix = package == 0 ? "/" : program[..package];
        var npm = Path.Combine(prefix, "bin", "npm");
        return new HarnessCommand(
            File.Exists(npm) ? npm : ExecutableResolver.Resolve("npm"),
            ["install", "-g", "--prefix", prefix, $"{Package}@{version}"],
            $"npm install -g {Package}@{version}");
    }

    /// <summary>The file <paramref name="path"/> links to in the end, or itself.</summary>
    private static string Target(string path)
    {
        try
        {
            return File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return path;
        }
    }

    private static bool IsOn(string? value) => value?.Trim().ToLowerInvariant() is not (null or "" or "0" or "false" or "no" or "off");

    [GeneratedRegex(@"^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$")]
    private static partial Regex SafeVersion();
}
