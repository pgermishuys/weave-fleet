using Microsoft.Playwright;
using WeaveFleet.E2E.Infrastructure;

namespace WeaveFleet.E2E.Tests.Canvas;

/// <summary>Canvas engine proof, Changes review and the panel's layout: one capability per test, its inventory id first in the name.</summary>
[Trait("Category", "E2E")]
public sealed class CanvasChangesAndLayoutTests : CanvasPanelTestBase,
    IClassFixture<FleetWebApplicationFactory>,
    IClassFixture<PlaywrightFixture>
{
    public CanvasChangesAndLayoutTests(FleetWebApplicationFactory factory, PlaywrightFixture playwright)
        : base(factory, playwright) { }

    private static Task EditReadmeAsync(string folder)
        => File.AppendAllTextAsync(Path.Combine(folder, Readme), "\nOpening hours: 9 to 5.\n");

    [Fact]
    public async Task changes_states_changes_review_mode_and_changes_to_file_an_edited_file_is_listed_widens_the_panel_and_opens_as_a_file_tab()
    {
        await WithFailureCapture(async () =>
        {
            await Page.SetViewportSizeAsync(1600, 900);
            await StartSessionWithPanelAsync("changes", EditReadmeAsync);

            // changes-states: the tab counts the change and the canvas shows the file's diff.
            await Assertions.Expect(Tab("Changes").Locator(".canvas-tab__count")).ToHaveTextAsync("1");
            await Wait(Page.GetByTestId("changes-review"));
            await Assertions.Expect(Page.GetByTestId("review-file")).ToHaveCountAsync(1);
            await Assertions.Expect(Page.GetByTestId("review-file")).ToContainTextAsync(Readme);
            await Assertions.Expect(Page.GetByTestId("review-line").Filter(new() { HasText = "Opening hours" })).ToHaveCountAsync(1);

            // changes-review-mode: coming back to Changes from another tab makes room to review (about 60%).
            var panel = Page.Locator("aside.right-panel");
            await Tab("Files").ClickAsync();
            await Page.WaitForFunctionAsync("() => document.querySelector('aside.right-panel').getBoundingClientRect().width < 500", null, new() { PollingInterval = 100 });
            var normal = (await panel.BoundingBoxAsync())!.Width;
            await Tab("Changes").ClickAsync();
            await WaitWiderThanAsync(normal + 100);
            await ShootAsync("changes-review-mode", phone: false);
            await ShootAsync("changes-states", phone: false);

            // changes-to-file: Open file turns the diff into the file's own tab.
            await Page.Locator(".rfile__head").First.HoverAsync();
            await Page.GetByTestId("review-open-file").First.ClickAsync();
            await Wait(FileTab(Readme));
            await Assertions.Expect(FileTab(Readme)).ToHaveAttributeAsync("aria-selected", "true");
            await ShootAsync("changes-to-file", phone: false);
        });
    }

    [Fact]
    public async Task changes_states_a_clean_folder_says_there_are_no_changes()
    {
        await WithFailureCapture(async () =>
        {
            await StartSessionWithPanelAsync("changes-empty");
            await Tab("Files").ClickAsync();
            await Tab("Changes").ClickAsync();
            await Assertions.Expect(Tab("Changes").Locator(".canvas-tab__count")).ToHaveCountAsync(0);
            await Assertions.Expect(Page.GetByTestId("changes-review")).ToHaveCountAsync(0);
        });
    }

    [Fact]
    public async Task layout_sheet_on_a_phone_the_panel_is_a_closed_sheet_the_header_button_opens_and_navigating_closes()
    {
        await WithFailureCapture(async () =>
        {
            await StartSessionWithPanelAsync("layout-sheet");

            await Page.SetViewportSizeAsync(390, 844);
            await Page.ReloadAsync();
            await Wait(PanelButton);
            await Assertions.Expect(PanelButton).ToHaveAttributeAsync("aria-expanded", "false");
            await Assertions.Expect(Tabs).ToHaveCountAsync(0);

            await PanelButton.ClickAsync();
            await Assertions.Expect(PanelButton).ToHaveAttributeAsync("aria-expanded", "true");
            await Wait(Tabs);
            // The sheet fills the screen, so there is no Widen button.
            await Assertions.Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Widen canvas" })).ToHaveCountAsync(0);
            // The sheet slides in: shoot it once nothing on the page is animating.
            await Page.WaitForFunctionAsync("() => document.getAnimations().every(a => a.playState !== 'running')", null, new() { PollingInterval = 100 });
            await Page.ScreenshotAsync(new() { Path = Path.Combine(ScreensDirectory, "layout-sheet-phone.png") });

            // Leaving the page closes the sheet: go to another page as the router sees a navigation and back, and it is closed.
            var sessionPath = new Uri(Page.Url).AbsolutePath;
            await Page.EvaluateAsync("(() => { history.pushState({}, '', '/'); window.dispatchEvent(new PopStateEvent('popstate')); })()");
            await Page.WaitForFunctionAsync("p => location.pathname !== p", sessionPath, new() { PollingInterval = 100 });
            await Page.EvaluateAsync("history.back()");
            await Page.WaitForFunctionAsync("p => location.pathname === p", sessionPath, new() { PollingInterval = 100 });
            await Wait(PanelButton);
            await Assertions.Expect(PanelButton).ToHaveAttributeAsync("aria-expanded", "false");
        });
    }

    [Fact]
    public async Task layout_gutter_dragging_the_gutter_resizes_the_panel_and_the_width_is_kept()
    {
        await WithFailureCapture(async () =>
        {
            await Page.SetViewportSizeAsync(1600, 900);
            await StartSessionWithPanelAsync("layout-gutter");
            var panel = Page.Locator("aside.right-panel");
            var before = (await panel.BoundingBoxAsync())!.Width;

            var gutter = Page.Locator(".workspace-sheet .resize-gutter");
            var box = (await gutter.BoundingBoxAsync())!;
            var x = box.X + box.Width / 2;
            var y = box.Y + 200;
            await Page.Mouse.MoveAsync(x, y);
            await Page.Mouse.DownAsync();
            await Page.Mouse.MoveAsync(x - 120, y, new() { Steps = 8 });
            await Page.Mouse.UpAsync();

            await WaitWiderThanAsync(before + 80);
            var after = (await panel.BoundingBoxAsync())!.Width;
            await ShootAsync("layout-gutter", phone: false);

            // Kept: closing and reopening the panel, and switching tabs, leave the dragged width alone.
            await PanelButton.ClickAsync();
            await Assertions.Expect(panel).ToHaveCountAsync(0);
            await PanelButton.ClickAsync();
            await Tab("Files").ClickAsync();
            Assert.InRange((await panel.BoundingBoxAsync())!.Width, after - 2, after + 2);
        });
    }

    private async Task WaitWiderThanAsync(double width)
        => await Page.WaitForFunctionAsync("min => document.querySelector('aside.right-panel').getBoundingClientRect().width > min", width, new() { PollingInterval = 100 });
}
