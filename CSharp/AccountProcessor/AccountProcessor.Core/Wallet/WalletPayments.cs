using System.Collections.Immutable;
using AccountProcessor.Core.Services;

namespace AccountProcessor.Core.Wallet;

/// <summary> A Google Wallet payment seen in Slack, with its #wallet-match record (and pick) if it has one </summary>
/// <param name="SlackUrl"> Link to the #wallet-match post if there is one, else the #wallet message </param>
public record WalletPayment(WalletNotification Notification, WalletMatchRecord? Record, string? SlackUrl);

/// <summary> In-memory view of Wallet payments, kept up to date by the Slack background service. Read on every categorisation, so must be cheap. </summary>
public interface IWalletPaymentStore
{
    ImmutableArray<WalletPayment> GetPayments();
}

/// <summary> Used when Slack isn't configured </summary>
public class NoWalletPaymentStore : IWalletPaymentStore
{
    public ImmutableArray<WalletPayment> GetPayments() => [];
}

/// <summary> Wallet details shown against a bank transaction (map link etc). Several if more than one payment could be it. </summary>
public record WalletContext(DateTimeOffset PaidAt, string Merchant, decimal Amount, string? Card, string? MapUrl, string? SlackUrl);

/// <summary>
/// Pairs bank transactions with Wallet payments:
/// - Same amount (bank payments are negative, Wallet amounts positive)
/// - Bank date from the payment day to <see cref="WindowDays"/> days after (the bank may post a payment a few days later)
/// </summary>
public static class WalletPairing
{
    public const int WindowDays = 3;

    public static bool IsCandidate(WalletNotification payment, Transaction transaction) =>
        transaction.Amount == -payment.Amount &&
        transaction.Date >= payment.PaidOnDate &&
        transaction.Date <= payment.PaidOnDate.AddDays(WindowDays);

    /// <summary> Payments that could be this transaction, closest payment date first </summary>
    public static ImmutableArray<WalletPayment> CandidatesFor(ImmutableArray<WalletPayment> payments, Transaction transaction) =>
        payments
            .Where(p => IsCandidate(p.Notification, transaction))
            .OrderBy(p => transaction.Date.DayNumber - p.Notification.PaidOnDate.DayNumber)
            .ThenBy(p => p.Notification.PaidAt)
            .ToImmutableArray();

    public static WalletContext ToContext(WalletPayment payment) =>
        new(payment.Notification.PaidAt, payment.Notification.Merchant, payment.Notification.Amount, payment.Notification.Card, payment.Notification.MapUrl, payment.SlackUrl);

    /// <summary>
    /// Suggestion from the closest candidate payment that was categorised in Slack, if its section can be used this month.
    /// Pattern is the bank description (the Slack "Match on" was for the Wallet title, which may differ).
    /// </summary>
    public static SuggestedMatch? SuggestionFor(ImmutableArray<WalletPayment> candidates, Transaction transaction, IReadOnlyDictionary<string, SectionHeader> sectionsByKey)
    {
        foreach (var candidate in candidates)
        {
            var record = candidate.Record;
            if (record is not { IsPicked: true })
            {
                continue;
            }
            var key = $"{record.PickedCategory}|{record.PickedSection}|{record.PickedSectionMonth ?? ""}";
            if (sectionsByKey.TryGetValue(key, out var section))
            {
                return new SuggestedMatch(section, transaction.Description, SuggestedMatchOnce: record.OnceOnly == true)
                {
                    OverrideDescription = record.Description,
                    Source = MatchSources.Slack
                };
            }
        }
        return null;
    }
}
