using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AccountProcessor.Core.Wallet;

/// <summary>
/// Persisted (as Slack message metadata) on each post in the match channel, so that:
/// - a restart knows which feed messages already have a post (no re-posting)
/// - month-end processing can find the picks made in Slack
/// Flat with snake_case names, as Slack metadata payloads expect.
/// </summary>
public record WalletMatchRecord
{
    public const string EventType = "wallet_match";

    [JsonPropertyName("source_channel")] public required string SourceChannel { get; init; }
    [JsonPropertyName("source_ts")] public required string SourceTs { get; init; }
    [JsonPropertyName("merchant")] public required string Merchant { get; init; }
    [JsonPropertyName("amount")] public required decimal Amount { get; init; }
    /// <summary> Unix seconds (numbers survive Slack's metadata round-trip unchanged; date strings may not) </summary>
    [JsonPropertyName("paid_at")] public required long PaidAtUnix { get; init; }
    [JsonPropertyName("card")] public string? Card { get; init; }
    [JsonPropertyName("map_url")] public string? MapUrl { get; init; }

    [JsonPropertyName("picked_category")] public string? PickedCategory { get; init; }
    [JsonPropertyName("picked_section")] public string? PickedSection { get; init; }
    /// <summary> "yyyy-MM" for month-specific sections </summary>
    [JsonPropertyName("picked_section_month")] public string? PickedSectionMonth { get; init; }
    [JsonPropertyName("match_on")] public string? MatchOn { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("once_only")] public bool? OnceOnly { get; init; }
    [JsonPropertyName("picked_at")] public long? PickedAtUnix { get; init; }
    /// <summary> True if resolved by an existing model rule (added after the post was made) rather than picked in Slack </summary>
    [JsonPropertyName("auto_matched")] public bool? AutoMatched { get; init; }
    /// <summary> True if "Ignore" was pressed in Slack (e.g. a work expense card): no category, and never suggested at month end </summary>
    [JsonPropertyName("ignored")] public bool? Ignored { get; init; }

    [JsonIgnore] public DateTimeOffset PaidAt => DateTimeOffset.FromUnixTimeSeconds(PaidAtUnix);

    [JsonIgnore] public bool IsPicked => PickedSection != null;

    [JsonIgnore] public bool IsIgnored => Ignored == true;

    /// <summary> Picked or ignored: nothing left to do in Slack </summary>
    [JsonIgnore] public bool IsResolved => IsPicked || IsIgnored;

    /// <summary> Same format as <see cref="WalletSectionOption.KeyFor"/>, to find the picked section. Null if not picked. </summary>
    [JsonIgnore] public string? PickedSectionKey =>
        IsPicked ? WalletSectionOption.KeyFor(PickedCategory, PickedSection!, PickedSectionMonth) : null;

    public static WalletMatchRecord For(string sourceChannel, WalletNotification n) => new()
    {
        SourceChannel = sourceChannel,
        SourceTs = n.SourceTs,
        Merchant = n.Merchant,
        Amount = n.Amount,
        PaidAtUnix = n.PaidAt.ToUnixTimeSeconds(),
        Card = n.Card,
        MapUrl = n.MapUrl
    };

    /// <remarks> Cleans <see cref="Merchant"/> so records posted before formatting was stripped still match rules </remarks>
    public WalletNotification ToNotification() =>
        new(SourceTs, WalletNotificationParser.CleanMerchant(Merchant), Amount, Card, MapUrl, PaidAt);

    /// <summary> Resolved by a model rule: recorded as a non-once-only pick, as the rule will also match the bank transaction at month end </summary>
    public WalletMatchRecord WithAutoMatch(Services.SectionHeader section, Services.Match match, DateTimeOffset matchedAt) =>
        WithPick(new WalletPickResult(section, match.Pattern, match.OverrideDescription, OnceOnly: false, RuleAdded: false), matchedAt) with { AutoMatched = true };

    public WalletMatchRecord WithPick(WalletPickResult pick, DateTimeOffset pickedAt) => this with
    {
        PickedCategory = pick.Section.Parent.Name,
        PickedSection = pick.Section.Name,
        PickedSectionMonth = pick.Section.Month?.ToString("yyyy-MM"),
        MatchOn = pick.MatchOn,
        Description = pick.Description,
        OnceOnly = pick.OnceOnly,
        PickedAtUnix = pickedAt.ToUnixTimeSeconds(),
        AutoMatched = null,
        Ignored = null
    };

    /// <summary> Marked as not needing a category (e.g. a work expense card): clears any previous pick </summary>
    public WalletMatchRecord WithIgnore(DateTimeOffset ignoredAt) => this with
    {
        PickedCategory = null,
        PickedSection = null,
        PickedSectionMonth = null,
        MatchOn = null,
        Description = null,
        OnceOnly = null,
        AutoMatched = null,
        Ignored = true,
        PickedAtUnix = ignoredAt.ToUnixTimeSeconds()
    };

    private static readonly JsonSerializerOptions _json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public string ToJson() => JsonSerializer.Serialize(this, _json);

    public static WalletMatchRecord? FromJson(string? json)
    {
        if (json.IsNullOrWhiteSpace())
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<WalletMatchRecord>(json!, _json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary> A message read from the feed channel </summary>
/// <param name="BotReactions"> Reactions added by this bot (reactions from anyone else are ignored) </param>
public record FeedMessage(string Ts, string? Text, ImmutableArray<string> BotReactions);

public enum FeedAction
{
    /// <summary> Already handled </summary>
    Skip,
    /// <summary> Not yet seen (or 🔍 but its post was deleted): categorise, then react ✅ or post to match channel and react 🔍 </summary>
    Process,
    /// <summary> Post already exists (e.g. crashed before reacting) - just add the 🔍 reaction </summary>
    MarkNeedsMatch
}

/// <summary>
/// Decides what to do with a feed message. State is held entirely in Slack:
/// - Bot reaction ✅ on the feed message = done
/// - Bot reaction ⏩ = ignored in Slack (e.g. a work expense card) - also done
/// - Bot reaction 🔁 = a repeat push of an earlier payment (see <see cref="WalletDuplicates"/>) - also done
/// - Bot reaction 🔍 = awaiting a pick, provided its post still exists in the match channel. If the post was deleted, the message is processed again.
/// - A post in the match channel with <see cref="WalletMatchRecord.SourceTs"/> = already posted (guards against a crash between posting and reacting)
/// </summary>
public static class WalletFeedPlanner
{
    public const string ReactionMatched = "white_check_mark";
    public const string ReactionNeedsMatch = "mag";
    public const string ReactionIgnored = "fast_forward";
    public const string ReactionDuplicate = "repeat";

    public static FeedAction Plan(FeedMessage message, IReadOnlySet<string> postedSourceTs)
    {
        if (message.BotReactions.Contains(ReactionMatched) || message.BotReactions.Contains(ReactionIgnored) || message.BotReactions.Contains(ReactionDuplicate))
        {
            return FeedAction.Skip;
        }
        var posted = postedSourceTs.Contains(message.Ts);
        if (message.BotReactions.Contains(ReactionNeedsMatch))
        {
            return posted ? FeedAction.Skip : FeedAction.Process; //Post deleted: re-process
        }
        return posted ? FeedAction.MarkNeedsMatch : FeedAction.Process;
    }
}
