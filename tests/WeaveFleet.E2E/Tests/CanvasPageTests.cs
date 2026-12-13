using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using WeaveFleet.E2E.Infrastructure;

namespace WeaveFleet.E2E.Tests;

/// <summary>
/// Page canvases, through the agent's real <c>fleet_page_show</c>: the scripted agent calls the tool, Fleet copies the page,
/// opens the tab (or shows it in the conversation) and the browser draws it. Capability ids come from the canvas inventory
/// (<c>tool-page-show</c>, <c>page-frame</c>, <c>page-bar</c>, <c>page-reload</c>, <c>page-inline</c>).
/// </summary>
[Trait("Category", "E2E")]
public sealed class CanvasPageTests : CanvasE2ETestBase,
    IClassFixture<FleetWebApplicationFactory>,
    IClassFixture<PlaywrightFixture>
{
    public CanvasPageTests(FleetWebApplicationFactory factory, PlaywrightFixture playwright)
        : base(factory, playwright) { }

    internal static string Args(object value) => JsonSerializer.Serialize(value);

    [Fact]
    public async Task tool_page_show_opens_a_page_tab_and_a_tool_card()
    {
        await WithFailureCapture(async () =>
        {
            var folder = NewFolder();
            var page = WritePage(folder, "mockup.html", "Pricing mockup");
            ConfigureScenario(b => b.WithFleetToolCall("fleet_page_show", Args(new { path = page, title = "Pricing mockup", placement = "tab" })));

            await CreateSessionAsync("Show a page", folder);
            await SendPromptAsync("Show me the mockup");

            // The call went through Fleet's bridge: the tab is Fleet's, and the card says what Fleet answered.
            await Assertions.Expect(Tab("Pricing mockup")).ToBeVisibleAsync(new() { Timeout = 30_000 });
            await Assertions.Expect(Page.GetByTestId("activity-stream")).ToContainTextAsync("Pricing mockup", new() { Timeout = 30_000 });
            await ExpectTurnIdleAsync();
            await ShootAsync("tool-page-show");
        });
    }

    [Fact]
    public async Task page_frame_draws_the_page_in_a_sandboxed_frame_served_by_fleet()
    {
        await WithFailureCapture(async () =>
        {
            var folder = NewFolder();
            var page = WritePage(folder, "mockup.html", "Pricing mockup");
            ConfigureScenario(b => b.WithFleetToolCall("fleet_page_show", Args(new { path = page, title = "Pricing mockup", placement = "tab" })));

            await CreateSessionAsync("Page frame", folder);
            await SendPromptAsync("Show me the mockup");

            var frame = Page.Locator("iframe.page-canvas__frame");
            await Assertions.Expect(frame).ToBeVisibleAsync(new() { Timeout = 30_000 });
            await Assertions.Expect(frame).ToHaveAttributeAsync("src", new Regex(@"/pages/[^/]+/mockup\.html"));
            await Assertions.Expect(frame).ToHaveAttributeAsync("sandbox", new Regex("allow-scripts"));
            await Assertions.Expect(Page.FrameLocator("iframe.page-canvas__frame").Locator("#heading")).ToHaveTextAsync("Pricing mockup");
            await ShootAsync("page-frame");
        });
    }

    [Fact]
    public async Task page_bar_names_the_file_and_opens_it_in_a_new_tab()
    {
        await WithFailureCapture(async () =>
        {
            var folder = NewFolder();
            var page = WritePage(folder, "mockup.html", "Pricing mockup");
            ConfigureScenario(b => b.WithFleetToolCall("fleet_page_show", Args(new { path = page, title = "Pricing mockup", placement = "tab" })));

            await CreateSessionAsync("Page bar", folder);
            await SendPromptAsync("Show me the mockup");

            await Assertions.Expect(Page.Locator(".page-canvas__file")).ToHaveTextAsync("mockup.html", new() { Timeout = 30_000 });
            await Assertions.Expect(Page.Locator(".page-canvas__path")).ToContainTextAsync(page);

            var popup = await Page.RunAndWaitForPopupAsync(() => Page.GetByRole(AriaRole.Button, new() { Name = "Open in a new tab" }).ClickAsync());
            await Assertions.Expect(popup).ToHaveURLAsync(new Regex(@"/pages/[^/]+/mockup\.html"));
            await popup.CloseAsync();
            await ShootAsync("page-bar");
        });
    }

    [Fact]
    public async Task page_reload_showing_the_same_file_again_reloads_the_tab_in_place()
    {
        await WithFailureCapture(async () =>
        {
            var folder = NewFolder();
            var page = WritePage(folder, "mockup.html", "Version one");
            var args = Args(new { path = page, title = "Pricing mockup", placement = "tab" });
            ConfigureScenario(b => b.WithFleetToolCall("fleet_page_show", args).WithFleetToolCall("fleet_page_show", args));

            await CreateSessionAsync("Page reload", folder);
            await SendPromptAsync("Show me the mockup");
            var heading = Page.FrameLocator("iframe.page-canvas__frame").Locator("#heading");
            await Assertions.Expect(heading).ToHaveTextAsync("Version one", new() { Timeout = 30_000 });
            await ExpectTurnIdleAsync();

            // The agent edits the file and shows it again: same tab, new copy, the frame reloads.
            WritePage(folder, "mockup.html", "Version two");
            await SendPromptAsync("Show it again");
            await Assertions.Expect(heading).ToHaveTextAsync("Version two", new() { Timeout = 30_000 });
            await Assertions.Expect(Tabs.GetByRole(AriaRole.Tab, new() { NameRegex = new Regex("^Pricing mockup") })).ToHaveCountAsync(1);
            await ShootAsync("page-reload");
        });
    }

    [Fact]
    public async Task page_inline_shows_a_conversation_page_under_the_call_and_no_tab()
    {
        await WithFailureCapture(async () =>
        {
            var folder = NewFolder();
            var page = WritePage(folder, "sketch.html", "Inline sketch");
            ConfigureScenario(b => b.WithFleetToolCall("fleet_page_show", Args(new { path = page, title = "Inline sketch", placement = "conversation" })));

            await CreateSessionAsync("Inline page", folder);
            await SendPromptAsync("Sketch it");

            var inline = Page.GetByTestId("conversation-page");
            await Assertions.Expect(inline).ToBeVisibleAsync(new() { Timeout = 30_000 });
            await Assertions.Expect(inline.FrameLocator("iframe").Locator("#heading")).ToHaveTextAsync("Inline sketch");
            await Assertions.Expect(Tabs.GetByRole(AriaRole.Tab, new() { NameRegex = new Regex("^Inline sketch") })).ToHaveCountAsync(0);
            await ShootAsync("page-inline");
        });
    }
}
