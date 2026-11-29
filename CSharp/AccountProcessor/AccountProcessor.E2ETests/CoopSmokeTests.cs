using AccountProcessor.Core.Services;
using AccountProcessor.Tests;
using AccountProcessor.Tests.Shared;
using NUnit.Framework;
using static Microsoft.Playwright.Assertions;

namespace AccountProcessor.E2ETests;

/// <summary>
/// Browser smoke tests through the WebAssembly UI. Detailed behaviour is covered by the in-process tests
/// (AccountProcessor.Tests); these check the real UI wiring end-to-end.
/// </summary>
public class CoopSmokeTests : E2ETestBase
{
    [Test]
    public async Task App_loads_in_webassembly_mode_with_test_model()
    {
        var home = new HomePage(Page);

        await home.GotoAndWaitForWasmAsync();

        await Expect(Page.GetByText("[2] Categorise")).ToBeVisibleAsync(); //Only shown when the model file loads
    }

    [Test]
    public async Task Coop_csv_full_flow_match_all_transactions_and_export()
    {
        var home = new HomePage(Page);
        await home.GotoAndWaitForWasmAsync();

        //[1] Upload Co-op CSV -> converted, loaded and categorised against the test model
        await home.UploadCoopCsvAsync(CoopScenario.CsvPath);

        foreach (var (description, category, section) in CoopScenario.PreMatched)
        {
            await Expect(home.MatchedRow(description)).ToContainTextAsync($"{category.Name}: {section}");
        }
        await Expect(home.UnMatchedRows).ToHaveCountAsync(CoopScenario.NewMatches.Length);
        await Expect(home.MatchedTable).Not.ToContainTextAsync("Wed 30/09", new() { Timeout = 1_000 }); //September transaction excluded

        //[2] Add matches for each unmatched transaction
        foreach (var newMatch in CoopScenario.NewMatches)
        {
            await home.AddMatchAsync(newMatch);
        }
        await Expect(home.UnMatchedTable).ToHaveCountAsync(0); //Table hidden once nothing unmatched
        foreach (var newMatch in CoopScenario.NewMatches)
        {
            await Expect(home.MatchedRow(newMatch.TransactionDescription)).ToContainTextAsync(newMatch.SectionDisplay);
        }

        //[3] Export and check every transaction is in the right section of the xlsx
        var xlsx = await home.ExportCategorisedAsync();
        CoopScenario.AssertExportAfterAllMatched(CategorisedExcelReader.Read(xlsx));

        //New matches persisted to the model file
        var persisted = ModelPersistence.LoadModel(ModelPath);
        Assert.That(persisted.MatchesFor("Online").Select(x => x.Pattern), Is.EquivalentTo(new[] { "Vinted", "EDEN*" }));
        Assert.That(persisted.MatchesFor("Manual").Single().ExactDate, Is.EqualTo(new DateOnly(2026, 10, 20)));
    }
}
