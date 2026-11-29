using System.Collections.Immutable;
using AccountProcessor.Core.Services;
using NUnit.Framework;

namespace AccountProcessor.Tests.Shared;

/// <summary> A match the user must add for a transaction not covered by TestMatchModel.json </summary>
public record NewMatch(
    string TransactionDescription,
    CategoryHeader Category,
    string Section,
    string MatchOn,
    string OverrideDescription,
    bool Once)
{
    /// <summary> As displayed in the UI section picker </summary>
    public string SectionDisplay => $"{Category.Name}: {Section}";
}

/// <summary>
/// Shared scenario for TestData/CoopTransactions.csv + TestData/TestMatchModel.json.
/// Used by the in-process pipeline tests and the Playwright smoke tests so both assert the same outcome.
/// </summary>
public static class CoopScenario
{
    public static readonly DateOnly Month = new(2026, 10, 1);

    public static string TestDataDirectory => Path.Combine(TestContext.CurrentContext.TestDirectory, "TestData");
    public static string CsvPath => Path.Combine(TestDataDirectory, "CoopTransactions.csv");
    public static string ModelPath => Path.Combine(TestDataDirectory, "TestMatchModel.json");

    /// <summary> Copies the test model to a fresh temp file (the app writes to the model as matches are added) </summary>
    public static string CopyModelToTempFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "AccountProcessorTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "MatchModel.json");
        File.Copy(ModelPath, path);
        return path;
    }

    /// <summary> Transactions (in <see cref="Month"/>) already matched by the test model, and the section they match </summary>
    public static readonly ImmutableArray<(string Description, CategoryHeader Category, string Section)> PreMatched =
    [
        ("ACME LTD SALARY", CategoryHeader.Income, "Salary"),
        ("THAMES WATER", CategoryHeader.Bills, "House"),
        ("TESCO STORES 1234", CategoryHeader.Supermarkets, "Supermarket"),
        ("TESCO STORES 5678", CategoryHeader.Supermarkets, "Supermarket"),
    ];

    public static readonly ImmutableArray<NewMatch> NewMatches =
    [
        new("Vinted", CategoryHeader.InternetShops, "Online", MatchOn: "Vinted", OverrideDescription: "Vinted", Once: false),
        new("EDEN ECOMMERCE", CategoryHeader.InternetShops, "Online", MatchOn: "EDEN*", OverrideDescription: "Eden", Once: false),
        new("PIZZA PLACE", CategoryHeader.Restaurants, "Restaurant", MatchOn: "PIZZA PLACE", OverrideDescription: "Pizza Place", Once: false),
        new("BANK TRANSFER J SMITH", CategoryHeader.Manual, "Manual", MatchOn: "BANK TRANSFER J SMITH", OverrideDescription: "J Smith Transfer", Once: true),
    ];

    /// <summary> Asserts the export before any new matches are added: unmatched transactions go to Manual: "UnMatched" </summary>
    public static void AssertExportBeforeNewMatches(ExportedSummary summary)
    {
        _AssertPreMatchedSections(summary);
        var unmatched = summary.Category(CategoryHeader.Manual).Section("UnMatched");
        Assert.That(unmatched.Rows.Select(r => r.Description),
            Is.EquivalentTo(NewMatches.Select(x => x.TransactionDescription)));
        Assert.That(summary.Category(CategoryHeader.InternetShops).Sections, Is.Empty);
    }

    /// <summary> Asserts the export once every transaction in the month is matched </summary>
    public static void AssertExportAfterAllMatched(ExportedSummary summary)
    {
        Assert.Multiple(() =>
        {
            _AssertPreMatchedSections(summary);

            var online = summary.Category(CategoryHeader.InternetShops);
            Assert.That(online.Sections.Select(x => x.Name), Is.EqualTo(new[] { "Online" }));
            Assert.That(online.Section("Online").Rows, Is.EqualTo(new[] { new ExportedRow("Eden", -10.34m), new ExportedRow("Vinted", -6.37m) }));
            Assert.That(online.Total, Is.EqualTo(-16.71m));

            var restaurants = summary.Category(CategoryHeader.Restaurants);
            Assert.That(restaurants.Section("Restaurant").Rows, Is.EqualTo(new[] { new ExportedRow("Pizza Place", -23.50m) }));

            var manual = summary.Category(CategoryHeader.Manual);
            Assert.That(manual.Sections.Select(x => x.Name), Is.EqualTo(new[] { "Manual" }), "No UnMatched section once all matched");
            Assert.That(manual.Section("Manual").Rows, Is.EqualTo(new[] { new ExportedRow("J Smith Transfer", -50.00m) }));

            foreach (var empty in new[] { CategoryHeader.Giving, CategoryHeader.House, CategoryHeader.TravelTrips })
            {
                Assert.That(summary.Category(empty).Sections, Is.Empty, empty.Name);
                Assert.That(summary.Category(empty).Total, Is.Zero, empty.Name);
            }

            //2500 - 35 - 57.97 - 16.71 - 23.50 - 50 (September Tesco excluded)
            Assert.That(summary.NetAmount, Is.EqualTo(2316.82m));
        });
    }

    private static void _AssertPreMatchedSections(ExportedSummary summary)
    {
        Assert.That(summary.Category(CategoryHeader.Income).Section("Salary").Rows, Is.EqualTo(new[] { new ExportedRow("Acme Salary", 2500m) }));
        Assert.That(summary.Category(CategoryHeader.Bills).Section("House").Rows, Is.EqualTo(new[] { new ExportedRow("Water", -35m) }));
        //Two Tesco transactions in October are grouped (September one excluded)
        Assert.That(summary.Category(CategoryHeader.Supermarkets).Section("Supermarket").Rows, Is.EqualTo(new[] { new ExportedRow("Tesco [2]", -57.97m) }));
    }
}
