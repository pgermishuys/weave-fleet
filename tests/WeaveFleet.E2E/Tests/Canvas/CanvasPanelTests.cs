using Microsoft.Playwright;
using WeaveFleet.E2E.Infrastructure;

namespace WeaveFleet.E2E.Tests.Canvas;

/// <summary>
/// Canvas engine proof, panel host and launcher: one capability per test, its inventory id first in the name.
/// Screenshots go to <c>canvas-e2e-screens</c>.
/// </summary>
[Trait("Category", "E2E")]
public sealed class CanvasPanelTests : CanvasPanelTestBase,
    IClassFixture<FleetWebApplicationFactory>,
    IClassFixture<PlaywrightFixture>
{
    public CanvasPanelTests(FleetWebApplicationFactory factory, PlaywrightFixture playwright)
        : base(factory, playwright) { }

    private static readonly string[] Pickable = ["Context", "Progress", "Turns", "Agents"];
    private static readonly string[] Launchable = [.. Pickable, "Browser…"];

    [Fact]
    public async Task host_default_a_session_starts_with_Changes_and_Files_and_Changes_active()
    {
        await WithFailureCapture(async () =>
        {
            await StartSessionWithPanelAsync("host-default");

            await Assertions.Expect(TabButtons).ToHaveCountAsync(2);
            await Assertions.Expect(TabButtons.Nth(0)).ToContainTextAsync("Changes");
            await Assertions.Expect(TabButtons.Nth(1)).ToContainTextAsync("Files");
            await Assertions.Expect(Tab("Changes")).ToHaveAttributeAsync("aria-selected", "true");
            await Assertions.Expect(Tab("Files")).ToHaveAttributeAsync("aria-selected", "false");

            await ShootAsync("host-default", phone: false);
        });
    }

    [Fact]
    public async Task host_activate_clicking_a_tab_shows_its_canvas()
    {
        await WithFailureCapture(async () =>
        {
            await StartSessionWithPanelAsync("host-activate");

            await Tab("Files").ClickAsync();
            await Assertions.Expect(Tab("Files")).ToHaveAttributeAsync("aria-selected", "true");
            await Assertions.Expect(Tab("Changes")).ToHaveAttributeAsync("aria-selected", "false");
            await Wait(Page.Locator(".file-browser-panel"));

            await Tab("Changes").ClickAsync();
            await Assertions.Expect(Tab("Changes")).ToHaveAttributeAsync("aria-selected", "true");
            await Assertions.Expect(Page.Locator(".file-browser-panel")).ToHaveCountAsync(0);

            await ShootAsync("host-activate", phone: false);
        });
    }

    [Fact]
    public async Task host_keys_arrows_Home_End_and_Delete_move_and_close_tabs()
    {
        await WithFailureCapture(async () =>
        {
            await StartSessionWithPanelAsync("host-keys");
            await OpenFromPickerAsync("Turns");
            await Assertions.Expect(Tab("Turns")).ToHaveAttributeAsync("aria-selected", "true");

            await Tab("Turns").PressAsync("Home");
            await Assertions.Expect(Tab("Changes")).ToHaveAttributeAsync("aria-selected", "true");
            await Page.Keyboard.PressAsync("ArrowRight");
            await Assertions.Expect(Tab("Files")).ToHaveAttributeAsync("aria-selected", "true");
            await Page.Keyboard.PressAsync("ArrowLeft");
            await Assertions.Expect(Tab("Changes")).ToHaveAttributeAsync("aria-selected", "true");
            await Page.Keyboard.PressAsync("End");
            await Assertions.Expect(Tab("Turns")).ToHaveAttributeAsync("aria-selected", "true");

            await Page.Keyboard.PressAsync("Delete");
            await Assertions.Expect(TabButtons).ToHaveCountAsync(2);
            await Assertions.Expect(Tab("Files")).ToHaveAttributeAsync("aria-selected", "true");

            // Changes is fixed: Delete on it closes nothing.
            await Tab("Changes").ClickAsync();
            await Page.Keyboard.PressAsync("Delete");
            await Assertions.Expect(TabButtons).ToHaveCountAsync(2);

            await ShootAsync("host-keys", phone: false);
        });
    }

    [Fact]
    public async Task host_close_the_x_and_middle_click_close_and_the_left_neighbour_takes_over()
    {
        await WithFailureCapture(async () =>
        {
            await StartSessionWithPanelAsync("host-close");
            await OpenFromPickerAsync("Turns");
            await OpenFromPickerAsync("Context");
            await Assertions.Expect(Tab("Context")).ToHaveAttributeAsync("aria-selected", "true");

            // Changes has no close button.
            await Assertions.Expect(Tab("Changes").GetByRole(AriaRole.Button, new() { Name = "Close Changes" })).ToHaveCountAsync(0);

            // The x on the active tab: the tab to its left becomes active.
            var before = await TabButtons.AllTextContentsAsync();
            var index = before.ToList().FindIndex(text => text.Contains("Context", StringComparison.Ordinal));
            await Page.GetByRole(AriaRole.Button, new() { Name = "Close Context" }).ClickAsync();
            await Assertions.Expect(Tab("Context")).ToHaveCountAsync(0);
            await Assertions.Expect(TabButtons.Nth(index - 1)).ToHaveAttributeAsync("aria-selected", "true");

            // Middle click closes any tab, active or not.
            await Tab("Files").ClickAsync();
            await Tab("Turns").ClickAsync(new() { Button = MouseButton.Middle });
            await Assertions.Expect(Tab("Turns")).ToHaveCountAsync(0);
            await Assertions.Expect(Tab("Files")).ToHaveAttributeAsync("aria-selected", "true");

            await ShootAsync("host-close", phone: false);
        });
    }

    [Fact]
    public async Task launch_empty_panel_with_nothing_to_show_the_panel_is_a_launcher()
    {
        await WithFailureCapture(async () =>
        {
            await StartSessionWithPanelAsync("launch-empty-panel");

            await Wait(Page.GetByTestId("canvas-launcher"));
            foreach (var label in Launchable)
                await Assertions.Expect(Page.GetByTestId("canvas-launcher").GetByRole(AriaRole.Button, new() { Name = label })).ToBeVisibleAsync();

            await ShootAsync("launch-empty-panel", phone: false);
        });
    }

    [Fact]
    public async Task launch_plus_the_menu_lists_the_built_in_canvases_and_opens_Context_Progress_Turns_and_Agents()
    {
        await WithFailureCapture(async () =>
        {
            await StartSessionWithPanelAsync("launch-plus");

            await PickerOpener.ClickAsync();
            await Wait(Page.GetByText("Built in", new() { Exact = true }));
            foreach (var label in Launchable)
                await Assertions.Expect(Page.GetByRole(AriaRole.Menuitem, new() { Name = label })).ToBeVisibleAsync();
            await ShootAsync("launch-plus", phone: false);
            await Page.Keyboard.PressAsync("Escape");

            foreach (var label in Pickable)
            {
                await OpenFromPickerAsync(label);
                await Assertions.Expect(Tab(label)).ToHaveAttributeAsync("aria-selected", "true");
            }
            await Assertions.Expect(Page.GetByRole(AriaRole.Tabpanel)).ToBeVisibleAsync();
        });
    }

    [Fact]
    public async Task host_widen_the_widen_button_toggles_the_panel_and_the_choice_survives_a_reload()
    {
        await WithFailureCapture(async () =>
        {
            await StartSessionWithPanelAsync("host-widen");
            var panel = Page.Locator(".canvas-host");
            var normal = (await panel.BoundingBoxAsync())!.Width;

            await Page.GetByRole(AriaRole.Button, new() { Name = "Widen canvas" }).ClickAsync();
            await Assertions.Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Narrow canvas" })).ToHaveAttributeAsync("aria-pressed", "true");
            await WaitWiderThanAsync(normal + 50);
            await ShootAsync("host-widen", phone: false);

            await Page.ReloadAsync();
            await OpenPanelAsync();
            await Assertions.Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Narrow canvas" })).ToBeVisibleAsync();
            await WaitWiderThanAsync(normal + 50);
        });
    }

    private async Task OpenFromPickerAsync(string label)
    {
        await PickerOpener.ClickAsync();
        await Page.GetByRole(AriaRole.Menuitem, new() { Name = label }).ClickAsync();
        await Wait(Tab(label));
    }

    private async Task WaitWiderThanAsync(double width)
        => await Page.WaitForFunctionAsync("min => document.querySelector('.canvas-host').getBoundingClientRect().width > min", width);
}
