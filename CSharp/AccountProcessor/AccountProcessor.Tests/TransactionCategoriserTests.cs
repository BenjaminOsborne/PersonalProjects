using System.Collections.Immutable;
using AccountProcessor.Core.Services;
using AccountProcessor.Core.Wallet;
using NUnit.Framework;
using static AccountProcessor.Tests.TestModelBuilder;

namespace AccountProcessor.Tests;

public class TransactionCategoriserTests
{
    private static readonly DateOnly _oct = new(2026, 10, 1);
    private static readonly DateOnly _nov = new(2026, 11, 1);

    private static Transaction Trans(int day, string description, decimal amount = -10m, DateOnly? month = null) =>
        new((month ?? _oct).AddDays(day - 1), description, amount);

    private static (TransactionCategoriser Categoriser, InMemoryModelStore Store) Create(MatchModel? model)
    {
        var store = new InMemoryModelStore(model);
        return (new TransactionCategoriser(store, new NoWalletPaymentStore()), store);
    }

    private static CategorisationResult Categorise(MatchModel model, DateOnly month, params Transaction[] transactions) =>
        Create(model).Categoriser.Categorise(new CategoriseRequest([..transactions], month));

    #region Categorise

    [Test]
    public void Categorise_only_includes_transactions_in_requested_month()
    {
        var model = Model(Category(CategoryHeader.Supermarkets, Section(CategoryHeader.Supermarkets, 0, "Supermarket", null, Pattern("Tesco*"))));

        var result = Categorise(model, _oct,
            Trans(5, "TESCO STORES"),
            Trans(5, "TESCO STORES", month: _nov),
            Trans(6, "Unknown Shop"),
            Trans(6, "Unknown Shop", month: _nov));

        Assert.That(result.Matched.Select(x => x.Transaction.Date), Is.All.Matches<DateOnly>(d => d.Month == 10));
        Assert.That(result.UnMatched.Select(x => x.Transaction.Date), Is.All.Matches<DateOnly>(d => d.Month == 10));
        Assert.That(result.Matched, Has.Length.EqualTo(1));
        Assert.That(result.UnMatched, Has.Length.EqualTo(1));
    }

    [Test]
    public void Categorise_matching_is_case_insensitive()
    {
        var model = Model(Category(CategoryHeader.InternetShops, Section(CategoryHeader.InternetShops, 0, "Online", null, Pattern("vinted"))));

        var result = Categorise(model, _oct, Trans(1, "VINTED"));

        Assert.That(result.Matched.Single().SectionMatch.Section.Name, Is.EqualTo("Online"));
    }

    [Test]
    public void Categorise_prefers_fewer_wildcards_then_shorter_pattern()
    {
        var cat = CategoryHeader.InternetShops;
        var model = Model(Category(cat,
            Section(cat, 0, "TwoWildcards", null, Pattern("*Amazon*")),
            Section(cat, 1, "OneWildcardLong", null, Pattern("Amazon Marketplace*")),
            Section(cat, 2, "OneWildcardShort", null, Pattern("Amazon*"))));

        var matched = Categorise(model, _oct, Trans(1, "Amazon Marketplace UK")).Matched.Single();

        Assert.That(matched.SectionMatches.Select(x => x.Section.Name),
            Is.EqualTo(new[] { "OneWildcardShort", "OneWildcardLong", "TwoWildcards" }));
        Assert.That(matched.SectionMatch.Section.Name, Is.EqualTo("OneWildcardShort"));
    }

    [Test]
    public void Categorise_prefers_exact_date_match_over_pattern_match()
    {
        var cat = CategoryHeader.InternetShops;
        var model = Model(Category(cat,
            Section(cat, 0, "Online", null, Pattern("Vinted")),
            Section(cat, 1, "Gifts", null, Once("Vinted", Trans(3, "x").Date))));

        var result = Categorise(model, _oct, Trans(3, "Vinted"), Trans(4, "Vinted"));

        var byDay = result.Matched.ToImmutableDictionary(x => x.Transaction.Date.Day, x => x.SectionMatch.Section.Name);
        Assert.That(byDay[3], Is.EqualTo("Gifts"));
        Assert.That(byDay[4], Is.EqualTo("Online"));
    }

    [Test]
    public void Categorise_prefers_month_specific_section_over_general_section()
    {
        var cat = CategoryHeader.TravelTrips;
        var model = Model(Category(cat,
            Section(cat, 0, "Petrol", null, Pattern("Shell*")),
            Section(cat, 1, "Holiday", _oct, Pattern("*Shell*")))); //More wildcards, but month-specific so wins

        var octResult = Categorise(model, _oct, Trans(1, "Shell Garage"));
        var novResult = Categorise(model, _nov, Trans(1, "Shell Garage", month: _nov));

        Assert.That(octResult.Matched.Single().SectionMatch.Section.Name, Is.EqualTo("Holiday"));
        Assert.That(novResult.Matched.Single().SectionMatch.Section.Name, Is.EqualTo("Petrol"),
            "October-only section must not match November transactions");
    }

    [Test]
    public void Categorise_unmatched_with_no_history_has_no_suggestion()
    {
        var model = Model(Category(CategoryHeader.InternetShops, Section(CategoryHeader.InternetShops, 0, "Online", null, Pattern("Vinted"))));

        var unmatched = Categorise(model, _oct, Trans(1, "Something New")).UnMatched.Single();

        Assert.That(unmatched.SuggestedMatch, Is.Null);
    }

    [Test]
    public void Categorise_previous_match_once_is_suggested_for_unmatched_transaction()
    {
        var cat = CategoryHeader.Manual;
        var model = Model(Category(cat, Section(cat, 0, "Manual", null, Once("Bank Transfer", Trans(2, "x").Date))));

        var unmatched = Categorise(model, _oct, Trans(20, "Bank Transfer")).UnMatched.Single();

        Assert.That(unmatched.SuggestedMatch, Is.Not.Null);
        Assert.That(unmatched.SuggestedMatch!.SuggestedSection.Name, Is.EqualTo("Manual"));
        Assert.That(unmatched.SuggestedMatch.SuggestedPattern, Is.EqualTo("Bank Transfer"));
        Assert.That(unmatched.SuggestedMatch.SuggestedMatchOnce, Is.True);
    }

    [Test]
    public void Categorise_suggestion_excludes_sections_not_usable_in_month()
    {
        var cat = CategoryHeader.TravelTrips;
        var septDate = new DateOnly(2026, 9, 10);
        var model = Model(Category(cat,
            Section(cat, 0, "Petrol", null),
            Section(cat, 1, "Holiday", new DateOnly(2026, 9, 1), Once("Hotel Booking", septDate))));

        var unmatched = Categorise(model, _oct, Trans(10, "Hotel Booking")).UnMatched.Single();

        Assert.That(unmatched.SuggestedMatch, Is.Null, "Previous match was in a September-only section");
    }

    #endregion

    #region ApplyMatch / MatchOnce

    [Test]
    public void ApplyMatch_adds_match_persists_and_then_categorises()
    {
        var cat = CategoryHeader.InternetShops;
        var model = Model(Category(cat, Section(cat, 0, "Online", null)));
        var (categoriser, store) = Create(model);
        var transaction = Trans(1, "EDEN ECOMMERCE");

        var result = categoriser.ApplyMatch(new MatchRequest(transaction, model.FindSection("Online"), MatchOn: "EDEN*", OverrideDescription: "Eden"));

        Assert.That(result.IsSuccess, Is.True, result.Error);
        Assert.That(store.WriteCount, Is.EqualTo(1));
        var added = store.Model!.MatchesFor("Online").Single();
        Assert.That(added.Pattern, Is.EqualTo("EDEN*"));
        Assert.That(added.OverrideDescription, Is.EqualTo("Eden"));
        Assert.That(added.ExactDate, Is.Null);
        Assert.That(added.CreatedAt, Is.Not.Null);

        var categorised = new TransactionCategoriser(store, new NoWalletPaymentStore()).Categorise(new([transaction, Trans(9, "EDEN ECOMMERCE LTD")], _oct));
        Assert.That(categorised.UnMatched, Is.Empty);
        Assert.That(categorised.Matched.Select(x => x.SectionMatch.Match.GetDescription()), Is.All.EqualTo("Eden"));
    }

    [Test]
    public void ApplyMatch_fails_when_pattern_does_not_match_transaction()
    {
        var cat = CategoryHeader.InternetShops;
        var model = Model(Category(cat, Section(cat, 0, "Online", null)));
        var (categoriser, store) = Create(model);

        var result = categoriser.ApplyMatch(new MatchRequest(Trans(1, "Vinted"), model.FindSection("Online"), MatchOn: "Amazon*", OverrideDescription: null));

        Assert.That(result.IsSuccess, Is.False);
        Assert.That(result.Error, Does.Contain("Does not match"));
        Assert.That(store.WriteCount, Is.EqualTo(0));
    }

    [TestCase(null, null, "Pattern must be defined")]
    [TestCase("", null, "Pattern must be defined")]
    [TestCase("V*", null, "at least 3 characters")]
    [TestCase("Vinted", "ab", "Override Description")]
    public void ApplyMatch_fails_for_invalid_match(string? matchOn, string? overrideDescription, string expectedError)
    {
        var cat = CategoryHeader.InternetShops;
        var model = Model(Category(cat, Section(cat, 0, "Online", null)));
        var (categoriser, store) = Create(model);

        var result = categoriser.ApplyMatch(new MatchRequest(Trans(1, "Vinted"), model.FindSection("Online"), matchOn, overrideDescription));

        Assert.That(result.IsSuccess, Is.False);
        Assert.That(result.Error, Does.Contain(expectedError));
        Assert.That(store.WriteCount, Is.EqualTo(0));
    }

    [Test]
    public void ApplyMatch_fails_for_unknown_section()
    {
        var cat = CategoryHeader.InternetShops;
        var model = Model(Category(cat, Section(cat, 0, "Online", null)));
        var (categoriser, _) = Create(model);
        var unknown = new SectionHeader(5, "Not There", cat, null);

        var result = categoriser.ApplyMatch(new MatchRequest(Trans(1, "Vinted"), unknown, "Vinted", null));

        Assert.That(result.IsSuccess, Is.False);
        Assert.That(result.Error, Does.Contain("Could not find matching Section"));
    }

    [Test]
    public void MatchOnce_defaults_pattern_to_description_and_only_matches_that_date()
    {
        var cat = CategoryHeader.Manual;
        var model = Model(Category(cat, Section(cat, 0, "Manual", null)));
        var (categoriser, store) = Create(model);
        var transaction = Trans(7, "Cash Withdrawal");

        var result = categoriser.MatchOnce(new MatchRequest(transaction, model.FindSection("Manual"), MatchOn: null, OverrideDescription: null));

        Assert.That(result.IsSuccess, Is.True, result.Error);
        var added = store.Model!.MatchesFor("Manual").Single();
        Assert.That(added.Pattern, Is.EqualTo("Cash Withdrawal"));
        Assert.That(added.ExactDate, Is.EqualTo(transaction.Date));

        var categorised = new TransactionCategoriser(store, new NoWalletPaymentStore()).Categorise(new([transaction, Trans(8, "Cash Withdrawal")], _oct));
        Assert.That(categorised.Matched.Single().Transaction.Date, Is.EqualTo(transaction.Date));
        Assert.That(categorised.UnMatched.Single().SuggestedMatch?.SuggestedMatchOnce, Is.True);
    }

    #endregion

    #region AddSection / DeleteMatch

    [Test]
    public void AddSection_appends_section_with_next_order_and_persists()
    {
        var cat = CategoryHeader.House;
        var model = Model(Category(cat, Section(cat, 0, "House & Garage"), Section(cat, 1, "Childcare")));
        var (categoriser, store) = Create(model);

        var result = categoriser.AddSection(new AddSectionRequest(cat, "Exercise", MatchMonthOnly: null));

        Assert.That(result.IsSuccess, Is.True, result.Error);
        Assert.That(result.Result!.Order, Is.EqualTo(2));
        Assert.That(result.Result.Parent, Is.SameAs(cat));
        Assert.That(store.WriteCount, Is.EqualTo(1));
        Assert.That(store.Model!.Categories.Single().Sections.Select(x => x.Section.Name), Has.Member("Exercise"));
    }

    [Test]
    public void AddSection_clashing_name_fails_unless_for_a_different_specific_month()
    {
        var cat = CategoryHeader.TravelTrips;
        var model = Model(Category(cat, Section(cat, 0, "Transport"), Section(cat, 1, "Holiday", _oct)));
        var (categoriser, store) = Create(model);

        Assert.That(categoriser.AddSection(new(cat, "Transport", null)).IsSuccess, Is.False, "General section already exists");
        Assert.That(categoriser.AddSection(new(cat, "Transport", _nov)).IsSuccess, Is.False, "General section clashes with any month");
        Assert.That(categoriser.AddSection(new(cat, "Holiday", _oct)).IsSuccess, Is.False, "Same month-specific section");
        Assert.That(categoriser.AddSection(new(cat, "Holiday", _nov)).IsSuccess, Is.True, "Different month is allowed");
        Assert.That(store.WriteCount, Is.EqualTo(1));
    }

    [Test]
    public void AddSection_fails_when_category_not_in_model()
    {
        var model = Model(Category(CategoryHeader.House, Section(CategoryHeader.House, 0, "House & Garage")));
        var (categoriser, _) = Create(model);

        var result = categoriser.AddSection(new(CategoryHeader.Bills, "Water", null));

        Assert.That(result.IsSuccess, Is.False);
        Assert.That(result.Error, Does.Contain("Could not find matching Category"));
    }

    [Test]
    public void DeleteMatch_removes_existing_match_and_fails_for_unknown()
    {
        var cat = CategoryHeader.InternetShops;
        var model = Model(Category(cat, Section(cat, 0, "Online", null, Pattern("Vinted"), Pattern("Amazon*"))));
        var (categoriser, store) = Create(model);
        var section = model.FindSection("Online");

        var deleted = categoriser.DeleteMatch(new DeleteMatchRequest(section, Pattern("Vinted")));
        var missing = categoriser.DeleteMatch(new DeleteMatchRequest(section, Pattern("Vinted")));

        Assert.That(deleted.IsSuccess, Is.True, deleted.Error);
        Assert.That(missing.IsSuccess, Is.False);
        Assert.That(store.Model!.MatchesFor("Online").Select(x => x.Pattern), Is.EqualTo(new[] { "Amazon*" }));
        Assert.That(store.WriteCount, Is.EqualTo(1));
    }

    #endregion

    #region GetSelectorData

    [Test]
    public void GetSelectorData_when_model_not_available()
    {
        var (categoriser, _) = Create(null);

        Assert.That(categoriser.CanCategoriseTransactions(), Is.False);
        Assert.That(categoriser.GetSelectorData(_oct).IsModelLoaded, Is.False);
    }

    [Test]
    public void GetSelectorData_filters_month_sections_orders_and_reports_last_used()
    {
        var older = new DateTime(2026, 1, 1);
        var newer = new DateTime(2026, 6, 1);
        var model = Model(
            Category(CategoryHeader.TravelTrips,
                Section(CategoryHeader.TravelTrips, 0, "Transport"),
                Section(CategoryHeader.TravelTrips, 1, "Holiday", _nov)),
            Category(CategoryHeader.Income,
                Section(CategoryHeader.Income, 0, "Salary", null, Pattern("Acme Pay", createdAt: older), Pattern("Acme Bonus", createdAt: newer), Pattern("Legacy"))));
        var (categoriser, _) = Create(model);

        var data = categoriser.GetSelectorData(_oct);

        Assert.That(data.IsModelLoaded, Is.True);
        Assert.That(data.Categories!.Value.Select(x => x.Name), Is.EqualTo(new[] { "Income", "Travel & Trips" }));
        Assert.That(data.Sections!.Value.Select(x => x.Header.Name), Is.EqualTo(new[] { "Salary", "Transport" }), "Holiday is November only");
        Assert.That(data.Sections!.Value[0].LastUsed, Is.EqualTo(newer));
        Assert.That(data.Sections!.Value[1].LastUsed, Is.Null);
    }

    [Test]
    public void RecentSections_are_most_recent_first_and_exclude_never_used()
    {
        var used = Enumerable.Range(1, 6).Select(day => ($"S{day}", (DateTime?)new DateTime(2026, 1, day))).ToList();
        used.Insert(2, ("Never", null));

        Assert.That(RecentSections.Top(used, x => x.Item2).Select(x => x.Item1), Is.EqualTo(new[] { "S6", "S5", "S4", "S3" }));
    }

    #endregion
}
