using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace WeaveFleet.E2E.Infrastructure;

public static class PageUrlExtensions
{
    /// <summary>
    /// Wait until the page's URL matches <paramref name="url"/>, for a client-side route change (router.push) that a
    /// click has just started. Use this instead of <c>IPage.WaitForURLAsync</c> there.
    /// </summary>
    /// <remarks>
    /// Playwright .NET's <c>WaitForURLAsync</c> reads the client's cached URL and, if that doesn't match yet, starts
    /// listening for the next navigation. A route change processed in between is missed, and the wait runs to its
    /// timeout with the page already at the URL (main run 49249592001, QueuedFollowUpTests: the app navigated to the
    /// new session ~40 ms after "Start without a message"; the wait timed out after 30 s on that very page). The web-first
    /// assertion polls the page's URL in the browser, so it can't miss it.
    /// </remarks>
    public static Task WaitForRouteAsync(this IPage page, Regex url, float timeoutMs)
        => Assertions.Expect(page).ToHaveURLAsync(url, new PageAssertionsToHaveURLOptions { Timeout = timeoutMs });
}
