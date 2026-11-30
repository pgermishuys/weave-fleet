using System.ComponentModel;
using WeaveFleet.Domain.Common;
using WeaveFleet.Domain.Harnesses;

namespace WeaveFleet.Application.Harnesses;

/// <summary>
/// A harness program Fleet couldn't run when it started it: removed since Fleet last found it (an uninstall, or partway
/// through an update), or no longer runnable. The operating system says so as a <see cref="Win32Exception"/> ("No such
/// file or directory", "Permission denied") whichever harness it is, which read as "An unexpected error occurred.";
/// a harness that looks for its program first and finds none throws <see cref="HarnessProgramMissingException"/>. This
/// names the harness and says what to do.
/// </summary>
public static class HarnessStartFailures
{
    /// <summary>The code of the error: the API answers it with 409, as it does a harness that wouldn't start a session.</summary>
    public const string Code = "Harness.StartFailed";

    /// <summary>The error to show for <paramref name="exception"/> when it is the harness's program not starting; else null.</summary>
    public static FleetError? Describe(Exception exception, string? harnessName)
        => CouldNotRun(exception) ? new FleetError(Code, Message(harnessName)) : null;

    /// <summary>What the user reads: which harness, why it most likely is, and where to put it back.</summary>
    public static string Message(string? harnessName)
        => $"Fleet couldn't start {harnessName ?? "this session's harness"}: it isn't installed, or isn't where Fleet found it. "
            + "Reinstall it from Settings → Harnesses, then try again.";

    private static bool CouldNotRun(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is Win32Exception or HarnessProgramMissingException)
                return true;
            if (current is AggregateException aggregate && aggregate.InnerExceptions.Any(CouldNotRun))
                return true;
        }

        return false;
    }
}
