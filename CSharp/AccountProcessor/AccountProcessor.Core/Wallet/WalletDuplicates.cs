namespace AccountProcessor.Core.Wallet;

/// <summary>
/// The Wallet webhook sometimes posts the same payment more than once. A feed message is a duplicate when an earlier one (by Slack ts) has:
/// - The same merchant, amount and card (the map link is ignored: the phone's location can shift between pushes)
/// - A payment time within <see cref="DefaultWindow"/> of it
/// Comparison is against the most recent earlier copy, so a burst of repeated pushes all collapse into the first one.
/// Anything with a change in content, or a bigger gap in time, is a separate payment.
/// </summary>
public static class WalletDuplicates
{
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(5);

    /// <summary> Same merchant, amount and card, paid within <paramref name="window"/> of each other (either order) </summary>
    public static bool IsRepeatOf(WalletNotification a, WalletNotification b, TimeSpan window) =>
        string.Equals(a.Merchant, b.Merchant, StringComparison.Ordinal) &&
        a.Amount == b.Amount &&
        string.Equals(a.Card, b.Card, StringComparison.Ordinal) &&
        (a.PaidAt - b.PaidAt).Duration() <= window; //Duration() is the absolute value, so either order

    /// <summary> Maps each duplicate's <see cref="WalletNotification.SourceTs"/> to the ts of the first payment it repeats </summary>
    public static IReadOnlyDictionary<string, string> FindOriginals(IEnumerable<WalletNotification> payments, TimeSpan window)
    {
        var originals = new Dictionary<string, string>();
        var seen = new List<WalletNotification>();
        foreach (var payment in payments.OrderBy(p => p.SourceTs, SlackTsComparer.Instance))
        {
            var repeated = seen.LastOrDefault(earlier => IsRepeatOf(payment, earlier, window));
            if (repeated != null)
            {
                originals[payment.SourceTs] = originals.GetValueOrDefault(repeated.SourceTs, repeated.SourceTs);
            }
            seen.Add(payment);
        }
        return originals;
    }

    /// <summary> The ts of the first payment that <paramref name="payment"/> repeats, if it is a duplicate of one of <paramref name="others"/> </summary>
    public static string? FindOriginalOf(WalletNotification payment, IEnumerable<WalletNotification> others, TimeSpan window)
    {
        var all = others.Where(o => o.SourceTs != payment.SourceTs).Append(payment);
        return FindOriginals(all, window).GetValueOrDefault(payment.SourceTs);
    }
}

/// <summary> Orders Slack "ts" values ("seconds.micros") numerically, falling back to ordinal for anything unparseable </summary>
public class SlackTsComparer : IComparer<string>
{
    public static SlackTsComparer Instance { get; } = new();

    public int Compare(string? x, string? y)
    {
        if (decimal.TryParse(x, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var dx) &&
            decimal.TryParse(y, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var dy))
        {
            return dx.CompareTo(dy);
        }
        return string.CompareOrdinal(x, y);
    }
}
