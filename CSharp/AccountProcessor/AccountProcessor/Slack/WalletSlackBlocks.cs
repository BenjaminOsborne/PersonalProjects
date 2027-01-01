using System.Collections.Immutable;
using System.Text.Json;
using AccountProcessor.Core;
using AccountProcessor.Core.Services;
using Block = SlackNet.Blocks.Block;
using AccountProcessor.Core.Wallet;
using SlackNet.Blocks;

namespace AccountProcessor.Slack;

/// <summary> Carried in button values / modal private_metadata, so handlers need no other state </summary>
public record WalletActionContext(WalletMatchRecord Record, string? PostChannel = null, string? PostTs = null, string? SectionValue = null, string? MatchOn = null)
{
    public string ToJson() => JsonSerializer.Serialize(this);
    public static WalletActionContext? FromJson(string? json)
    {
        if (json.IsNullOrWhiteSpace())
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<WalletActionContext>(json!);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary> Block Kit layouts for the match-channel posts and the categorise form </summary>
public static class WalletSlackBlocks
{
    public const string FormCallbackId = "wallet_match_form";

    public const string ActionOpenForm = "wallet_open_form";
    public const string ActionAcceptSuggestion = "wallet_accept_suggestion";
    public const string ActionIgnore = "wallet_ignore";

    public const string BlockSection = "section";
    public const string BlockMatchOn = "match_on";
    public const string BlockDescription = "description";
    public const string BlockOnceOnly = "once_only";
    private const string OnceOnlyValue = "once";
    private const string RecentValuePrefix = "recent:";

    public static string BlockIdFor(WalletPickField field) => field switch
    {
        WalletPickField.Section => BlockSection,
        WalletPickField.MatchOn => BlockMatchOn,
        WalletPickField.Description => BlockDescription,
        _ => throw new ArgumentOutOfRangeException(nameof(field))
    };

    /// <summary> Post for a transaction awaiting a pick </summary>
    public static (string Text, List<Block> Blocks) UnmatchedPost(WalletMatchRecord record, string? permalink, SuggestedMatch? suggestion)
    {
        var context = new WalletActionContext(record);
        var actions = new List<IActionElement>
        {
            new Button
            {
                ActionId = ActionOpenForm,
                Text = Plain("Categorise…"),
                Style = ButtonStyle.Primary,
                Value = context.ToJson()
            }
        };
        if (suggestion != null)
        {
            actions.Add(new Button
            {
                ActionId = ActionAcceptSuggestion,
                Text = Plain(Truncate($"✓ {WalletSectionOption.LabelFor(suggestion.SuggestedSection)}", 75)),
                Value = (context with
                {
                    SectionValue = WalletSectionOption.KeyFor(suggestion.SuggestedSection),
                    MatchOn = suggestion.SuggestedPattern
                }).ToJson()
            });
        }
        actions.Add(IgnoreButton(context));

        var blocks = new List<Block>
        {
            new SectionBlock { Text = Mrkdwn(Summary(record, permalink)) },
            new ActionsBlock { Elements = actions }
        };
        if (suggestion != null)
        {
            blocks.Add(new ContextBlock { Elements = [Mrkdwn("Suggested from a previous one-off match (✓ records it once only)")] });
        }
        return ($"🔍 {WalletNotificationParser.CleanMerchant(record.Merchant)} £{record.Amount:0.00} needs a category", blocks);
    }

    /// <summary> Post once a pick has been made (kept, never deleted; "Change…" re-opens the form) </summary>
    public static (string Text, List<Block> Blocks) PickedPost(WalletMatchRecord record, string? permalink)
    {
        var section = record.PickedSectionMonth.IsNullOrEmpty()
            ? $"{record.PickedCategory}: {record.PickedSection}"
            : $"{record.PickedCategory}: {record.PickedSection} ({record.PickedSectionMonth})";
        var details = new List<string> { $"Match on `{record.MatchOn}`" };
        if (!record.Description.IsNullOrEmpty())
        {
            details.Add($"Description \"{record.Description}\"");
        }
        details.Add(record.AutoMatched == true
            ? "Matched by existing rule"
            : record.OnceOnly == true ? "Once only (applied at month end)" : "Rule added to model");

        var blocks = new List<Block>
        {
            new SectionBlock { Text = Mrkdwn($"✅ *{Escape(section)}*\n{Summary(record, permalink)}") },
            new ContextBlock { Elements = [Mrkdwn(details.ToJoinedString(" · "))] },
            new ActionsBlock
            {
                Elements =
                [
                    new Button { ActionId = ActionOpenForm, Text = Plain("Change…"), Value = new WalletActionContext(record).ToJson() },
                    IgnoreButton(new WalletActionContext(record))
                ]
            }
        };
        return ($"✅ {WalletNotificationParser.CleanMerchant(record.Merchant)} £{record.Amount:0.00} → {section}", blocks);
    }

    /// <summary> Post once "Ignore" was pressed (e.g. a work expense card). "Categorise…" re-opens the form. </summary>
    public static (string Text, List<Block> Blocks) IgnoredPost(WalletMatchRecord record, string? permalink)
    {
        var blocks = new List<Block>
        {
            new SectionBlock { Text = Mrkdwn($"⏩ *Ignored*\n{Summary(record, permalink)}") },
            new ContextBlock { Elements = [Mrkdwn("Not categorised (e.g. a work expense card)")] },
            new ActionsBlock
            {
                Elements =
                [
                    new Button { ActionId = ActionOpenForm, Text = Plain("Categorise…"), Value = new WalletActionContext(record).ToJson() }
                ]
            }
        };
        return ($"⏩ {WalletNotificationParser.CleanMerchant(record.Merchant)} £{record.Amount:0.00} ignored", blocks);
    }

    private static Button IgnoreButton(WalletActionContext context) => new()
    {
        ActionId = ActionIgnore,
        Text = Plain("Ignore"),
        Value = context.ToJson()
    };

    /// <summary> The "row" form: section, once only, match on, description </summary>
    public static SlackNet.ModalViewDefinition Form(WalletActionContext context, ImmutableArray<WalletSectionOption> options)
    {
        var record = context.Record;
        var initialSection = context.SectionValue ?? record.PickedSectionKey;

        var initialDescription = record.IsPicked ? record.Description : record.ToNotification().DefaultDescription; //"Change…" keeps what was saved, even if blank

        var select = SectionSelect(options, initialSection);

        var onceOption = new Option { Text = Plain("Once only"), Value = OnceOnlyValue, Description = Plain("Don't add a rule; just categorise this payment at month end") };
        var onceInitially = context.SectionValue != null || record.OnceOnly == true; //Suggestions come from previous one-off matches
        var once = new CheckboxGroup
        {
            ActionId = BlockOnceOnly,
            Options = [onceOption],
            InitialOptions = onceInitially ? [onceOption] : []
        };

        return new SlackNet.ModalViewDefinition
        {
            CallbackId = FormCallbackId,
            Title = Plain("Categorise payment"),
            Submit = Plain("Save"),
            Close = Plain("Cancel"),
            PrivateMetadata = context.ToJson(),
            Blocks =
            [
                new SectionBlock { Text = Mrkdwn(Summary(record, permalink: null)) },
                new InputBlock { BlockId = BlockSection, Label = Plain("Section"), Element = select },
                new InputBlock { BlockId = BlockOnceOnly, Label = Plain("Once only"), Element = once, Optional = true },
                new InputBlock
                {
                    BlockId = BlockMatchOn,
                    Label = Plain("Match on"),
                    Hint = Plain("Pattern for the transaction title. Use * as a wildcard, e.g. CO-OP GROUP*"),
                    Element = new PlainTextInput { ActionId = BlockMatchOn, InitialValue = context.MatchOn ?? record.MatchOn ?? WalletNotificationParser.CleanMerchant(record.Merchant) }
                },
                new InputBlock
                {
                    BlockId = BlockDescription,
                    Label = Plain("Description"),
                    Optional = true,
                    Hint = Plain("Overrides the description in the report"),
                    Element = new PlainTextInput { ActionId = BlockDescription, InitialValue = initialDescription }
                }
            ]
        };
    }

    /// <summary>
    /// Like the app: the most recently used sections in a group at the top, then every section.
    /// A recent section appears in both groups, so its copy at the top gets a prefixed value (stripped again by <see cref="ReadForm"/>).
    /// </summary>
    private static StaticSelectMenu SectionSelect(ImmutableArray<WalletSectionOption> options, string? initialValue)
    {
        Option ToOption(WalletSectionOption o, string value) => new() { Text = Plain(Truncate(o.Label, 75)), Value = value };

        var recent = RecentSections.Top(options, o => o.LastUsed)
            .Select(o => ToOption(o, RecentValuePrefix + o.Value))
            .ToList();
        var all = options
            .Take(WalletMatchService.MaxOptions - recent.Count) //Stay within Slack's 100 options, counting both groups
            .Select(o => ToOption(o, o.Value))
            .ToList();

        var select = new StaticSelectMenu
        {
            ActionId = BlockSection,
            Placeholder = Plain("Category: Section"),
            InitialOption = all.FirstOrDefault(o => o.Value == initialValue)
        };
        if (recent.Count == 0)
        {
            select.Options = all;
        }
        else
        {
            select.OptionGroups =
            [
                new OptionGroup { Label = Plain("Recently used"), Options = recent },
                new OptionGroup { Label = Plain("All sections"), Options = all }
            ];
        }
        return select;
    }

    private static string? FromOptionValue(string? value) =>
        value != null && value.StartsWith(RecentValuePrefix, StringComparison.Ordinal) ? value[RecentValuePrefix.Length..] : value;

    public static WalletPick ReadForm(SlackNet.ViewState? state)
    {
        var values = state?.Values ?? new();
        T? Get<T>(string block) where T : SlackNet.ElementValue =>
            values.TryGetValue(block, out var actions) && actions.TryGetValue(block, out var value) ? value as T : null;

        return new WalletPick(
            SectionValue: FromOptionValue(Get<StaticSelectValue>(BlockSection)?.SelectedOption?.Value),
            MatchOn: Get<PlainTextInputValue>(BlockMatchOn)?.Value,
            Description: Get<PlainTextInputValue>(BlockDescription)?.Value,
            OnceOnly: Get<CheckboxGroupValue>(BlockOnceOnly)?.SelectedOptions?.Any(o => o.Value == OnceOnlyValue) == true);
    }

    private static string Summary(WalletMatchRecord record, string? permalink)
    {
        var paidAt = TimeZoneInfo.ConvertTime(record.PaidAt, WalletTime.UkTimeZone);
        var parts = new List<string> { paidAt.ToString("ddd dd MMM HH:mm") };
        if (!record.Card.IsNullOrEmpty())
        {
            parts.Add(Escape(record.Card!));
        }
        if (!record.MapUrl.IsNullOrEmpty())
        {
            parts.Add($"<{record.MapUrl}|📍 Map>");
        }
        if (!permalink.IsNullOrEmpty())
        {
            parts.Add($"<{permalink}|Original>");
        }
        return $"*{Escape(WalletNotificationParser.CleanMerchant(record.Merchant))}* — £{record.Amount:0.00}\n{parts.ToJoinedString(" · ")}";
    }

    private static PlainText Plain(string text) => new() { Text = text };
    private static Markdown Mrkdwn(string text) => new() { Text = text };
    private static string Escape(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
