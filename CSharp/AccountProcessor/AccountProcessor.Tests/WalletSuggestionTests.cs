using System.Collections.Immutable;
using System.Text.Json;
using AccountProcessor.Core;
using AccountProcessor.Core.Services;
using AccountProcessor.Core.Wallet;
using AccountProcessor.Slack;
using NUnit.Framework;
using static AccountProcessor.Tests.TestModelBuilder;

namespace AccountProcessor.Tests;

/// <summary> Shared builders for Wallet payments in tests </summary>
internal static class WalletTestData
{
    private static int _tsCounter;

    public static readonly DateOnly Nov = new(2026, 11, 1);

    public static WalletNotification Notification(int day, decimal amount, string merchant = "PRET A MANGER", int hour = 12, string? mapUrl = "http://maps.google.com/maps?q=1,2") =>
        new($"17959{Interlocked.Increment(ref _tsCounter):00000}.000100", merchant, amount, "Coop Debit Card", mapUrl,
            new DateTimeOffset(2026, 11, day, hour, 0, 0, TimeSpan.Zero));

    public static WalletPayment Payment(WalletNotification n, WalletMatchRecord? record = null, string? slackUrl = null) =>
        new(n, record, slackUrl);

    /// <summary> A payment picked in Slack for the given section </summary>
    public static WalletPayment Picked(int day, decimal amount, SectionHeader section, bool onceOnly = true, string? description = null, string merchant = "PRET A MANGER")
    {
        var n = Notification(day, amount, merchant);
        var record = WalletMatchRecord.For("C123", n)
            .WithPick(new WalletPickResult(section, merchant, description, onceOnly, RuleAdded: !onceOnly), DateTimeOffset.UnixEpoch);
        return Payment(n, record, slackUrl: "https://team.slack.com/archives/C456/p1");
    }

    public static Transaction Bank(int day, decimal amount, string description = "PRET A MANGER LONDON GB") =>
        new(new DateOnly(2026, 11, day), description, -amount);

    public class Store(params WalletPayment[] payments) : IWalletPaymentStore
    {
        public ImmutableArray<WalletPayment> GetPayments() => [..payments];
    }
}

public class WalletPairingTests
{
    [TestCase(10, true, TestName = "Same day")]
    [TestCase(13, true, TestName = "3 days later")]
    [TestCase(9, false, TestName = "Day before")]
    [TestCase(14, false, TestName = "4 days later")]
    public void Pairs_from_payment_day_to_3_days_later(int bankDay, bool expected) =>
        Assert.That(WalletPairing.IsCandidate(WalletTestData.Notification(10, 3.50m), WalletTestData.Bank(bankDay, 3.50m)), Is.EqualTo(expected));

    [Test]
    public void Amount_must_match_and_refunds_pair_with_money_in()
    {
        Assert.That(WalletPairing.IsCandidate(WalletTestData.Notification(10, 3.50m), WalletTestData.Bank(10, 3.51m)), Is.False);
        Assert.That(WalletPairing.IsCandidate(WalletTestData.Notification(10, -3.50m), new Transaction(new DateOnly(2026, 11, 10), "REFUND", 3.50m)), Is.True);
    }

    [Test]
    public void Candidates_are_closest_payment_date_first()
    {
        var earlier = WalletTestData.Payment(WalletTestData.Notification(8, 3.50m, "EARLIER"));
        var closer = WalletTestData.Payment(WalletTestData.Notification(10, 3.50m, "CLOSER"));

        var candidates = WalletPairing.CandidatesFor([earlier, closer], WalletTestData.Bank(10, 3.50m));

        Assert.That(candidates.Select(c => c.Notification.Merchant), Is.EqualTo(new[] { "CLOSER", "EARLIER" }));
    }
}

public class WalletPaymentSlackStatusTests
{
    private static readonly SectionHeader _supermarket = new(0, "Supermarket", CategoryHeader.Supermarkets, null);

    private static WalletMatchRecord Posted() => WalletMatchRecord.For("C1", WalletTestData.Notification(10, 6.01m, "CO-OP"));

    [Test]
    public void No_record_means_no_status() =>
        Assert.That(WalletTestData.Payment(WalletTestData.Notification(10, 6.01m)).SlackStatus, Is.Null);

    [Test]
    public void Awaiting_pick() =>
        Assert.That(WalletTestData.Payment(WalletTestData.Notification(10, 6.01m), Posted()).SlackStatus, Is.EqualTo("Awaiting a pick in #wallet-match"));

    [Test]
    public void Ignored() =>
        Assert.That(WalletTestData.Payment(WalletTestData.Notification(10, 6.01m), Posted().WithIgnore(DateTimeOffset.UnixEpoch)).SlackStatus, Is.EqualTo("Ignored in Slack"));

    [Test]
    public void Once_only_pick_with_description() =>
        Assert.That(WalletTestData.Picked(10, 6.01m, _supermarket, onceOnly: true, description: "Co-op top-up").SlackStatus,
            Is.EqualTo("Picked in Slack: Supermarkets: Supermarket · once only · \"Co-op top-up\""));

    [Test]
    public void Rule_pick_for_month_specific_section()
    {
        var birthday = new SectionHeader(1, "Birthday", CategoryHeader.Restaurants, new DateOnly(2026, 11, 1));

        Assert.That(WalletTestData.Picked(10, 6.01m, birthday, onceOnly: false).SlackStatus,
            Is.EqualTo("Picked in Slack: Restaurants: Birthday (2026-11) · rule added"));
    }

    [Test]
    public void Auto_matched_by_rule()
    {
        var record = Posted().WithAutoMatch(_supermarket, new Match(null, "CO-OP*", null, null), DateTimeOffset.UnixEpoch);

        Assert.That(WalletTestData.Payment(record.ToNotification(), record).SlackStatus, Is.EqualTo("Matched by existing rule: Supermarkets: Supermarket"));
    }
}

public class TransactionCategoriserWalletTests
{
    private static readonly SectionHeader _coffee = new(0, "Coffee", CategoryHeader.Restaurants, null);

    private static MatchModel TestModel() => Model(
        Category(CategoryHeader.Restaurants,
            Section(CategoryHeader.Restaurants, 0, "Coffee", null, Once("PRET A MANGER LONDON GB", new DateOnly(2026, 10, 3))),
            Section(CategoryHeader.Restaurants, 1, "Takeaway", null, Pattern("DOMINOS*"))),
        Category(CategoryHeader.Supermarkets,
            Section(CategoryHeader.Supermarkets, 0, "Supermarket")));

    private static CategorisationResult Categorise(IWalletPaymentStore store, params Transaction[] transactions) =>
        new TransactionCategoriser(new InMemoryModelStore(TestModel()), store)
            .Categorise(new CategoriseRequest([..transactions], WalletTestData.Nov));

    [Test]
    public void Slack_pick_beats_suggestion_from_previous_transaction()
    {
        var supermarket = new SectionHeader(0, "Supermarket", CategoryHeader.Supermarkets, null);
        var store = new WalletTestData.Store(WalletTestData.Picked(10, 3.50m, supermarket, onceOnly: true, description: "Pret with Sam"));

        var suggestion = Categorise(store, WalletTestData.Bank(11, 3.50m)).UnMatched.Single().SuggestedMatch!;

        Assert.That(suggestion.SuggestedSection.Name, Is.EqualTo("Supermarket"));
        Assert.That(suggestion.SuggestedMatchOnce, Is.True);
        Assert.That(suggestion.OverrideDescription, Is.EqualTo("Pret with Sam"));
        Assert.That(suggestion.Source, Is.EqualTo(MatchSources.Slack));
        Assert.That(suggestion.SuggestedPattern, Is.EqualTo("PRET A MANGER LONDON GB"), "Bank description, not the Wallet title");
    }

    [Test]
    public void Without_slack_pick_previous_transaction_suggestion_is_kept()
    {
        var store = new WalletTestData.Store(WalletTestData.Payment(WalletTestData.Notification(10, 3.50m))); //Payment seen, not picked

        var unmatched = Categorise(store, WalletTestData.Bank(11, 3.50m)).UnMatched.Single();

        Assert.That(unmatched.SuggestedMatch!.SuggestedSection.Name, Is.EqualTo("Coffee"));
        Assert.That(unmatched.SuggestedMatch.Source, Is.Null);
        Assert.That(unmatched.Wallet, Has.Length.EqualTo(1), "Map link still shown");
    }

    [Test]
    public void Rule_pick_suggests_a_rule_on_the_bank_description()
    {
        //Rule added in Slack on the Wallet title, but the bank's description differs so the rule didn't match
        var store = new WalletTestData.Store(WalletTestData.Picked(10, 7.00m, _coffee, onceOnly: false, merchant: "PRET"));

        var suggestion = Categorise(store, WalletTestData.Bank(10, 7.00m, "PRET A MANGER 123")).UnMatched.Single().SuggestedMatch!;

        Assert.That(suggestion.SuggestedMatchOnce, Is.False);
    }

    [Test]
    public void Slack_pick_for_section_not_usable_this_month_is_ignored()
    {
        var octoberOnly = new SectionHeader(0, "Supermarket", CategoryHeader.Supermarkets, new DateOnly(2026, 10, 1));
        var store = new WalletTestData.Store(WalletTestData.Picked(10, 3.50m, octoberOnly));

        var suggestion = Categorise(store, WalletTestData.Bank(10, 3.50m)).UnMatched.Single().SuggestedMatch!;

        Assert.That(suggestion.Source, Is.Null);
    }

    [Test]
    public void Wallet_details_on_matched_and_unmatched_rows_with_all_candidates_if_ambiguous()
    {
        var store = new WalletTestData.Store(
            WalletTestData.Payment(WalletTestData.Notification(10, 20m, "DOMINOS"), slackUrl: "https://team.slack.com/archives/C1/p1"),
            WalletTestData.Payment(WalletTestData.Notification(10, 3.50m, "PRET", hour: 9)),
            WalletTestData.Payment(WalletTestData.Notification(11, 3.50m, "COSTA", hour: 15)));

        var result = Categorise(store, WalletTestData.Bank(10, 20m, "DOMINOS PIZZA"), WalletTestData.Bank(12, 3.50m, "COFFEE"));

        var matched = result.Matched.Single().Wallet.Single();
        Assert.That((matched.Notification.Merchant, matched.Notification.MapUrl, matched.SlackUrl), Is.EqualTo(("DOMINOS", "http://maps.google.com/maps?q=1,2", "https://team.slack.com/archives/C1/p1")));
        Assert.That(result.UnMatched.Single().Wallet.Select(w => w.Notification.Merchant), Is.EqualTo(new[] { "COSTA", "PRET" }));
    }

    [Test]
    public void Two_same_day_purchases_at_same_merchant_get_their_own_slack_picks()
    {
        var supermarket = new SectionHeader(0, "Supermarket", CategoryHeader.Supermarkets, null);
        var store = new WalletTestData.Store(
            WalletTestData.Picked(29, 6.01m, supermarket, merchant: "CO-OP GROUP FOOD RETAI"),
            WalletTestData.Picked(29, 1.32m, _coffee, merchant: "CO-OP GROUP FOOD RETAI"));

        var result = Categorise(store, WalletTestData.Bank(29, 6.01m, "CO-OP GROUP FOOD"), WalletTestData.Bank(29, 1.32m, "CO-OP GROUP FOOD"));

        Assert.That(result.UnMatched.Select(u => (u.Transaction.Amount, u.SuggestedMatch!.SuggestedSection.Name)),
            Is.EquivalentTo(new[] { (-6.01m, "Supermarket"), (-1.32m, "Coffee") }));
    }

    [Test]
    public void No_slack_means_no_wallet_details()
    {
        var result = Categorise(new NoWalletPaymentStore(), WalletTestData.Bank(10, 3.50m));

        Assert.That(result.UnMatched.Single().Wallet, Is.Empty);
    }

    [Test]
    public void Wallet_details_survive_http_json_round_trip()
    {
        var store = new WalletTestData.Store(WalletTestData.Picked(10, 3.50m, _coffee, description: "Pret"));
        var result = Categorise(store, WalletTestData.Bank(10, 3.50m));

        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var roundTrip = JsonSerializer.Deserialize<CategorisationResult>(JsonSerializer.Serialize(result, options), options)!;

        var unmatched = roundTrip.UnMatched.Single();
        var payment = unmatched.Wallet.Single();
        Assert.That(payment, Is.EqualTo(result.UnMatched.Single().Wallet.Single()), "Notification, record (with pick) and Slack link all survive");
        Assert.That(payment.Notification.MapUrl, Is.EqualTo("http://maps.google.com/maps?q=1,2"));
        Assert.That(payment.Record!.PickedSection, Is.EqualTo("Coffee"));
        Assert.That(unmatched.SuggestedMatch!.OverrideDescription, Is.EqualTo("Pret"));
        Assert.That(unmatched.SuggestedMatch.Source, Is.EqualTo(MatchSources.Slack));
    }
}

public class MatchSourceTests
{
    [Test]
    public void Source_is_saved_and_omitted_from_file_when_null()
    {
        var path = Path.Combine(Path.GetTempPath(), $"MatchModel-{Guid.NewGuid():N}.json");
        try
        {
            var model = Model(Category(CategoryHeader.Restaurants,
                Section(CategoryHeader.Restaurants, 0, "Coffee", null,
                    Pattern("COSTA*"),
                    new Match(null, "PRET*", null, null, MatchSources.Slack))));

            ModelPersistence.WriteModel(model, path);
            var json = File.ReadAllText(path);
            var loaded = ModelPersistence.LoadModel(path);

            Assert.That(json.Split("\"Source\"").Length - 1, Is.EqualTo(1), "Only written for the Slack match");
            Assert.That(loaded.MatchesFor("Coffee").Select(m => (m.Pattern, m.Source)),
                Is.EquivalentTo(new[] { ("COSTA*", (string?)null), ("PRET*", MatchSources.Slack) }));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public void DeleteMatch_with_source_only_deletes_matching_source()
    {
        var store = new InMemoryModelStore(Model(Category(CategoryHeader.Restaurants,
            Section(CategoryHeader.Restaurants, 0, "Coffee", null, Pattern("PRET*")))));
        var categoriser = new TransactionCategoriser(store, new NoWalletPaymentStore());
        var section = store.Model!.FindSection("Coffee");

        var result = categoriser.DeleteMatch(new DeleteMatchRequest(section, Pattern("PRET*"), OnlyIfSource: MatchSources.Slack));

        Assert.That(result.IsSuccess, Is.False);
        Assert.That(store.Model!.MatchesFor("Coffee"), Has.Length.EqualTo(1));
    }
}

public class WalletPickRuleReplacementTests
{
    private static (WalletMatchService Service, InMemoryModelStore Store) Create(params Match[] coffeeMatches)
    {
        var store = new InMemoryModelStore(Model(Category(CategoryHeader.Restaurants,
            Section(CategoryHeader.Restaurants, 0, "Coffee", null, coffeeMatches),
            Section(CategoryHeader.Restaurants, 1, "Lunch"))));
        return (new WalletMatchService(new TransactionCategoriser(store, new NoWalletPaymentStore())), store);
    }

    private static string Key(WalletMatchService service, string section) =>
        service.GetSectionOptions(WalletTestData.Nov).Single(o => o.Section.Name == section).Value;

    [Test]
    public void Rule_added_from_slack_has_slack_source()
    {
        var (service, store) = Create();
        var n = WalletTestData.Notification(10, 3.50m);

        service.ApplyPick(n, new WalletPick(Key(service, "Coffee"), "PRET*", null, OnceOnly: false));

        Assert.That(store.Model!.MatchesFor("Coffee").Single().Source, Is.EqualTo(MatchSources.Slack));
    }

    [Test]
    public void Change_replaces_the_previous_slack_rule()
    {
        var (service, store) = Create();
        var n = WalletTestData.Notification(10, 3.50m);
        var first = service.ApplyPick(n, new WalletPick(Key(service, "Coffee"), "PRET*", "Pret", OnceOnly: false));
        var previous = WalletMatchRecord.For("C123", n).WithPick(first.Success!, DateTimeOffset.UnixEpoch);

        var changed = service.ApplyPick(n, new WalletPick(Key(service, "Lunch"), "PRET A*", null, OnceOnly: false), previous);

        Assert.That(changed.IsSuccess, Is.True);
        Assert.That(store.Model!.MatchesFor("Coffee"), Is.Empty);
        Assert.That(store.Model!.MatchesFor("Lunch").Single().Pattern, Is.EqualTo("PRET A*"));
    }

    [Test]
    public void Change_to_once_only_removes_the_previous_slack_rule()
    {
        var (service, store) = Create();
        var n = WalletTestData.Notification(10, 3.50m);
        var first = service.ApplyPick(n, new WalletPick(Key(service, "Coffee"), "PRET*", null, OnceOnly: false));
        var previous = WalletMatchRecord.For("C123", n).WithPick(first.Success!, DateTimeOffset.UnixEpoch);

        service.ApplyPick(n, new WalletPick(Key(service, "Coffee"), null, null, OnceOnly: true), previous);

        Assert.That(store.Model!.MatchesFor("Coffee"), Is.Empty);
    }

    [Test]
    public void Ignore_removes_the_previous_slack_rule()
    {
        var (service, store) = Create();
        var n = WalletTestData.Notification(10, 3.50m);
        var first = service.ApplyPick(n, new WalletPick(Key(service, "Coffee"), "PRET*", null, OnceOnly: false));
        var previous = WalletMatchRecord.For("C123", n).WithPick(first.Success!, DateTimeOffset.UnixEpoch);

        service.ApplyIgnore(n, previous);

        Assert.That(store.Model!.MatchesFor("Coffee"), Is.Empty);
    }

    [Test]
    public void Change_never_deletes_a_rule_created_in_the_app()
    {
        var (service, store) = Create(Pattern("PRET*")); //Same rule, created in the app (no source)
        var n = WalletTestData.Notification(10, 3.50m);
        var previous = WalletMatchRecord.For("C123", n)
            .WithPick(new WalletPickResult(store.Model!.FindSection("Coffee"), "PRET*", null, OnceOnly: false, RuleAdded: true), DateTimeOffset.UnixEpoch);

        service.ApplyPick(n, new WalletPick(Key(service, "Lunch"), "PRET*", null, OnceOnly: true), previous);

        Assert.That(store.Model!.MatchesFor("Coffee").Single().Source, Is.Null);
    }

    [Test]
    public void Invalid_change_leaves_previous_rule_in_place()
    {
        var (service, store) = Create();
        var n = WalletTestData.Notification(10, 3.50m);
        var first = service.ApplyPick(n, new WalletPick(Key(service, "Coffee"), "PRET*", null, OnceOnly: false));
        var previous = WalletMatchRecord.For("C123", n).WithPick(first.Success!, DateTimeOffset.UnixEpoch);

        var invalid = service.ApplyPick(n, new WalletPick(Key(service, "Lunch"), "COSTA*", null, OnceOnly: false), previous);

        Assert.That(invalid.IsSuccess, Is.False);
        Assert.That(store.Model!.MatchesFor("Coffee").Single().Pattern, Is.EqualTo("PRET*"));
    }
}

public class SlackWalletPaymentStoreTests
{
    [Test]
    public void Combines_feed_payments_and_match_records_with_slack_links()
    {
        var state = new SlackWalletState();
        state.SetResolved("CFEED", "CMATCH", "UBOT", "https://team.slack.com/");
        var onlyInFeed = WalletTestData.Notification(10, 3.50m, "FEED ONLY");
        var posted = WalletTestData.Notification(11, 4.50m, "POSTED");
        var feedDeleted = WalletTestData.Notification(12, 5.50m, "FEED DELETED");
        state.FeedPayments[onlyInFeed.SourceTs] = onlyInFeed;
        state.FeedPayments[posted.SourceTs] = posted;
        state.SetRecord(WalletMatchRecord.For("CFEED", posted), postTs: "1795960000.000200");
        state.SetRecord(WalletMatchRecord.For("CFEED", feedDeleted), postTs: "1795960000.000300");

        var payments = new SlackWalletPaymentStore(state).GetPayments().ToDictionary(p => p.Notification.Merchant);

        Assert.That(payments.Keys, Is.EquivalentTo(new[] { "FEED ONLY", "POSTED", "FEED DELETED" }));
        Assert.That(payments["FEED ONLY"].Record, Is.Null);
        Assert.That(payments["FEED ONLY"].SlackUrl, Is.EqualTo($"https://team.slack.com/archives/CFEED/p{onlyInFeed.SourceTs.Replace(".", "")}"));
        Assert.That(payments["POSTED"].SlackUrl, Is.EqualTo("https://team.slack.com/archives/CMATCH/p1795960000000200"));
        Assert.That(payments["FEED DELETED"].Notification.Amount, Is.EqualTo(5.50m));
    }

    [Test]
    public void Leaves_out_duplicate_pushes_unless_they_have_their_own_post()
    {
        var state = new SlackWalletState();
        state.SetResolved("CFEED", "CMATCH", "UBOT", "https://team.slack.com/");
        var original = new WalletNotification("1795960000.000100", "PRET A MANGER", 3.50m, "Coop Debit Card", null, new DateTimeOffset(2026, 11, 10, 12, 0, 0, TimeSpan.Zero));
        var duplicate = original with { SourceTs = "1795960060.000100", PaidAt = original.PaidAt.AddMinutes(1) };
        var oldDuplicateWithPost = original with { SourceTs = "1795960120.000100", PaidAt = original.PaidAt.AddMinutes(2) };
        var later = original with { SourceTs = "1795961000.000100", PaidAt = original.PaidAt.AddMinutes(30) };
        foreach (var n in new[] { original, duplicate, oldDuplicateWithPost, later })
        {
            state.FeedPayments[n.SourceTs] = n;
        }
        state.SetRecord(WalletMatchRecord.For("CFEED", oldDuplicateWithPost), postTs: "1795960200.000200");

        var payments = new SlackWalletPaymentStore(state).GetPayments().Select(p => p.Notification.SourceTs);

        Assert.That(payments, Is.EquivalentTo(new[] { original.SourceTs, oldDuplicateWithPost.SourceTs, later.SourceTs }));
    }

    [Test]
    public void Pending_posts_are_those_with_a_post_and_no_pick_oldest_first()
    {
        var state = new SlackWalletState();
        var section = new SectionHeader(1, "Coffee", CategoryHeader.Restaurants, WalletTestData.Nov);
        var pendingLater = WalletMatchRecord.For("CFEED", WalletTestData.Notification(10, 1m));
        var pendingEarlier = WalletMatchRecord.For("CFEED", WalletTestData.Notification(10, 2m));
        var picked = WalletMatchRecord.For("CFEED", WalletTestData.Notification(10, 3m))
            .WithPick(new WalletPickResult(section, "PRET*", null, OnceOnly: true, RuleAdded: false), DateTimeOffset.UnixEpoch);
        var ignored = WalletMatchRecord.For("CFEED", WalletTestData.Notification(10, 4m)).WithIgnore(DateTimeOffset.UnixEpoch);
        var noPost = WalletMatchRecord.For("CFEED", WalletTestData.Notification(10, 5m));
        state.SetRecord(pendingLater, postTs: "1795960010.000100");
        state.SetRecord(pendingEarlier, postTs: "1795960009.000100");
        state.SetRecord(picked, postTs: "1795960011.000100");
        state.SetRecord(ignored, postTs: "1795960012.000100");
        state.SetRecord(noPost, postTs: null);

        var pending = state.PendingPosts();

        Assert.That(pending.Select(p => p.Record.SourceTs), Is.EqualTo(new[] { pendingEarlier.SourceTs, pendingLater.SourceTs }));
        Assert.That(pending.Select(p => p.PostTs), Is.EqualTo(new[] { "1795960009.000100", "1795960010.000100" }));
    }

    private static SlackWalletState RepeatPostsState(out WalletNotification[] copies)
    {
        var state = new SlackWalletState();
        var first = new WalletNotification("1795960000.000100", "Asda Cafe", 65.17m, "Coop Debit Card", null, new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero));
        copies = [first, first with { SourceTs = "1795960010.000100" }, first with { SourceTs = "1795960020.000100" }];
        var different = first with { SourceTs = "1795960015.000100", Merchant = "Asda Stores Limited", Amount = 1m };
        var muchLater = first with { SourceTs = "1795963600.000100", PaidAt = first.PaidAt.AddHours(1) };
        foreach (var n in copies.Append(different).Append(muchLater))
        {
            state.FeedPayments[n.SourceTs] = n;
            state.SetRecord(WalletMatchRecord.For("CFEED", n), postTs: "9" + n.SourceTs);
        }
        return state;
    }

    [Test]
    public void Repeat_posts_are_all_but_the_first_copy()
    {
        var state = RepeatPostsState(out var copies);

        var repeats = state.PendingRepeatPosts(WalletDuplicates.DefaultWindow);

        Assert.That(repeats.Select(r => (r.PostTs, r.KeptTs)), Is.EqualTo(new[]
        {
            ("9" + copies[1].SourceTs, copies[0].SourceTs),
            ("9" + copies[2].SourceTs, copies[0].SourceTs)
        }));
    }

    [Test]
    public void Repeat_posts_keep_the_resolved_copy_instead_of_the_first()
    {
        var state = RepeatPostsState(out var copies);
        state.SetRecord(WalletMatchRecord.For("CFEED", copies[1]).WithIgnore(DateTimeOffset.UnixEpoch), postTs: null);

        var repeats = state.PendingRepeatPosts(WalletDuplicates.DefaultWindow);

        Assert.That(repeats.Select(r => (r.Record.SourceTs, r.KeptTs)), Is.EqualTo(new[]
        {
            (copies[0].SourceTs, copies[1].SourceTs),
            (copies[2].SourceTs, copies[1].SourceTs)
        }));
    }

    [Test]
    public void Repeat_posts_are_found_when_the_feed_messages_are_gone()
    {
        var state = RepeatPostsState(out var copies);
        state.FeedPayments.Clear();

        var repeats = state.PendingRepeatPosts(WalletDuplicates.DefaultWindow);

        Assert.That(repeats.Select(r => r.Record.SourceTs), Is.EqualTo(new[] { copies[1].SourceTs, copies[2].SourceTs }));
    }

    [Test]
    public void Updating_a_record_keeps_its_post_ts()
    {
        var state = new SlackWalletState();
        var n = WalletTestData.Notification(10, 3.50m);
        state.SetRecord(WalletMatchRecord.For("CFEED", n), postTs: "1.2");

        state.SetRecord(WalletMatchRecord.For("CFEED", n) with { PickedSection = "Coffee" }, postTs: null);

        Assert.That(state.MatchRecords[n.SourceTs].PostTs, Is.EqualTo("1.2"));
        Assert.That(state.MatchRecords[n.SourceTs].Record.PickedSection, Is.EqualTo("Coffee"));
    }
}
