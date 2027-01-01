using System.Globalization;
using System.Text.RegularExpressions;

namespace AccountProcessor.Core.Wallet;

/// <summary>
/// A phone (Google Wallet) payment, as posted into the Slack feed channel by the wallet webhook.
/// </summary>
/// <param name="SourceTs"> Slack timestamp of the feed message - its unique id within the channel. </param>
/// <param name="Merchant"> Transaction title from the Wallet notification, e.g. "CO-OP GROUP FOOD RETAI" </param>
/// <param name="Amount"> Amount spent (positive for a payment) </param>
/// <param name="Card"> e.g. "Coop Debit Card" </param>
/// <param name="MapUrl"> Optional location link </param>
/// <param name="PaidAt"> When the payment was made (from "at=" if present, else the Slack message time) </param>
public record WalletNotification(string SourceTs, string Merchant, decimal Amount, string? Card, string? MapUrl, DateTimeOffset PaidAt)
{
    /// <summary> Payment date in UK local time (the bank statement is in UK dates) </summary>
    public DateOnly PaidOnDate => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(PaidAt, WalletTime.UkTimeZone).DateTime);

    public DateOnly Month => PaidOnDate.TrimToMonth();

    /// <summary> As the bank would record it: payments are negative </summary>
    public Services.Transaction ToTransaction() =>
        new(PaidOnDate, Merchant, -Amount);

    /// <summary>
    /// Description to pre-fill, as the app does for a bank transaction: "THE PELICAN" -> "The Pelican".
    /// Null if too short to be a valid description (e.g. "BP"), so the default can always be saved.
    /// </summary>
    public string? DefaultDescription =>
        Merchant.ToCamelCase() is var description && Services.Match.GetIsValidResult(Merchant, description).IsSuccess
            ? description
            : null;
}

public static class WalletTime
{
    public static TimeZoneInfo UkTimeZone { get; } = _FindUkTimeZone();

    private static TimeZoneInfo _FindUkTimeZone()
    {
        foreach (var id in new[] { "Europe/London", "GMT Standard Time" })
        {
            if (TimeZoneInfo.TryFindSystemTimeZoneById(id, out var tz))
            {
                return tz;
            }
        }
        return TimeZoneInfo.Utc;
    }

    /// <summary> Slack "ts" is "seconds.micros" since unix epoch </summary>
    public static DateTimeOffset? FromSlackTs(string? ts)
    {
        if (ts == null || !decimal.TryParse(ts, NumberStyles.Number, CultureInfo.InvariantCulture, out var seconds))
        {
            return null;
        }
        return DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000));
    }
}

/// <summary>
/// Parses the webhook message text. Expected format (one item per line):
/// <code>
/// :credit_card: CO-OP GROUP FOOD RETAI
/// £6.01 with Coop Debit Card
/// :round_pushpin: &lt;http://maps.google.com/maps?q=52.96,-1.22|Map&gt; (±100 m)
/// owner=ben · device=pixel-8 · at=2026-11-29T11:47:00Z · v=1
/// </code>
/// The location and footer lines are optional.
/// </summary>
public static partial class WalletNotificationParser
{
    [GeneratedRegex(@"^\s*:credit_card:\s*(?<merchant>.+?)\s*$")]
    private static partial Regex MerchantLine();

    [GeneratedRegex(@"^\s*(?<neg>-)?£\s*(?<amount>[\d,]+(?:\.\d{1,2})?)(?:\s+with\s+(?<card>.+?))?\s*$")]
    private static partial Regex AmountLine();

    /// <summary> Slack mrkdwn link "&lt;url|text&gt;" or markdown "[text](url)" </summary>
    [GeneratedRegex(@"<(?<url>https?://[^|>]+)(?:\|[^>]*)?>|\[[^\]]*\]\((?<url>https?://[^)]+)\)")]
    private static partial Regex Link();

    [GeneratedRegex(@"(?:^|[\s·])at=(?<at>[^\s·]+)")]
    private static partial Regex AtField();

    public static WrappedResult<WalletNotification> Parse(string? text, string sourceTs)
    {
        if (text.IsNullOrWhiteSpace())
        {
            return WrappedResult.Fail<WalletNotification>("Message has no text");
        }

        var lines = text!
            .Replace("\r", "")
            .Split('\n')
            .Select(_Unescape)
            .ToArray();

        var merchant = CleanMerchant(lines
            .Select(l => MerchantLine().Match(l))
            .FirstOrDefault(m => m.Success)?
            .Groups["merchant"].Value);
        if (merchant.IsNullOrWhiteSpace())
        {
            return WrappedResult.Fail<WalletNotification>("No ':credit_card: <merchant>' line");
        }

        var amountMatch = lines
            .Select(l => AmountLine().Match(l))
            .FirstOrDefault(m => m.Success);
        if (amountMatch == null ||
            !decimal.TryParse(amountMatch.Groups["amount"].Value.Replace(",", ""), NumberStyles.Number, CultureInfo.InvariantCulture, out var amount))
        {
            return WrappedResult.Fail<WalletNotification>("No '£<amount> with <card>' line");
        }
        if (amountMatch.Groups["neg"].Success)
        {
            amount = -amount;
        }
        var card = amountMatch.Groups["card"].Success ? amountMatch.Groups["card"].Value : null;

        var mapUrl = lines
            .Where(l => l.Contains(":round_pushpin:"))
            .Select(l => Link().Match(l))
            .FirstOrDefault(m => m.Success)?
            .Groups["url"].Value;

        var paidAt = _TryParseAt(lines) ?? WalletTime.FromSlackTs(sourceTs);
        if (paidAt == null)
        {
            return WrappedResult.Fail<WalletNotification>("Could not determine payment time");
        }

        return WrappedResult.Create(new WalletNotification(sourceTs, merchant!, amount, card, mapUrl, paidAt.Value));
    }

    /// <summary> Strips Slack mrkdwn formatting wrapping the title, e.g. "*CO-OP GROUP FOOD RETAI*" (bold) -> "CO-OP GROUP FOOD RETAI" </summary>
    public static string CleanMerchant(string? merchant) =>
        (merchant ?? "").Trim().Trim('*', '_', '~', '`').Trim();

    private static DateTimeOffset? _TryParseAt(IEnumerable<string> lines)
    {
        var at = lines
            .Select(l => AtField().Match(l))
            .FirstOrDefault(m => m.Success)?
            .Groups["at"].Value;
        if (at == null)
        {
            return null;
        }
        //Slack may auto-link or format the value - strip any wrapping
        var cleaned = Link().Replace(at, m => m.Groups["url"].Value).Trim('<', '>', '*', '_', '`');
        return DateTimeOffset.TryParse(cleaned, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null; //e.g. a placeholder that was never substituted - fall back to the Slack timestamp
    }

    /// <summary> Slack escapes &amp; &lt; &gt; in message text </summary>
    private static string _Unescape(string line) =>
        line.Replace("&lt;", "<").Replace("&gt;", ">").Replace("&amp;", "&");
}
