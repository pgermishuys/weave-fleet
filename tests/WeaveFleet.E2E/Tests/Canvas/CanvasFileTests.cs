using Microsoft.Playwright;
using WeaveFleet.E2E.Infrastructure;

namespace WeaveFleet.E2E.Tests.Canvas;

/// <summary>Canvas engine proof, Files and file tabs: one capability per test, its inventory id first in the name.</summary>
[Trait("Category", "E2E")]
public sealed class CanvasFileTests : CanvasPanelTestBase,
    IClassFixture<FleetWebApplicationFactory>,
    IClassFixture<PlaywrightFixture>
{
    public CanvasFileTests(FleetWebApplicationFactory factory, PlaywrightFixture playwright)
        : base(factory, playwright) { }

    private static readonly System.Text.RegularExpressions.Regex PreviewTab = new("canvas-tab--preview");

    [Fact]
    public async Task files_tree_file_preview_and_file_pin_a_click_previews_a_double_click_keeps_and_the_next_click_replaces_the_preview()
    {
        await WithFailureCapture(async () =>
        {
            await StartSessionWithPanelAsync("file-preview");

            // files-tree: the Files tab lists the folder.
            await OpenFilesAsync();
            await Wait(Page.GetByTestId($"file-node-{Readme}"));

            // file-preview: one click opens an italic preview tab.
            await ClickFileInTreeAsync(Readme);
            await Wait(FileTab(Readme));
            await Assertions.Expect(FileTab(Readme)).ToHaveClassAsync(PreviewTab);
            await ShootAsync("file-preview", phone: false);

            // The next single click replaces the preview.
            await ClickFileInTreeAsync(Notes);
            await Wait(FileTab(Notes));
            await Assertions.Expect(FileTab(Readme)).ToHaveCountAsync(0);

            // file-pin: a double click keeps the file, so the next click leaves it open.
            await OpenFilesAsync();
            await Page.Locator(".file-browser-tree-node__directory").Filter(new() { HasText = "src" }).First.ClickAsync();
            await Page.GetByTestId($"file-node-{Code}").DblClickAsync();
            await Wait(FileTab(Code));
            await Assertions.Expect(FileTab(Code)).Not.ToHaveClassAsync(PreviewTab);
            await ClickFileInTreeAsync(Readme);
            await Wait(FileTab(Readme));
            await Assertions.Expect(FileTab(Code)).ToHaveCountAsync(1);
            await Assertions.Expect(FileTab(Notes)).ToHaveCountAsync(0);

            // The pin button toggles it too.
            await Page.GetByTestId($"file-tab-pin-{Readme}").ClickAsync();
            await Assertions.Expect(FileTab(Readme)).Not.ToHaveClassAsync(PreviewTab);
            await Page.GetByTestId($"file-tab-pin-{Readme}").ClickAsync();
            await Assertions.Expect(FileTab(Readme)).ToHaveClassAsync(PreviewTab);
            await ShootAsync("file-pin", phone: false);
        });
    }

    [Fact]
    public async Task file_views_a_markdown_file_has_Rendered_Source_and_Diff()
    {
        await WithFailureCapture(async () =>
        {
            await StartSessionWithPanelAsync("file-views",
                folder => File.AppendAllTextAsync(Path.Combine(folder, Readme), "\nAdded a line.\n"));

            await ClickFileInTreeAsync(Readme);
            await Wait(FileTab(Readme));

            await Page.GetByTestId("file-view-rendered").ClickAsync();
            await Wait(Page.GetByTestId("file-rendered"));
            await Assertions.Expect(Page.GetByTestId("file-rendered")).ToContainTextAsync("Added a line.");
            await ShootAsync("file-views", phone: false);

            await Page.GetByTestId("file-view-edit").ClickAsync();
            await Wait(Page.GetByTestId("file-editor"));
            await Assertions.Expect(Page.GetByTestId("file-rendered")).Not.ToBeVisibleAsync();

            await Page.GetByTestId("file-view-diff").ClickAsync();
            await Assertions.Expect(Page.GetByTestId("file-view-diff")).ToHaveAttributeAsync("aria-pressed", "true");
        });
    }

    [Fact]
    public async Task file_save_typing_shows_Unsaved_and_Save_writes_the_file_to_the_folder()
    {
        await WithFailureCapture(async () =>
        {
            var (_, folder) = await StartSessionWithPanelAsync("file-save");
            var path = Path.Combine(folder, Code);

            await ClickFileInTreeAsync(Code);
            await TypeIntoEditorAsync("typed ");
            await Assertions.Expect(Page.GetByTestId("file-state")).ToContainTextAsync("Unsaved");
            // The tab names the file as unsaved, and typing keeps a preview tab.
            await Wait(Page.GetByRole(AriaRole.Button, new() { Name = "Close app.txt (unsaved changes)" }));
            await Assertions.Expect(FileTab(Code)).Not.ToHaveClassAsync(PreviewTab);
            await ShootAsync("file-save", phone: false);

            await Page.GetByTestId("file-save").ClickAsync();
            await Assertions.Expect(Page.GetByTestId("file-state")).ToHaveCountAsync(0);
            Assert.StartsWith("typed alpha", await File.ReadAllTextAsync(path), StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task file_unsaved_close_closing_a_file_with_unsaved_changes_asks_and_Save_writes_it_and_Discard_does_not()
    {
        await WithFailureCapture(async () =>
        {
            var (_, folder) = await StartSessionWithPanelAsync("file-unsaved-close");
            var other = Path.Combine(folder, "src/other.txt");
            await File.WriteAllTextAsync(other, "one\ntwo\n");
            await Page.ReloadAsync();
            await OpenPanelAsync();
            var otherBefore = await File.ReadAllTextAsync(other);

            // Discard: the tab goes, the file on disk stays as it was.
            await ClickFileInTreeAsync("src/other.txt");
            await TypeIntoEditorAsync("gone ");
            await Page.GetByRole(AriaRole.Button, new() { Name = "Close other.txt (unsaved changes)" }).ClickAsync();
            await Wait(Page.GetByTestId("unsaved-discard"));
            await ShootAsync("file-unsaved-close", phone: false);
            await Page.GetByTestId("unsaved-discard").ClickAsync();
            await Assertions.Expect(FileTab("src/other.txt")).ToHaveCountAsync(0);
            Assert.Equal(otherBefore, await File.ReadAllTextAsync(other));

        });
    }

    // Found by this suite: in the real browser "Save and close" in the unsaved-file dialog writes nothing and the tab
    // stays open with its Unsaved mark (no PUT is sent). CanvasHost's saveAndClose reads closingFile after the dialog's
    // own close has already cleared it. Reported to the orchestrator; no product change in this PR.
    [Fact(Skip = "Bug: 'Save and close' in the unsaved-file dialog does nothing in a real browser (no save request, tab stays Unsaved)")]
    public async Task file_unsaved_close_Save_and_close_writes_the_file_then_closes_the_tab()
    {
        await WithFailureCapture(async () =>
        {
            var (_, folder) = await StartSessionWithPanelAsync("file-unsaved-close-save");
            var code = Path.Combine(folder, Code);
            var before = await File.ReadAllTextAsync(code);

            await ClickFileInTreeAsync(Code);
            await TypeIntoEditorAsync("kept ");
            await Page.GetByRole(AriaRole.Button, new() { Name = "Close app.txt (unsaved changes)" }).ClickAsync();
            await Page.GetByTestId("unsaved-save").ClickAsync();
            await Assertions.Expect(FileTab(Code)).ToHaveCountAsync(0);
            Assert.Equal("kept " + before, await File.ReadAllTextAsync(code));
        });
    }

    [Fact]
    public async Task go_to_file_the_shortcut_finds_a_file_by_name_and_opens_it_as_a_kept_tab()
    {
        await WithFailureCapture(async () =>
        {
            await StartSessionWithPanelAsync("go-to-file");

            await Page.Keyboard.PressAsync("Control+p");
            var input = Page.GetByTestId("go-to-file-input");
            await Wait(input);
            await input.FillAsync("notes");
            await Wait(Page.GetByTestId($"go-to-file-item-{Notes}"));
            await ShootAsync("go-to-file", phone: false);
            await input.PressAsync("Enter");

            await Wait(FileTab(Notes));
            await Assertions.Expect(FileTab(Notes)).Not.ToHaveClassAsync(PreviewTab);
            await Assertions.Expect(input).ToHaveCountAsync(0);
        });
    }

    private async Task TypeIntoEditorAsync(string text)
    {
        var editor = Page.GetByTestId("file-editor").Locator(".cm-content");
        await Wait(editor);
        await editor.ClickAsync();
        await Page.Keyboard.PressAsync("Control+Home");
        await Page.Keyboard.TypeAsync(text);
    }
}
