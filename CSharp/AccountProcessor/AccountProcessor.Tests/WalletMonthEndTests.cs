using System.Collections.Immutable;
using AccountProcessor.Core;
using AccountProcessor.Core.Services;
using AccountProcessor.Core.Wallet;
using NUnit.Framework;
using static AccountProcessor.Tests.TestModelBuilder;

namespace AccountProcessor.Tests;

public class WalletReconcilerTests
{
    private static int _tsCounter;

    /// <summary> A once-only pick for a payment made at noon UK time on the given November day </summary>
    internal static WalletMatchRecord Pick(int day, decimal amount, string section = "Coffee", string merchant = "PRET A MANGER", bool onceOnly = true, bool picked = true, string? description = null)
    {
        var ts = $"17959{Interlocked.Increment(ref _tsCounter):00000}.000100";
        var record = WalletMatchRecord.For("C123", new WalletNotification(ts, merchant, amount, "Coop Debit Card", null, new DateTimeOffset(2026, 11, day, 12, 0, 0, TimeSpan.Zero)));
        return picked
            ? record.WithPick(new WalletPickResult(new SectionHeader(0, section, CategoryHeader.Restaurants, null), merchant, description, onceOnly, RuleAdded: !onceOnly), DateTimeOffset.UnixEpoch)
            : record;
    }

    internal static Transaction Bank(int day, decimal amount, string description = "PRET A MANGER 123", int month = 11) =>
        new(new DateOnly(2026, month, day), description, -amount);

    [Test]
    public void Pairs_same_amount_on_payment_day_or_up_to_3_days_later()
    {
        foreach (var bankDay in new[] { 10, 11, 13 })
        {
            var result = WalletReconciler.Reconcile([Pick(10, 3.50m)], [Bank(bankDay, 3.50m)]);
            Assert.That(result.Paired, Has.Length.EqualTo(1), $"Bank day {bankDay}");
        }
    }

    [TestCase(9, 3.50, TestName = "Bank date before payment")]
    [TestCase(14, 3.50, TestName = "Bank date over 3 days later")]
    [TestCase(10, 3.51, TestName = "Different amount")]
    public void Does_not_pair(int bankDay, decimal bankAmount)
    {
        var result = WalletReconciler.Reconcile([Pick(10, 3.50m)], [Bank(bankDay, bankAmount)]);

        Assert.That(result.Paired, Is.Empty);
        Assert.That(result.Unresolved.Single().Reason, Does.StartWith("No bank transaction"));
    }

    [Test]
    public void Refund_pairs_with_money_in()
    {
        var result = WalletReconciler.Reconcile([Pick(10, -3.50m)], [new Transaction(new DateOnly(2026, 11, 10), "PRET REFUND", 3.50m)]);

        Assert.That(result.Paired, Has.Length.EqualTo(1));
    }

    [Test]
    public void Ambiguous_when_pick_has_two_candidate_transactions()
    {
        var result = WalletReconciler.Reconcile([Pick(10, 3.50m)], [Bank(10, 3.50m), Bank(12, 3.50m, "COSTA")]);

        Assert.That(result.Paired, Is.Empty);
        Assert.That(result.Unresolved.Single().Candidates, Has.Length.EqualTo(2));
    }

    [Test]
    public void Ambiguous_when_transaction_has_two_candidate_picks()
    {
        //Pick on the 9th only has the bank transaction on the 11th, but so does the pick on the 11th
        var result = WalletReconciler.Reconcile([Pick(8, 3.50m), Pick(11, 3.50m)], [Bank(11, 3.50m)]);

        Assert.That(result.Paired, Is.Empty);
        Assert.That(result.Unresolved.Select(u => u.Reason), Is.All.Contains("Slack picks could be this bank transaction"));
    }

    [Test]
    public void Applied_pick_is_not_later_paired_with_a_second_transaction_of_same_amount()
    {
        //Day-1 coffee already applied (now matched). Day-2 coffee unmatched. Both are still candidates, so the pick is ambiguous.
        var result = WalletReconciler.Reconcile([Pick(10, 3.50m)], [Bank(10, 3.50m), Bank(11, 3.50m)]);

        Assert.That(result.Paired, Is.Empty);
    }

    [Test]
    public void Only_once_only_picks_are_considered()
    {
        var picks = new[]
        {
            Pick(10, 3.50m, onceOnly: false), //Rule added - bank transaction matched by the rule instead
            Pick(10, 4.50m, picked: false), //Still awaiting a pick
            Pick(10, 5.50m) with { AutoMatched = true } //Matched by an existing rule
        };

        var result = WalletReconciler.Reconcile(picks, [Bank(10, 3.50m), Bank(10, 4.50m), Bank(10, 5.50m)]);

        Assert.That(result.Paired, Is.Empty);
        Assert.That(result.Unresolved, Is.Empty);
    }
}

public class WalletMonthEndServiceTests
{
    private static readonly DateOnly _nov = new(2026, 11, 1);

    private class FakePickSource(params WalletMatchRecord[] records) : IWalletPickSource
    {
        public bool IsAvailable { get; init; } = true;
        public DateOnly? RequestedFrom { get; private set; }

        public Task<WrappedResult<ImmutableArray<WalletMatchRecord>>> GetRecordsAsync(DateOnly paidFrom, CancellationToken ct)
        {
            RequestedFrom = paidFrom;
            return Task.FromResult(WrappedResult.Create(records.ToImmutableArray()));
        }
    }

    private static MatchModel TestModel() => Model(
        Category(CategoryHeader.Restaurants,
            Section(CategoryHeader.Restaurants, 0, "Coffee"),
            Section(CategoryHeader.Restaurants, 1, "Takeaway", null, Pattern("DOMINOS*"))));

    private static (WalletMonthEndService Service, TransactionCategoriser Categoriser, InMemoryModelStore Store) Create(IWalletPickSource source)
    {
        var store = new InMemoryModelStore(TestModel());
        var categoriser = new TransactionCategoriser(store);
        return (new WalletMonthEndService(source, categoriser), categoriser, store);
    }

    private static CategorisationResult Categorise(InMemoryModelStore store, params Transaction[] transactions) =>
        new TransactionCategoriser(store).Categorise(new CategoriseRequest([..transactions], _nov));

    [Test]
    public async Task Applies_unambiguous_pick_as_match_once_on_bank_description()
    {
        var source = new FakePickSource(WalletReconcilerTests.Pick(10, 3.50m, description: "Pret with Sam"));
        var (service, _, store) = Create(source);
        var bank = WalletReconcilerTests.Bank(11, 3.50m, "PRET A MANGER LONDON GB");

        var result = await service.ApplyPicksAsync(new CategoriseRequest([bank], _nov), CancellationToken.None);

        Assert.That(result.IsSuccess, Is.True, result.Error);
        Assert.That(result.Result!.Applied.Single().BankDescription, Is.EqualTo("PRET A MANGER LONDON GB"));
        Assert.That(result.Result.NeedAttention, Is.Empty);
        var match = store.Model!.MatchesFor("Coffee").Single();
        Assert.That((match.Pattern, match.OverrideDescription, match.ExactDate), Is.EqualTo(("PRET A MANGER LONDON GB", "Pret with Sam", (DateOnly?)bank.Date)));
        Assert.That(Categorise(store, bank).Matched.Single().SectionMatch.Section.Name, Is.EqualTo("Coffee"));
        Assert.That(source.RequestedFrom, Is.EqualTo(new DateOnly(2026, 10, 29)), "Includes payments up to 3 days before the month");
    }

    [Test]
    public async Task Running_again_does_nothing()
    {
        var (service, _, store) = Create(new FakePickSource(WalletReconcilerTests.Pick(10, 3.50m)));
        var request = new CategoriseRequest([WalletReconcilerTests.Bank(10, 3.50m)], _nov);

        await service.ApplyPicksAsync(request, CancellationToken.None);
        var second = await service.ApplyPicksAsync(request, CancellationToken.None);

        Assert.That(second.Result!.Applied, Is.Empty);
        Assert.That(second.Result.NeedAttention, Is.Empty);
        Assert.That(store.Model!.MatchesFor("Coffee"), Has.Length.EqualTo(1));
    }

    [Test]
    public async Task Skips_transactions_already_matched_by_a_rule()
    {
        var (service, _, store) = Create(new FakePickSource(WalletReconcilerTests.Pick(10, 20m, merchant: "DOMINOS")));

        var result = await service.ApplyPicksAsync(new CategoriseRequest([WalletReconcilerTests.Bank(10, 20m, "DOMINOS PIZZA")], _nov), CancellationToken.None);

        Assert.That(result.Result!.Applied, Is.Empty);
        Assert.That(store.WriteCount, Is.Zero);
    }

    [Test]
    public async Task Reports_ambiguous_and_unmatched_picks_for_the_month()
    {
        var (service, _, store) = Create(new FakePickSource(
            WalletReconcilerTests.Pick(10, 3.50m, merchant: "COFFEE ONE"),
            WalletReconcilerTests.Pick(20, 9.99m, merchant: "NOT ON STATEMENT")));
        var request = new CategoriseRequest([WalletReconcilerTests.Bank(10, 3.50m), WalletReconcilerTests.Bank(11, 3.50m, "COSTA")], _nov);

        var result = await service.ApplyPicksAsync(request, CancellationToken.None);

        Assert.That(result.Result!.Applied, Is.Empty);
        Assert.That(result.Result.NeedAttention.Select(r => (r.Merchant, r.Detail)), Is.EquivalentTo(new[]
        {
            ("COFFEE ONE", "2 bank transactions for this amount within 3 days"),
            ("NOT ON STATEMENT", "No bank transaction for this amount within 3 days")
        }));
        Assert.That(store.WriteCount, Is.Zero);
    }

    [Test]
    public async Task Only_applies_to_transactions_in_the_month()
    {
        //Paid 30 Oct, on the statement 1 Nov: applies to November, not October
        var pick = WalletReconcilerTests.Pick(10, 3.50m) with { PaidAtUnix = new DateTimeOffset(2026, 10, 30, 12, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds() };
        var bank = WalletReconcilerTests.Bank(1, 3.50m);
        var (service, _, _) = Create(new FakePickSource(pick));

        var october = await service.ApplyPicksAsync(new CategoriseRequest([bank], new DateOnly(2026, 10, 1)), CancellationToken.None);
        var november = await service.ApplyPicksAsync(new CategoriseRequest([bank], _nov), CancellationToken.None);

        Assert.That(october.Result!.Applied, Is.Empty);
        Assert.That(october.Result.NeedAttention, Is.Empty);
        Assert.That(november.Result!.Applied, Has.Length.EqualTo(1));
    }

    [Test]
    public async Task Reports_pick_whose_section_no_longer_exists()
    {
        var (service, _, _) = Create(new FakePickSource(WalletReconcilerTests.Pick(10, 3.50m, section: "Deleted section")));

        var result = await service.ApplyPicksAsync(new CategoriseRequest([WalletReconcilerTests.Bank(10, 3.50m)], _nov), CancellationToken.None);

        Assert.That(result.Result!.NeedAttention.Single().Detail, Does.Contain("no longer exists"));
    }

    [Test]
    public async Task Does_nothing_when_slack_not_configured()
    {
        var (service, _, store) = Create(new NoWalletPickSource());

        var result = await service.ApplyPicksAsync(new CategoriseRequest([WalletReconcilerTests.Bank(10, 3.50m)], _nov), CancellationToken.None);

        Assert.That(result.Result!.SlackAvailable, Is.False);
        Assert.That(store.WriteCount, Is.Zero);
    }
}
