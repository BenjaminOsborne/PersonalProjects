using System.Collections.Immutable;
using AccountProcessor.Core.Services;
using AccountProcessor.Core.Wallet;
using AccountProcessor.Slack;
using NUnit.Framework;
using SlackNet.Blocks;
using static AccountProcessor.Tests.TestModelBuilder;

namespace AccountProcessor.Tests;

public class WalletNotificationParserTests
{
    private const string SampleTs = "1795959000.000100"; //2026-11-29T11:30:00Z

    /// <summary> Raw Slack text, as received via the API (links use Slack's &lt;url|text&gt; format) </summary>
    private const string Sample =
        ":credit_card: CO-OP GROUP FOOD RETAI\n" +
        "£6.01 with Coop Debit Card\n" +
        ":round_pushpin: <http://maps.google.com/maps?q=52.9638723,-1.2282417&amp;center=52.9638723,-1.2282417|Map> (±100 m)\n" +
        "owner=ben · device=pixel-8 · at=2026-11-29T11:47:12+00:00 · v=1";

    [Test]
    public void Parses_sample_message()
    {
        var result = WalletNotificationParser.Parse(Sample, SampleTs);

        Assert.That(result.IsSuccess, Is.True, result.Error);
        var n = result.Result!;
        Assert.That(n.SourceTs, Is.EqualTo(SampleTs));
        Assert.That(n.Merchant, Is.EqualTo("CO-OP GROUP FOOD RETAI"));
        Assert.That(n.Amount, Is.EqualTo(6.01m));
        Assert.That(n.Card, Is.EqualTo("Coop Debit Card"));
        Assert.That(n.MapUrl, Is.EqualTo("http://maps.google.com/maps?q=52.9638723,-1.2282417&center=52.9638723,-1.2282417"));
        Assert.That(n.PaidAt, Is.EqualTo(new DateTimeOffset(2026, 11, 29, 11, 47, 12, TimeSpan.Zero)));
        Assert.That(n.ToTransaction(), Is.EqualTo(new Transaction(new DateOnly(2026, 11, 29), "CO-OP GROUP FOOD RETAI", -6.01m)));
    }

    [TestCase("*CO-OP GROUP FOOD RETAI*")]
    [TestCase("_CO-OP GROUP FOOD RETAI_")]
    [TestCase(" * CO-OP GROUP FOOD RETAI * ")]
    public void Strips_slack_formatting_from_merchant(string formatted)
    {
        var result = WalletNotificationParser.Parse(Sample.Replace("CO-OP GROUP FOOD RETAI", formatted), SampleTs);

        Assert.That(result.Result!.Merchant, Is.EqualTo("CO-OP GROUP FOOD RETAI"));
    }

    [Test]
    public void Parses_markdown_style_link()
    {
        var text = Sample.Replace("<http://maps.google.com/maps?q=52.9638723,-1.2282417&amp;center=52.9638723,-1.2282417|Map>", "[Map](http://maps.google.com/maps?q=1,2)");

        Assert.That(WalletNotificationParser.Parse(text, SampleTs).Result!.MapUrl, Is.EqualTo("http://maps.google.com/maps?q=1,2"));
    }

    [Test]
    public void Falls_back_to_slack_time_if_at_is_missing_or_a_placeholder()
    {
        var placeholder = Sample.Replace("at=2026-11-29T11:47:12+00:00", "at=[time_iso]");
        var missing = Sample.Replace(" · at=2026-11-29T11:47:12+00:00", "");

        var expected = DateTimeOffset.FromUnixTimeSeconds(1795959000);
        Assert.That(WalletNotificationParser.Parse(placeholder, SampleTs).Result!.PaidAt, Is.EqualTo(expected));
        Assert.That(WalletNotificationParser.Parse(missing, SampleTs).Result!.PaidAt, Is.EqualTo(expected));
    }

    [Test]
    public void Payment_date_is_in_uk_time()
    {
        //00:30 BST on 1 Jul is still 30 Jun in UTC
        var text = Sample.Replace("at=2026-11-29T11:47:12+00:00", "at=2026-06-30T23:30:00Z");

        Assert.That(WalletNotificationParser.Parse(text, SampleTs).Result!.PaidOnDate, Is.EqualTo(new DateOnly(2026, 7, 1)));
    }

    [Test]
    public void Location_and_footer_are_optional()
    {
        var result = WalletNotificationParser.Parse(":credit_card: TESCO STORES 1234\n£1,234.50 with Coop Debit Card", SampleTs);

        Assert.That(result.IsSuccess, Is.True, result.Error);
        Assert.That(result.Result!.Amount, Is.EqualTo(1234.50m));
        Assert.That(result.Result.MapUrl, Is.Null);
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("hello world")]
    [TestCase(":credit_card: TESCO\nno amount here")]
    [TestCase("£6.01 with Coop Debit Card")]
    public void Rejects_unrecognised_messages(string? text) =>
        Assert.That(WalletNotificationParser.Parse(text, SampleTs).IsSuccess, Is.False);
}

public class WalletMatchServiceTests
{
    private static readonly DateOnly _nov = new(2026, 11, 1);
    private static readonly DateOnly _dec = new(2026, 12, 1);

    private static WalletNotification Payment(string merchant, int day = 29, decimal amount = 6.01m) =>
        new("1795959000.000100", merchant, amount, "Coop Debit Card", null, new DateTimeOffset(2026, 11, day, 12, 0, 0, TimeSpan.Zero));

    private static (WalletMatchService Service, InMemoryModelStore Store) Create(MatchModel model)
    {
        var store = new InMemoryModelStore(model);
        return (new WalletMatchService(new TransactionCategoriser(store, new NoWalletPaymentStore())), store);
    }

    private static MatchModel TestModel() => Model(
        Category(CategoryHeader.Supermarkets,
            Section(CategoryHeader.Supermarkets, 0, "Supermarket", null, Pattern("TESCO STORES*"), Once("CO-OP GROUP FOOD RETAI", new DateOnly(2026, 10, 3)))),
        Category(CategoryHeader.Restaurants,
            Section(CategoryHeader.Restaurants, 0, "Coffee"),
            Section(CategoryHeader.Restaurants, 1, "Birthday meal", _dec)));

    [Test]
    public void Evaluate_matched_when_a_rule_matches()
    {
        var (service, _) = Create(TestModel());

        var result = service.Evaluate(Payment("TESCO STORES 1234"));

        Assert.That(result, Is.TypeOf<WalletEvaluation.Matched>());
        Assert.That(((WalletEvaluation.Matched)result).Section.Name, Is.EqualTo("Supermarket"));
    }

    [Test]
    public void Evaluate_matches_bold_wallet_title_from_record_posted_before_fix()
    {
        var model = Model(Category(CategoryHeader.Supermarkets,
            Section(CategoryHeader.Supermarkets, 0, "Supermarket", null, Pattern("CO-OP GROUP *", "Co-op Supermarket"))));
        var (service, _) = Create(model);
        var oldRecord = WalletMatchRecord.For("C123", Payment("*CO-OP GROUP FOOD RETAI*"));

        Assert.That(service.Evaluate(oldRecord.ToNotification()), Is.TypeOf<WalletEvaluation.Matched>());
    }

    [Test]
    public void Evaluate_unmatched_with_suggestion_from_previous_one_off_match()
    {
        var (service, _) = Create(TestModel());

        var result = (WalletEvaluation.Unmatched)service.Evaluate(Payment("CO-OP GROUP FOOD RETAI"));

        Assert.That(result.Suggestion!.SuggestedSection.Name, Is.EqualTo("Supermarket"));
        Assert.That(result.Suggestion.SuggestedMatchOnce, Is.True);
    }

    [Test]
    public void Evaluate_unmatched_without_suggestion()
    {
        var (service, _) = Create(TestModel());

        Assert.That(((WalletEvaluation.Unmatched)service.Evaluate(Payment("PRET A MANGER"))).Suggestion, Is.Null);
    }

    [Test]
    public void Section_options_only_include_sections_for_the_month()
    {
        var (service, _) = Create(TestModel());

        Assert.That(service.GetSectionOptions(_nov).Select(o => o.Label),
            Is.EqualTo(new[] { "Supermarkets: Supermarket", "Restaurants: Coffee" }));
        Assert.That(service.GetSectionOptions(_dec).Select(o => o.Label),
            Does.Contain("Restaurants: Birthday meal (Dec 26)"));
    }

    [Test]
    public void Section_options_carry_when_each_section_was_last_used()
    {
        var used = new DateTime(2026, 6, 1);
        var model = Model(
            Category(CategoryHeader.Restaurants,
                Section(CategoryHeader.Restaurants, 0, "Coffee", null, Pattern("PRET*", createdAt: used)),
                Section(CategoryHeader.Restaurants, 1, "Lunch")));
        var (service, _) = Create(model);

        Assert.That(service.GetSectionOptions(_nov).Select(o => (o.Section.Name, o.LastUsed)),
            Is.EqualTo(new[] { ("Coffee", (DateTime?)used), ("Lunch", null) }));
    }

    [Test]
    public void ApplyPick_rule_writes_match_to_model()
    {
        var (service, store) = Create(TestModel());
        var coffee = service.GetSectionOptions(_nov).Single(o => o.Section.Name == "Coffee").Value;

        var result = service.ApplyPick(Payment("PRET A MANGER 123"), new WalletPick(coffee, "PRET A MANGER*", "Pret", OnceOnly: false));

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(result.Success!.RuleAdded, Is.True);
        var match = store.Model!.MatchesFor("Coffee").Single();
        Assert.That((match.Pattern, match.OverrideDescription, match.ExactDate), Is.EqualTo(("PRET A MANGER*", "Pret", (DateOnly?)null)));
        Assert.That(service.Evaluate(Payment("PRET A MANGER 456")), Is.TypeOf<WalletEvaluation.Matched>());
    }

    [Test]
    public void ApplyPick_once_only_does_not_write_to_model()
    {
        var (service, store) = Create(TestModel());
        var coffee = service.GetSectionOptions(_nov).Single(o => o.Section.Name == "Coffee").Value;

        var result = service.ApplyPick(Payment("PRET A MANGER 123"), new WalletPick(coffee, MatchOn: null, Description: " ", OnceOnly: true));

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(result.Success!.MatchOn, Is.EqualTo("PRET A MANGER 123"), "Blank Match On defaults to merchant");
        Assert.That(result.Success.Description, Is.Null);
        Assert.That(result.Success.RuleAdded, Is.False);
        Assert.That(store.WriteCount, Is.Zero);
    }

    [Test]
    public void ApplyPick_reports_field_errors()
    {
        var (service, store) = Create(TestModel());

        var noSection = service.ApplyPick(Payment("PRET A MANGER"), new WalletPick(null, "PRET*", null, false));
        var notMatching = service.ApplyPick(Payment("PRET A MANGER"), new WalletPick("x", "COSTA*", null, false));
        var badDescription = service.ApplyPick(Payment("PRET A MANGER"), new WalletPick(null, "PRET*", "ab", false));
        var monthMismatch = service.ApplyPick(Payment("PRET A MANGER"), new WalletPick(
            WalletSectionOption.KeyFor(TestModel().FindSection("Birthday meal", _dec)), "PRET*", null, false));

        Assert.That(noSection.Error!.Errors.Keys, Is.EquivalentTo(new[] { WalletPickField.Section }));
        Assert.That(notMatching.Error!.Errors.Keys, Is.EquivalentTo(new[] { WalletPickField.Section, WalletPickField.MatchOn }));
        Assert.That(notMatching.Error.Errors[WalletPickField.MatchOn], Does.Contain("PRET A MANGER"));
        Assert.That(badDescription.Error!.Errors.Keys, Does.Contain(WalletPickField.Description));
        Assert.That(monthMismatch.Error!.Errors.Keys, Is.EquivalentTo(new[] { WalletPickField.Section }), "December section can't be used for a November payment");
        Assert.That(store.WriteCount, Is.Zero);
    }
}

public class WalletFeedPlannerTests
{
    private static FeedMessage Msg(params string[] botReactions) => new("1.0", "text", [..botReactions]);

    [Test]
    public void New_message_is_processed() =>
        Assert.That(WalletFeedPlanner.Plan(Msg(), new HashSet<string>()), Is.EqualTo(FeedAction.Process));

    [Test]
    public void Message_with_bot_tick_is_skipped() =>
        Assert.That(WalletFeedPlanner.Plan(Msg(WalletFeedPlanner.ReactionMatched), new HashSet<string>()), Is.EqualTo(FeedAction.Skip));

    [Test]
    public void Message_with_bot_ignored_reaction_is_skipped() =>
        Assert.That(WalletFeedPlanner.Plan(Msg(WalletFeedPlanner.ReactionIgnored), new HashSet<string>()), Is.EqualTo(FeedAction.Skip));

    [Test]
    public void Message_awaiting_pick_with_post_is_skipped() =>
        Assert.That(WalletFeedPlanner.Plan(Msg(WalletFeedPlanner.ReactionNeedsMatch), new HashSet<string> { "1.0" }), Is.EqualTo(FeedAction.Skip));

    [Test]
    public void Message_awaiting_pick_whose_post_was_deleted_is_reprocessed() =>
        Assert.That(WalletFeedPlanner.Plan(Msg(WalletFeedPlanner.ReactionNeedsMatch), new HashSet<string>()), Is.EqualTo(FeedAction.Process));

    [Test]
    public void Message_with_bot_duplicate_reaction_is_skipped() =>
        Assert.That(WalletFeedPlanner.Plan(Msg(WalletFeedPlanner.ReactionDuplicate), new HashSet<string>()), Is.EqualTo(FeedAction.Skip));

    [Test]
    public void Already_posted_but_not_reacted_only_gets_reaction() =>
        Assert.That(WalletFeedPlanner.Plan(Msg("thumbsup"), new HashSet<string> { "1.0" }), Is.EqualTo(FeedAction.MarkNeedsMatch));
}

public class WalletSlackTests
{
    private static WalletMatchRecord Record() => WalletMatchRecord.For("C123",
        new WalletNotification("1795959000.000100", "CO-OP GROUP FOOD RETAI", 6.01m, "Coop Debit Card", "http://maps.google.com/maps?q=1,2", new DateTimeOffset(2026, 11, 29, 11, 47, 12, TimeSpan.Zero)));

    [Test]
    public void Record_survives_slack_metadata_round_trip()
    {
        var section = new SectionHeader(1, "Coffee", CategoryHeader.Restaurants, new DateOnly(2026, 11, 1));
        var record = Record().WithPick(new WalletPickResult(section, "CO-OP*", "Co-op", OnceOnly: true, RuleAdded: false), DateTimeOffset.UnixEpoch.AddDays(1));

        //As written to / read from Slack message metadata by SlackNet
        var viaSlackNet = SlackNet.JsonData.Parse(record.ToJson()).ToString();
        var restored = WalletMatchRecord.FromJson(viaSlackNet);

        Assert.That(restored, Is.EqualTo(record));
        Assert.That(restored!.ToNotification().PaidAt, Is.EqualTo(new DateTimeOffset(2026, 11, 29, 11, 47, 12, TimeSpan.Zero)));
        Assert.That(restored.IsPicked, Is.True);
    }

    [Test]
    public void Auto_match_records_rule_as_non_once_only_pick()
    {
        var section = new SectionHeader(0, "Supermarket", CategoryHeader.Supermarkets, null);
        var match = new Match(null, "CO-OP GROUP *", "Co-op Supermarket", null);

        var updated = Record().WithAutoMatch(section, match, DateTimeOffset.UnixEpoch);
        var (_, blocks) = WalletSlackBlocks.PickedPost(updated, permalink: null);

        Assert.That(updated.IsPicked, Is.True, "Not re-checked again on the next start-up");
        Assert.That((updated.PickedCategory, updated.PickedSection, updated.MatchOn, updated.Description, updated.OnceOnly, updated.AutoMatched),
            Is.EqualTo(("Supermarkets", "Supermarket", "CO-OP GROUP *", "Co-op Supermarket", (bool?)false, (bool?)true)));
        Assert.That(WalletMatchRecord.FromJson(updated.ToJson()), Is.EqualTo(updated));
        Assert.That(blocks.OfType<ContextBlock>().Single().Elements.OfType<Markdown>().Single().Text, Does.Contain("Matched by existing rule"));
    }

    [Test]
    public void Ignore_clears_pick_and_survives_round_trip()
    {
        var section = new SectionHeader(1, "Coffee", CategoryHeader.Restaurants, null);
        var picked = Record().WithPick(new WalletPickResult(section, "CO-OP*", "Co-op", OnceOnly: false, RuleAdded: true), DateTimeOffset.UnixEpoch);

        var ignored = picked.WithIgnore(DateTimeOffset.UnixEpoch.AddDays(1));
        var (_, blocks) = WalletSlackBlocks.IgnoredPost(ignored, permalink: null);

        Assert.That((ignored.IsIgnored, ignored.IsPicked, ignored.IsResolved), Is.EqualTo((true, false, true)));
        Assert.That((ignored.PickedSection, ignored.MatchOn, ignored.Description, ignored.OnceOnly, ignored.PickedSectionKey), Is.EqualTo(((string?)null, (string?)null, (string?)null, (bool?)null, (string?)null)));
        Assert.That(WalletMatchRecord.FromJson(SlackNet.JsonData.Parse(ignored.ToJson()).ToString()), Is.EqualTo(ignored));
        Assert.That(blocks.OfType<ActionsBlock>().SelectMany(a => a.Elements).OfType<Button>().Select(b => b.ActionId),
            Is.EqualTo(new[] { WalletSlackBlocks.ActionOpenForm }), "Categorise… undoes the ignore");

        var repicked = ignored.WithPick(new WalletPickResult(section, "CO-OP*", null, OnceOnly: true, RuleAdded: false), DateTimeOffset.UnixEpoch);
        Assert.That((repicked.IsIgnored, repicked.IsPicked), Is.EqualTo((false, true)));
    }

    [Test]
    public void Button_values_fit_slack_limit()
    {
        var suggestion = new SuggestedMatch(new SectionHeader(0, "Supermarket", CategoryHeader.Supermarkets, null), "CO-OP GROUP FOOD RETAI", true);
        var (_, blocks) = WalletSlackBlocks.UnmatchedPost(Record(), "https://example.slack.com/archives/C123/p1795959000000100", suggestion);

        var buttons = blocks.OfType<ActionsBlock>().SelectMany(a => a.Elements).OfType<Button>().ToList();
        Assert.That(buttons.Select(b => b.ActionId), Is.EqualTo(new[] { WalletSlackBlocks.ActionOpenForm, WalletSlackBlocks.ActionAcceptSuggestion, WalletSlackBlocks.ActionIgnore }));
        Assert.That(buttons.Select(b => b.Value.Length), Is.All.LessThan(2000));

        var accept = WalletActionContext.FromJson(buttons[1].Value)!;
        Assert.That(accept.SectionValue, Is.EqualTo("Supermarkets|Supermarket|"));
        Assert.That(accept.Record, Is.EqualTo(Record()));
    }

    [Test]
    public void Form_round_trips_entered_values()
    {
        var section = new SectionHeader(0, "Coffee", CategoryHeader.Restaurants, null);
        var options = new[] { new WalletSectionOption(WalletSectionOption.KeyFor(section), WalletSectionOption.LabelFor(section), section, LastUsed: null) }.ToImmutableArray();
        var form = WalletSlackBlocks.Form(new WalletActionContext(Record()), options);

        Assert.That(form.PrivateMetadata!.Length, Is.LessThan(3000));
        var inputs = form.Blocks.OfType<InputBlock>().ToList();
        Assert.That(inputs.Select(i => i.BlockId), Is.EqualTo(new[]
        {
            WalletSlackBlocks.BlockSection, WalletSlackBlocks.BlockOnceOnly, WalletSlackBlocks.BlockMatchOn, WalletSlackBlocks.BlockDescription
        }));
        Assert.That(((PlainTextInput)inputs[2].Element).InitialValue, Is.EqualTo("CO-OP GROUP FOOD RETAI"));

        var state = new SlackNet.ViewState
        {
            Values = new()
            {
                [WalletSlackBlocks.BlockSection] = new() { [WalletSlackBlocks.BlockSection] = new StaticSelectValue { SelectedOption = new Option { Value = options[0].Value } } },
                [WalletSlackBlocks.BlockOnceOnly] = new() { [WalletSlackBlocks.BlockOnceOnly] = new CheckboxGroupValue { SelectedOptions = [new Option { Value = "once" }] } },
                [WalletSlackBlocks.BlockMatchOn] = new() { [WalletSlackBlocks.BlockMatchOn] = new PlainTextInputValue { Value = "CO-OP*" } },
                [WalletSlackBlocks.BlockDescription] = new() { [WalletSlackBlocks.BlockDescription] = new PlainTextInputValue { Value = null! } }
            }
        };
        Assert.That(WalletSlackBlocks.ReadForm(state), Is.EqualTo(new WalletPick(options[0].Value, "CO-OP*", null, OnceOnly: true)));
    }

    private static string? FormDescription(WalletMatchRecord record) =>
        ((PlainTextInput)WalletSlackBlocks.Form(new WalletActionContext(record), []).Blocks
            .OfType<InputBlock>()
            .Single(b => b.BlockId == WalletSlackBlocks.BlockDescription)
            .Element).InitialValue;

    [TestCase("THE PELICAN", "The Pelican")]
    [TestCase("*THE  PELICAN*", "The Pelican")]
    [TestCase("BP", null, Description = "Too short to be a valid description: left blank so the form can still be saved")]
    public void Form_description_defaults_to_camel_case_merchant(string merchant, string? expected)
    {
        var record = Record() with { Merchant = merchant };

        Assert.That(FormDescription(record), Is.EqualTo(expected));
        Assert.That(FormDescription(record.WithIgnore(DateTimeOffset.UnixEpoch)), Is.EqualTo(expected), "Ignored: no pick, so defaulted");
    }

    [TestCase("Lunch with Sam")]
    [TestCase(null)]
    public void Form_description_keeps_what_was_picked(string? description)
    {
        var section = new SectionHeader(1, "Coffee", CategoryHeader.Restaurants, null);
        var record = Record().WithPick(new WalletPickResult(section, "CO-OP*", description, OnceOnly: false, RuleAdded: true), DateTimeOffset.UnixEpoch);

        Assert.That(FormDescription(record), Is.EqualTo(description));
    }
}

public class WalletSlackFormSectionTests
{
    private static WalletSectionOption SectionOption(string name, int day)
    {
        var section = new SectionHeader(0, name, CategoryHeader.Restaurants, null);
        return new WalletSectionOption(WalletSectionOption.KeyFor(section), WalletSectionOption.LabelFor(section), section,
            day == 0 ? null : new DateTime(2026, 11, day));
    }

    private static StaticSelectMenu SectionSelect(ImmutableArray<WalletSectionOption> options, string? sectionValue = null)
    {
        var record = WalletMatchRecord.For("C123",
            new WalletNotification("1795959000.000100", "CO-OP GROUP FOOD RETAI", 6.01m, "Coop Debit Card", null, new DateTimeOffset(2026, 11, 29, 11, 47, 12, TimeSpan.Zero)));
        var form = WalletSlackBlocks.Form(new WalletActionContext(record, SectionValue: sectionValue), options);
        return (StaticSelectMenu)form.Blocks.OfType<InputBlock>().Single(b => b.BlockId == WalletSlackBlocks.BlockSection).Element;
    }

    private static string? ReadSection(string value) =>
        WalletSlackBlocks.ReadForm(new SlackNet.ViewState
        {
            Values = new()
            {
                [WalletSlackBlocks.BlockSection] = new() { [WalletSlackBlocks.BlockSection] = new StaticSelectValue { SelectedOption = new Option { Value = value } } }
            }
        }).SectionValue;

    [Test]
    public void Recently_used_sections_are_grouped_above_all_sections()
    {
        var options = new[]
        {
            SectionOption("Coffee", 3), SectionOption("Lunch", 0), SectionOption("Dinner", 9), SectionOption("Takeaway", 1),
            SectionOption("Pub", 5), SectionOption("Brunch", 7)
        }.ToImmutableArray();

        var select = SectionSelect(options, sectionValue: options[0].Value);

        Assert.That(select.Options, Is.Null.Or.Empty, "Slack allows options or option_groups, not both");
        Assert.That(select.OptionGroups.Select(g => g.Label.Text), Is.EqualTo(new[] { "Recently used", "All sections" }));
        Assert.That(select.OptionGroups[0].Options.Select(o => o.Text.Text),
            Is.EqualTo(new[] { "Restaurants: Dinner", "Restaurants: Brunch", "Restaurants: Pub", "Restaurants: Coffee" }));
        Assert.That(select.OptionGroups[1].Options.Select(o => o.Value), Is.EqualTo(options.Select(o => o.Value)), "All sections, in model order");

        var allValues = select.OptionGroups.SelectMany(g => g.Options).Select(o => o.Value).ToList();
        Assert.That(allValues, Is.Unique, "A recent section's copy at the top has its own value");
        Assert.That(select.InitialOption, Is.SameAs(select.OptionGroups[1].Options[0]), "Initial option is one of the menu's options");

        var dinner = options.Single(o => o.Section.Name == "Dinner").Value;
        Assert.That(select.OptionGroups.Select(g => ReadSection(g.Options.Single(o => o.Text.Text == "Restaurants: Dinner").Value)),
            Is.EqualTo(new[] { dinner, dinner }), "Either copy reads back as the same section");
    }

    [Test]
    public void No_group_when_no_section_has_been_used()
    {
        var select = SectionSelect([SectionOption("Coffee", 0), SectionOption("Lunch", 0)]);

        Assert.That(select.OptionGroups, Is.Null.Or.Empty);
        Assert.That(select.Options.Select(o => o.Text.Text), Is.EqualTo(new[] { "Restaurants: Coffee", "Restaurants: Lunch" }));
    }

    [Test]
    public void Both_groups_together_stay_within_slack_option_limit()
    {
        var options = Enumerable.Range(1, 120).Select(i => SectionOption($"S{i}", i % 28 + 1)).ToImmutableArray();

        Assert.That(SectionSelect(options).OptionGroups.Sum(g => g.Options.Count), Is.EqualTo(WalletMatchService.MaxOptions));
    }
}

public class WalletDuplicatesTests
{
    private static readonly DateTimeOffset _at = new(2026, 11, 29, 11, 47, 0, TimeSpan.Zero);
    private static readonly TimeSpan _window = WalletDuplicates.DefaultWindow;

    private static WalletNotification N(string ts, double minutes = 0, string merchant = "CO-OP GROUP FOOD RETAI", decimal amount = 6.01m,
        string? card = "Coop Debit Card", string? mapUrl = "http://maps.google.com/maps?q=1,2") =>
        new(ts, merchant, amount, card, mapUrl, _at.AddMinutes(minutes));

    [Test]
    public void Identical_push_within_window_is_a_duplicate_of_the_first() =>
        Assert.That(WalletDuplicates.FindOriginalOf(N("2.0", minutes: 1), [N("1.0")], _window), Is.EqualTo("1.0"));

    [Test]
    public void Map_link_is_ignored() =>
        Assert.That(WalletDuplicates.FindOriginalOf(N("2.0", mapUrl: "http://maps.google.com/maps?q=3,4"), [N("1.0")], _window), Is.EqualTo("1.0"));

    [Test]
    public void Push_after_the_window_is_a_new_payment() =>
        Assert.That(WalletDuplicates.FindOriginalOf(N("2.0", minutes: 6), [N("1.0")], _window), Is.Null);

    [TestCase("OTHER MERCHANT", 6.01, "Coop Debit Card")]
    [TestCase("CO-OP GROUP FOOD RETAI", 6.02, "Coop Debit Card")]
    [TestCase("CO-OP GROUP FOOD RETAI", 6.01, "Other Card")]
    public void Any_change_in_content_is_a_new_payment(string merchant, decimal amount, string card) =>
        Assert.That(WalletDuplicates.FindOriginalOf(N("2.0", merchant: merchant, amount: amount, card: card), [N("1.0")], _window), Is.Null);

    [Test]
    public void Earliest_message_is_the_original_whatever_the_order_seen() =>
        Assert.That(WalletDuplicates.FindOriginalOf(N("1.0"), [N("2.0", minutes: 1)], _window), Is.Null);

    [Test]
    public void Repeated_pushes_collapse_into_the_first_even_beyond_the_window()
    {
        //Each within 4 minutes of the previous: all repeats of the first
        var originals = WalletDuplicates.FindOriginals([N("1.0"), N("2.0", minutes: 4), N("3.0", minutes: 8), N("4.0", minutes: 20)], _window);

        Assert.That(originals, Is.EquivalentTo(new Dictionary<string, string> { ["2.0"] = "1.0", ["3.0"] = "1.0" }));
    }

    [Test]
    public void Orders_by_slack_ts_numerically() =>
        Assert.That(WalletDuplicates.FindOriginals([N("10.0"), N("9.0")], _window), Is.EquivalentTo(new Dictionary<string, string> { ["10.0"] = "9.0" }));
}
