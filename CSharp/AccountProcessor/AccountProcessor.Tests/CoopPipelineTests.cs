using AccountProcessor.Core.Services;
using AccountProcessor.Tests.Shared;
using NUnit.Framework;

namespace AccountProcessor.Tests;

/// <summary>
/// In-process (no browser) run of the full flow against TestData files:
/// Co-op CSV -> extracted xlsx -> load transactions -> categorise -> add matches -> export categorised xlsx.
/// Uses a temp copy of TestMatchModel.json via <see cref="FileModelStore"/>, so also covers model persistence.
/// </summary>
public class CoopPipelineTests
{
    private string _modelPath = null!;

    [SetUp]
    public void SetUp() => _modelPath = CoopScenario.CopyModelToTempFile();

    [TearDown]
    public void TearDown() => Directory.Delete(Path.GetDirectoryName(_modelPath)!, recursive: true);

    /// <summary> New instances per "request", mirroring the Scoped services in the app </summary>
    private ExcelFileHandler NewHandler() => new(NewCategoriser());
    private TransactionCategoriser NewCategoriser() => new(new FileModelStore(_modelPath), new AccountProcessor.Core.Wallet.NoWalletPaymentStore());

    private async Task<CategoriseRequest> LoadRequestAsync()
    {
        await using var csv = File.OpenRead(CoopScenario.CsvPath);
        var extracted = await NewHandler().CoopBank_ExtractCsvTransactionsToExcel(csv);
        Assert.That(extracted.IsSuccess, Is.True, extracted.Error);

        var loaded = await NewHandler().LoadTransactionsFromExcel(new MemoryStream(extracted.Result!));
        Assert.That(loaded.IsSuccess, Is.True, loaded.Error);
        return new CategoriseRequest(loaded.Result, CoopScenario.Month);
    }

    private async Task<ExportedSummary> ExportAsync(CategoriseRequest request)
    {
        var export = await NewHandler().ExportCategorisedTransactionsToExcel(request);
        Assert.That(export.IsSuccess, Is.True, export.Error);
        return CategorisedExcelReader.Read(export.Result!);
    }

    [Test]
    public async Task Coop_csv_is_extracted_in_ascending_date_order_with_signed_amounts()
    {
        var request = await LoadRequestAsync();
        var transactions = request.Transactions;

        Assert.That(transactions, Has.Length.EqualTo(9));
        Assert.That(transactions.Select(x => x.Date), Is.Ordered);
        Assert.That(transactions[0], Is.EqualTo(new Transaction(new(2026, 9, 30), "TESCO STORES 1234", -20m)));
        Assert.That(transactions.Single(x => x.Description == "ACME LTD SALARY").Amount, Is.EqualTo(2500m));
        Assert.That(transactions.Single(x => x.Description == "Vinted").Amount, Is.EqualTo(-6.37m));
    }

    [Test]
    public async Task Coop_csv_with_balance_mismatch_is_rejected()
    {
        var lines = await File.ReadAllLinesAsync(CoopScenario.CsvPath);
        lines[2] = lines[2].Replace("7320.32", "7320.33");
        var csv = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", lines)));

        var extracted = await NewHandler().CoopBank_ExtractCsvTransactionsToExcel(csv);

        Assert.That(extracted.IsSuccess, Is.False);
        Assert.That(extracted.Error, Does.Contain("Mismatch expected balance"));
    }

    [Test]
    public async Task Initial_categorisation_matches_only_transactions_covered_by_test_model()
    {
        var request = await LoadRequestAsync();

        var result = NewCategoriser().Categorise(request);

        Assert.That(result.Matched.Select(x => (x.Transaction.Description, x.SectionMatch.Section.Parent.Name, x.SectionMatch.Section.Name)),
            Is.EquivalentTo(CoopScenario.PreMatched.Select(x => (x.Description, x.Category.Name, x.Section))));
        Assert.That(result.UnMatched.Select(x => x.Transaction.Description),
            Is.EquivalentTo(CoopScenario.NewMatches.Select(x => x.TransactionDescription)));
    }

    [Test]
    public async Task Export_before_new_matches_puts_unmatched_in_manual_section()
    {
        var request = await LoadRequestAsync();

        CoopScenario.AssertExportBeforeNewMatches(await ExportAsync(request));
    }

    [Test]
    public async Task Export_after_adding_new_matches_puts_every_transaction_in_its_section()
    {
        var request = await LoadRequestAsync();

        foreach (var newMatch in CoopScenario.NewMatches)
        {
            var categoriser = NewCategoriser();
            var transaction = categoriser.Categorise(request).UnMatched
                .Single(x => x.Transaction.Description == newMatch.TransactionDescription).Transaction;
            var section = categoriser.GetSelectorData(request.Month).Sections!.Value
                .Single(x => x.Header.Parent.Name == newMatch.Category.Name && x.Header.Name == newMatch.Section).Header;
            var matchRequest = new MatchRequest(transaction, section, newMatch.MatchOn, newMatch.OverrideDescription);

            var result = newMatch.Once ? categoriser.MatchOnce(matchRequest) : categoriser.ApplyMatch(matchRequest);
            Assert.That(result.IsSuccess, Is.True, $"{newMatch.TransactionDescription}: {result.Error}");
        }

        Assert.That(NewCategoriser().Categorise(request).UnMatched, Is.Empty);
        CoopScenario.AssertExportAfterAllMatched(await ExportAsync(request));

        //New matches were persisted to the model file
        var persisted = ModelPersistence.LoadModel(_modelPath);
        Assert.That(persisted.MatchesFor("Online").Select(x => x.Pattern), Is.EquivalentTo(new[] { "Vinted", "EDEN*" }));
        Assert.That(persisted.MatchesFor("Manual").Single().ExactDate, Is.EqualTo(new DateOnly(2026, 10, 20)));
    }
}
