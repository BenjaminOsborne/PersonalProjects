using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using NUnit.Framework;
using static Microsoft.Playwright.Assertions;

namespace App.Tests;

/// <summary>
/// <c>NavigationLock</c> with <c>ConfirmExternalNavigation="true"</c> stays on after the page leaves it, once the
/// circuit has been paused and resumed.
/// </summary>
/// <remarks>
/// The page at "/" has a <c>NavigationLock</c> with <c>ConfirmExternalNavigation="true"</c>. The page at "/no-lock" has
/// none. Going from one to the other disposes the lock, which should stop the browser asking "Leave site?".
/// <para>
/// Without a pause, it does. With <c>Blazor.pauseCircuit()</c> and <c>Blazor.resumeCircuit()</c> first, as happens to
/// every page on a server when it shuts down, it does not: the browser asks on every page until the tab is reloaded.
/// </para>
/// <para>
/// In <c>blazor.web.js</c>, <c>enableNavigationPrompt(id)</c> and <c>disableNavigationPrompt(id)</c> keep each lock's id
/// in one <c>Set</c> for the life of the tab, and keep the <c>beforeunload</c> listener while the set is not empty.
/// <c>NavigationLock</c> makes a new id for each instance. The resumed circuit renders a new <c>NavigationLock</c>,
/// which adds a new id, and disposes it later, which removes that id. The id the paused circuit added is never removed,
/// as that circuit has gone.
/// </para>
/// </remarks>
public class NavigationLockResumeTests
{
    private static IPlaywright? _playwright;
    private static IBrowser? _browser;

    [OneTimeSetUp]
    public async Task LaunchBrowserAsync()
    {
        // Downloads the Chromium this version of Microsoft.Playwright needs, the first time only
        Assert.That(Microsoft.Playwright.Program.Main(["install", "chromium", "--only-shell"]), Is.Zero);
        _playwright = await Playwright.CreateAsync();
        _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
    }

    [OneTimeTearDown]
    public async Task CloseBrowserAsync()
    {
        if (_browser is not null)
        {
            await _browser.CloseAsync();
        }
        _playwright?.Dispose();
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task LeavingThePageWithTheLock_StopsTheBrowserAskingBeforeLeavingAsync(
        [Values(false, true)] bool pauseAndResume
    )
    {
        await using var factory = new WebApplicationFactory<Program>();
        factory.UseKestrel(port: 0);
        factory.StartServer();
        var address = factory
            .Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.First();
        await using var context = await _browser!.NewContextAsync(new BrowserNewContextOptions { BaseURL = address });
        var page = await context.NewPageAsync();

        await page.GotoAsync("/");
        var render = await _WaitUntilInteractiveAsync(page);
        Assert.That(await _BrowserAsksBeforeLeavingAsync(page), Is.True, "The lock should ask on its own page");

        if (pauseAndResume)
        {
            Assert.That(await page.EvaluateAsync<bool>("() => Blazor.pauseCircuit()"), Is.True, "It should pause");
            Assert.That(await page.EvaluateAsync<bool>("() => Blazor.resumeCircuit()"), Is.True, "It should resume");
            // The resumed circuit renders the page, and its NavigationLock, again
            await Expect(page.Locator("#interactive")).Not.ToHaveAttributeAsync("data-render", render);
            await _WaitUntilInteractiveAsync(page);
        }

        await page.GetByRole(AriaRole.Link, new() { Name = "Go to a page with no NavigationLock" }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "A page with no NavigationLock" }))
            .ToBeVisibleAsync();

        // The lock's disposal is sent to the browser after the page has gone, so allow it a moment
        Assert.That(
            async () => await _BrowserAsksBeforeLeavingAsync(page),
            Is.False.After(5).Seconds.PollEvery(100).MilliSeconds,
            "With no NavigationLock on the page, closing or reloading the tab should not ask"
        );
    }

    /// <returns> The page's render key, once it is interactive. </returns>
    private static async Task<string> _WaitUntilInteractiveAsync(IPage page)
    {
        var interactive = page.Locator("#interactive");
        await Expect(interactive).ToHaveTextAsync("Interactive");
        return (await interactive.GetAttributeAsync("data-render"))!;
    }

    /// <summary>
    /// Whether the browser would ask "Leave site?" on closing or reloading the tab: whether a listener cancels the
    /// <c>beforeunload</c> event. Raised here rather than by a real reload, so the answer does not depend on how a
    /// headless browser handles the dialog.
    /// </summary>
    private static Task<bool> _BrowserAsksBeforeLeavingAsync(IPage page) =>
        page.EvaluateAsync<bool>(
            """
            () => {
                const event = new Event("beforeunload", { cancelable: true });
                window.dispatchEvent(event);
                return event.defaultPrevented;
            }
            """
        );
}
