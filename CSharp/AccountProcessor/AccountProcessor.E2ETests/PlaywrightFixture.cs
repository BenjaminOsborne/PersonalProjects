using Microsoft.Playwright;
using NUnit.Framework;

namespace AccountProcessor.E2ETests;

/// <summary>
/// One browser for the whole run; each test gets a fresh context/page, and a fresh app host with its own temp model file.
/// Set HEADED=1 to watch the browser. Traces are saved for failed tests to the test output "playwright-traces" folder.
/// </summary>
[SetUpFixture]
public class PlaywrightFixture
{
    private static IPlaywright? _playwright;
    public static IBrowser Browser { get; private set; } = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        //Ensure the browser matching this Playwright version is installed (no-op if already present).
        //Saves a manual "playwright.ps1 install" step, e.g. when running from ReSharper / Test Explorer.
        var exitCode = Microsoft.Playwright.Program.Main(["install", "chromium"]);
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"Playwright browser install failed with exit code {exitCode}");
        }

        _playwright = await Playwright.CreateAsync();
        Browser = await _playwright.Chromium.LaunchAsync(new()
        {
            Headless = Environment.GetEnvironmentVariable("HEADED") != "1",
            SlowMo = Environment.GetEnvironmentVariable("HEADED") == "1" ? 250 : null,
        });
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        await Browser.DisposeAsync();
        _playwright?.Dispose();
    }
}

public abstract class E2ETestBase
{
    protected AppHost Host { get; private set; } = null!;
    protected string ModelPath { get; private set; } = null!;
    protected IBrowserContext Context { get; private set; } = null!;
    protected IPage Page { get; private set; } = null!;

    /// <summary> Blazor WASM boot + MudBlazor re-renders can be slow on a cold run </summary>
    protected const float TimeoutMs = 30_000;

    [SetUp]
    public async Task BaseSetUp()
    {
        ModelPath = Tests.Shared.CoopScenario.CopyModelToTempFile();
        Host = AppHost.Start(ModelPath);

        Context = await PlaywrightFixture.Browser.NewContextAsync(new() { BaseURL = Host.BaseUrl, AcceptDownloads = true });
        Context.SetDefaultTimeout(TimeoutMs);
        await Context.Tracing.StartAsync(new() { Screenshots = true, Snapshots = true });
        Page = await Context.NewPageAsync();
    }

    [TearDown]
    public async Task BaseTearDown()
    {
        var failed = TestContext.CurrentContext.Result.Outcome.Status == NUnit.Framework.Interfaces.TestStatus.Failed;
        var tracePath = failed
            ? Path.Combine(TestContext.CurrentContext.WorkDirectory, "playwright-traces", $"{TestContext.CurrentContext.Test.Name}.zip")
            : null;
        await Context.Tracing.StopAsync(new() { Path = tracePath });
        if (tracePath != null)
        {
            TestContext.AddTestAttachment(tracePath, "Playwright trace (open with: pwsh playwright.ps1 show-trace <file>)");
        }

        await Context.DisposeAsync();
        await Host.DisposeAsync();
        Directory.Delete(Path.GetDirectoryName(ModelPath)!, recursive: true);
    }
}
