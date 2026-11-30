using Microsoft.Extensions.Logging.Abstractions;
using WeaveFleet.Infrastructure.Harnesses.ClaudeCode;

namespace WeaveFleet.Infrastructure.Tests.Harnesses.ClaudeCode;

/// <summary>A transcript Fleet can't read this time (locked, or not allowed) is "not read", never an exception.</summary>
public sealed class ClaudeCodeTranscriptsTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "transcripts-" + Guid.NewGuid().ToString("N"));

    // A folder, not a script: it is made searchable again so the test can delete it.
    private const UnixFileMode OwnersFolder = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public ClaudeCodeTranscriptsTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task A_transcript_the_user_may_not_read_is_not_read_and_nothing_is_thrown()
    {
        if (OperatingSystem.IsWindows())
            return; // Permissions are set with chmod.

        var id = Guid.NewGuid().ToString();
        var file = Path.Combine(_folder, id + ".jsonl");
        await File.WriteAllTextAsync(file, "{}\n");
        File.SetUnixFileMode(file, UnixFileMode.None);
        if (Environment.UserName == "root")
            return; // Root reads it anyway.

        try
        {
            var result = await new ClaudeCodeTranscripts(NullLogger<ClaudeCodeTranscripts>.Instance).ReadAsync(id, _folder, file, CancellationToken.None);
            Assert.Null(result);
        }
        finally
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public void A_projects_folder_the_user_may_not_list_finds_no_transcript_and_throws_nothing()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
            return;

        var projects = Path.Combine(_folder, "projects");
        Directory.CreateDirectory(Path.Combine(projects, "-work-orchard"));
        File.SetUnixFileMode(projects, UnixFileMode.None);
        try
        {
            Assert.Null(WeaveFleet.Application.TerminalSessions.ClaudeTranscriptLocator.Find(Guid.NewGuid().ToString(), "/work/orchard", _folder));
            Assert.Null(WeaveFleet.Application.TerminalSessions.ClaudeTranscriptLocator.Newest("/work/orchard", _folder));
        }
        finally
        {
            File.SetUnixFileMode(projects, OwnersFolder);
        }
    }
}
