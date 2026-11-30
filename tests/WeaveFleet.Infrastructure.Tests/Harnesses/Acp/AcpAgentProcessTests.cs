using Microsoft.Extensions.Logging.Abstractions;
using WeaveFleet.Infrastructure.Harnesses.Acp;

namespace WeaveFleet.Infrastructure.Tests.Harnesses.Acp;

public sealed class AcpAgentProcessTests
{
    [Fact]
    public async Task an_agent_that_floods_stderr_keeps_only_the_tail()
    {
        if (OperatingSystem.IsWindows())
            return;

        // 300 000 characters, then a last line; the agent stays up until its input closes.
        await using var agent = AcpAgentProcess.Start("sh", ["-c", "head -c 300000 /dev/zero | tr '\\0' x >&2; echo the-end >&2; cat"],
            Path.GetTempPath(), new Dictionary<string, string>(), NullLogger.Instance);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!agent.Stderr.EndsWith("the-end", StringComparison.Ordinal))
            await Task.Delay(50, timeout.Token);

        agent.Stderr.Length.ShouldBeLessThanOrEqualTo(AcpAgentProcess.MaxStderr);
    }

    [Fact]
    public async Task a_character_split_across_two_reads_of_the_agents_output_arrives_whole()
    {
        if (OperatingSystem.IsWindows())
            return;

        // "é" (2 bytes), "日" (3 bytes) and "🎉" (4 bytes), each cut after its first byte with a pause between the writes.
        const string script = "printf '{\"jsonrpc\":\"2.0\",\"method\":\"n\",\"params\":{\"t\":\"\\303'; sleep 0.3; printf '\\251 \\346'; sleep 0.3; "
            + "printf '\\227\\245 \\360'; sleep 0.3; printf '\\237\\216'; sleep 0.3; printf '\\211\"}}\\n'; cat";
        await using var agent = AcpAgentProcess.Start("sh", ["-c", script], Path.GetTempPath(), new Dictionary<string, string>(), NullLogger.Instance);
        var seen = new TaskCompletionSource<string>();
        agent.Client.Notification += (_, p) => seen.TrySetResult(p.GetProperty("t").GetString()!);

        (await seen.Task.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe("é 日 🎉");
    }
}
