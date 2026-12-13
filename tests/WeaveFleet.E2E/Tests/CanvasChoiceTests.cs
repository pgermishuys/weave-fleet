using System.Text.RegularExpressions;
using Microsoft.Playwright;
using WeaveFleet.E2E.Infrastructure;
using static WeaveFleet.E2E.Tests.CanvasPageTests;

namespace WeaveFleet.E2E.Tests;

/// <summary>
/// Choose on a page: the scripted agent calls <c>fleet_page_show</c> with <c>waitForChoice</c> and keeps asking for the
/// pick, as a harness's plugin does, while the user picks on the page and sends from Fleet's bar
/// (<c>choice-bar</c>, <c>choice-server</c>, <c>choice-dock</c>).
/// </summary>
[Trait("Category", "E2E")]
public sealed class CanvasChoiceTests : CanvasE2ETestBase,
    IClassFixture<FleetWebApplicationFactory>,
    IClassFixture<PlaywrightFixture>
{
    private const string Picker = """
        <button id="pick" onclick="parent.postMessage({type:'fleet:page-choice',value:'b',summary:'Option B'},'*')">Pick option B</button>
        """;

    public CanvasChoiceTests(FleetWebApplicationFactory factory, PlaywrightFixture playwright)
        : base(factory, playwright) { }

    private async Task StartWaitingAsync(string title)
    {
        var folder = NewFolder();
        var page = WritePage(folder, "options.html", "Options", Picker);
        ConfigureScenario(b => b.WithFleetToolCall("fleet_page_show", Args(new { path = page, title = "Options", placement = "tab", waitForChoice = true })));
        await CreateSessionAsync(title, folder);
        await SendPromptAsync("Which option?");
    }

    [Fact]
    public async Task choice_bar_waits_proposes_what_the_page_picked_and_sends_it_from_the_bar()
    {
        await WithFailureCapture(async () =>
        {
            await StartWaitingAsync("Choice bar");

            var bar = Page.GetByTestId("page-choice-bar");
            await Assertions.Expect(bar).ToContainTextAsync("The agent is waiting for your pick.", new() { Timeout = 30_000 });
            await Assertions.Expect(Page.GetByTestId("page-choice-send")).ToBeDisabledAsync();
            await ShootAsync("choice-bar");

            // The page only proposes; the bar sends.
            await Page.FrameLocator("iframe.page-canvas__frame").Locator("#pick").ClickAsync();
            await Assertions.Expect(bar).ToContainTextAsync("You picked Option B");
            await Page.GetByTestId("page-choice-send").ClickAsync();
            await Assertions.Expect(bar).ToContainTextAsync("Sent: Option B", new() { Timeout = 15_000 });
            await ShootAsync("choice-bar-sent");
        });
    }

    [Fact]
    public async Task choice_server_hands_the_pick_to_the_waiting_tool_call_and_ends_the_wait()
    {
        await WithFailureCapture(async () =>
        {
            await StartWaitingAsync("Choice server");

            // While it waits, the turn is busy: the call hasn't answered.
            await Assertions.Expect(Page.GetByTestId("page-choice-bar")).ToContainTextAsync("waiting for your pick", new() { Timeout = 30_000 });
            await Assertions.Expect(Page.GetByTestId("session-status-indicator")).ToHaveAttributeAsync("data-status", "waiting", new() { Timeout = 30_000 });

            await Page.FrameLocator("iframe.page-canvas__frame").Locator("#pick").ClickAsync();
            await Page.GetByTestId("page-choice-send").ClickAsync();

            // The wait round returned the pick to the call, which finished, and the turn ended.
            await ExpectTurnIdleAsync(30_000);
            await Assertions.Expect(Page.GetByTestId("activity-stream")).ToContainTextAsync("Option B");
            await Assertions.Expect(Page.GetByTestId("page-pick-card")).ToHaveCountAsync(0);
            await ShootAsync("choice-server", phone: false);
        });
    }

    [Fact]
    public async Task choice_dock_card_says_the_agent_waits_and_brings_the_page_forward()
    {
        await WithFailureCapture(async () =>
        {
            await StartWaitingAsync("Choice dock");

            var card = Page.GetByTestId("page-pick-card");
            await Assertions.Expect(card).ToBeVisibleAsync(new() { Timeout = 30_000 });
            await Assertions.Expect(card).ToContainTextAsync("Pick on the page");
            await Assertions.Expect(card).ToContainTextAsync("Options");

            // Another tab in front, then the card's button brings the page back.
            await Tab("Files").ClickAsync();
            await Assertions.Expect(Page.FrameLocator("iframe.page-canvas__frame").Locator("#pick")).ToHaveCountAsync(0);
            await Page.GetByTestId("page-pick-open").ClickAsync();
            await Assertions.Expect(Page.FrameLocator("iframe.page-canvas__frame").Locator("#pick")).ToBeVisibleAsync();
            await ShootAsync("choice-dock");
        });
    }
}
