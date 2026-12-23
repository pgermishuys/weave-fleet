namespace WeaveFleet.Application.Harnesses;

/// <summary>The user's per-harness switches, kept as <c>{type}.enabled</c> preferences, and their default harness.</summary>
public static class HarnessPreferences
{
    /// <summary>The preference that keeps the harness a session starts on when it names none (Settings → Harnesses → Set default).</summary>
    public const string DefaultHarnessKey = "defaultHarnessType";

    /// <summary>Set to "false" to stop Fleet looking up harnesses' latest versions.</summary>
    public const string UpdateChecksKey = "harnessUpdates.check";

    /// <summary>
    /// "Update harnesses too" (Labs): "true" lets this machine update its harnesses by itself, under the rule it follows
    /// for Fleet's own updates. Off until the user turns it on.
    /// </summary>
    public const string SelfUpdateKey = "harnessUpdates.auto";

    /// <summary>The default harness while the user hasn't picked one and Fleet knows of none that's ready.</summary>
    public const string FallbackDefaultHarness = "opencode2";

    public static bool AreUpdateChecksOn(IReadOnlyDictionary<string, string> preferenceValues)
        => !preferenceValues.TryGetValue(UpdateChecksKey, out var value)
            || !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether harnesses may update by themselves here. With update checks off Fleet doesn't know of a newer version, so it can't.</summary>
    public static bool UpdateThemselves(IReadOnlyDictionary<string, string> preferenceValues)
        => AreUpdateChecksOn(preferenceValues)
            && preferenceValues.TryGetValue(SelfUpdateKey, out var value)
            && string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether <paramref name="harnessType"/> is on. Every harness is on until the user turns it off, so a computer with
    /// only Claude Code (or only Pi) can start sessions without a trip to Settings. One that isn't installed still can't.
    /// </summary>
    public static bool IsEnabled(string harnessType, IReadOnlyDictionary<string, string> preferenceValues)
        => !preferenceValues.TryGetValue($"{harnessType}.enabled", out var value)
            || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The harness a session that names none starts on: the user's pick; else the first of <paramref name="harnesses"/>
    /// (in Fleet's order, OpenCode 2 first) that's installed and on; else <see cref="FallbackDefaultHarness"/>. The
    /// new-session box picks the same way, so a computer with only OpenCode 1 or only Claude Code keeps working.
    /// </summary>
    /// <param name="harnesses">The harnesses as Fleet last checked them; null when it can't say.</param>
    public static string DefaultHarness(IReadOnlyDictionary<string, string> preferenceValues, IReadOnlyList<HarnessInfo>? harnesses)
    {
        if (preferenceValues.TryGetValue(DefaultHarnessKey, out var preferred) && !string.IsNullOrWhiteSpace(preferred))
            return preferred;

        return harnesses?.FirstOrDefault(harness => harness.Available && IsEnabled(harness.Type, preferenceValues))?.Type
            ?? FallbackDefaultHarness;
    }
}
