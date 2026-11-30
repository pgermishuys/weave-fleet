using System.ComponentModel;
using Microsoft.Extensions.Logging.Abstractions;
using WeaveFleet.Infrastructure.Harnesses.Pi;

namespace WeaveFleet.Infrastructure.Tests.Harnesses.Pi;

public sealed class PiProcessManagerTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"fleet-pi-gone-{Guid.NewGuid():N}");

    public PiProcessManagerTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task A_pi_that_is_gone_fails_to_start_and_cleaning_up_after_it_keeps_that_the_reason()
    {
        // The spawn cleans up after a failed start. Stopping a process that never started threw "No process is
        // associated with this object." in its place, and Fleet couldn't tell the user that pi wasn't there.
        var manager = new PiProcessManager(NullLogger<PiProcessManager>.Instance);

        await Should.ThrowAsync<Win32Exception>(() => manager.StartAsync(new PiProcessOptions
        {
            BinaryPath = Path.Combine(_folder, "bin", "pi"),
            WorkingDirectory = _folder,
        }, CancellationToken.None));

        manager.IsRunning.ShouldBeFalse();
        await Should.NotThrowAsync(() => manager.DisposeAsync().AsTask());
    }
}
