using System.Diagnostics;
using Microsoft.Playwright;
using WeaveFleet.E2E.Pages;

namespace WeaveFleet.E2E.Infrastructure;

/// <summary>
/// Base for the canvas capability tests: a session on a real git folder (so Changes and Files have something to show),
/// helpers for the right panel, and the proof screenshots.
/// </summary>
public abstract class CanvasPanelTestBase : CanvasE2ETestBase
{
    protected CanvasPanelTestBase(FleetWebApplicationFactory factory, PlaywrightFixture playwright)
        : base(factory, playwright) { }

    protected const string Readme = "README.md";
    protected const string Notes = "docs/notes.md";
    protected const string Code = "src/app.txt";

    // ── Workspace ────────────────────────────────────────────────────────────

    /// <summary>A committed git folder with a README, a notes file and a source file, under the registered temp root.</summary>
    protected async Task<string> CreateGitFolderAsync()
    {
        var folder = NewFolder();
        Directory.CreateDirectory(Path.Combine(folder, "docs"));
        Directory.CreateDirectory(Path.Combine(folder, "src"));
        await File.WriteAllTextAsync(Path.Combine(folder, Readme), "# Storefront\n\nA small shop.\n");
        await File.WriteAllTextAsync(Path.Combine(folder, Notes), "# Notes\n\n- first\n- second\n");
        await File.WriteAllTextAsync(Path.Combine(folder, Code), "alpha\nbeta\ngamma\n");
        await Git(folder, "init", "-q", "-b", "main");
        await Git(folder, "add", "-A");
        await Git(folder, "-c", "user.name=E2E", "-c", "user.email=e2e@example.invalid", "commit", "-q", "-m", "first");
        return folder;
    }

    private static async Task Git(string folder, params string[] args)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {await process.StandardError.ReadToEndAsync()}");
    }

    /// <summary>
    /// A session on a fresh git folder, with the panel open. Fleet may give the session its own worktree of the folder, so
    /// the returned folder is the session's workspace, where <paramref name="prepare"/> edits files before the panel loads.
    /// </summary>
    protected async Task<(string SessionId, string Folder)> StartSessionWithPanelAsync(string title, Func<string, Task>? prepare = null)
    {
        var folder = await CreateGitFolderAsync();
        var id = await CreateSessionAsync(title, folder);
        var workspace = await WorkspaceOfAsync(id);
        if (prepare is not null)
        {
            await prepare(workspace);
            await Page.ReloadAsync();
        }
        await OpenPanelAsync();
        return (id, workspace);
    }

    private async Task<string> WorkspaceOfAsync(string sessionId)
    {
        using var http = new HttpClient { BaseAddress = new Uri(ServerUrl) };
        using var json = System.Text.Json.JsonDocument.Parse(await http.GetStringAsync($"/api/sessions/{sessionId}"));
        return json.RootElement.GetProperty("workspaceDirectory").GetString()!;
    }

    // ── Panel ────────────────────────────────────────────────────────────────

    protected ILocator PanelButton => Page.GetByTestId("right-panel-toggle");
    /// <summary>Every tab in the strip (<c>Tabs</c> is the strip itself).</summary>
    protected ILocator TabButtons => Tabs.GetByRole(AriaRole.Tab);
    protected ILocator FileTab(string path) => Page.GetByTestId($"file-tab-{path}");
    protected ILocator PickerOpener => Page.GetByRole(AriaRole.Button, new() { Name = "Open a canvas" });

    /// <summary>Opens the right panel if the header's panel button says it is closed.</summary>
    protected async Task OpenPanelAsync()
    {
        await Assertions.Expect(PanelButton).ToBeVisibleAsync();
        if (await PanelButton.GetAttributeAsync("aria-expanded") != "true")
            await PanelButton.ClickAsync();
        await Assertions.Expect(PanelButton).ToHaveAttributeAsync("aria-expanded", "true");
    }

    protected Task OpenFilesAsync() => Tab("Files").ClickAsync();

    /// <summary>Opens a file from the Files tree by a single click (expanding its folder first when it has one).</summary>
    protected async Task ClickFileInTreeAsync(string path)
    {
        await OpenFilesAsync();
        var node = Page.GetByTestId($"file-node-{path}");
        var slash = path.IndexOf('/');
        if (slash > 0 && !await node.IsVisibleAsync())
        {
            var folder = path[..slash];
            await Page.Locator(".file-browser-tree-node__directory").Filter(new() { HasText = folder }).First.ClickAsync();
        }
        await node.ClickAsync();
    }

    protected static Task Wait(ILocator locator) => Assertions.Expect(locator).ToBeVisibleAsync(new() { Timeout = 10_000 });
}
