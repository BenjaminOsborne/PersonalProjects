using System.Collections.Immutable;
using AccountProcessor.Core.Services;

namespace AccountProcessor.Core.Wallet;

/// <summary> A once-only pick from Slack paired with exactly one bank transaction </summary>
public record WalletPickPairing(WalletMatchRecord Pick, Transaction Transaction);

/// <summary> A once-only pick that can't be applied automatically. <see cref="Candidates"/> are the bank transactions it could be. </summary>
public record WalletPickUnresolved(WalletMatchRecord Pick, ImmutableArray<Transaction> Candidates, string Reason);

public record WalletReconciliation(ImmutableArray<WalletPickPairing> Paired, ImmutableArray<WalletPickUnresolved> Unresolved);

/// <summary>
/// Pairs once-only Slack picks with bank transactions:
/// - Same amount (bank payments are negative, Wallet amounts positive)
/// - Bank date from the payment date to <see cref="WindowDays"/> days after (the bank may post a payment a few days later)
/// - Unambiguous only: the pick has exactly one candidate transaction, AND that transaction has exactly one candidate pick
/// Ambiguity is judged against all <paramref name="transactions"/> given (matched or not), so a pick already applied to
/// one transaction can't later be paired with another of the same amount.
/// </summary>
public static class WalletReconciler
{
    public const int WindowDays = 3;

    public static WalletReconciliation Reconcile(IEnumerable<WalletMatchRecord> picks, ImmutableArray<Transaction> transactions)
    {
        var oncePicks = picks
            .Where(IsOnceOnlyPick)
            .GroupBy(p => p.SourceTs) //A post could in theory be read twice; one pick per feed message
            .Select(g => g.Last())
            .ToImmutableArray();

        var candidatesForPick = oncePicks.ToImmutableDictionary(
            p => p.SourceTs,
            p => transactions.Where(t => IsCandidate(p, t)).ToImmutableArray());

        var paired = ImmutableArray.CreateBuilder<WalletPickPairing>();
        var unresolved = ImmutableArray.CreateBuilder<WalletPickUnresolved>();
        foreach (var pick in oncePicks)
        {
            var candidates = candidatesForPick[pick.SourceTs];
            if (candidates.Length == 0)
            {
                unresolved.Add(new(pick, candidates, "No bank transaction for this amount within 3 days"));
                continue;
            }
            if (candidates.Length > 1)
            {
                unresolved.Add(new(pick, candidates, $"{candidates.Length} bank transactions for this amount within 3 days"));
                continue;
            }

            var transaction = candidates[0];
            var competingPicks = oncePicks.Count(p => candidatesForPick[p.SourceTs].Contains(transaction));
            if (competingPicks > 1)
            {
                unresolved.Add(new(pick, candidates, $"{competingPicks} Slack picks could be this bank transaction"));
                continue;
            }
            paired.Add(new(pick, transaction));
        }
        return new WalletReconciliation(paired.ToImmutable(), unresolved.ToImmutable());
    }

    public static bool IsOnceOnlyPick(WalletMatchRecord record) =>
        record.IsPicked && record.OnceOnly == true && record.AutoMatched != true;

    public static bool IsCandidate(WalletMatchRecord pick, Transaction transaction)
    {
        var paidOn = pick.ToNotification().PaidOnDate;
        return transaction.Amount == -pick.Amount &&
               transaction.Date >= paidOn &&
               transaction.Date <= paidOn.AddDays(WindowDays);
    }
}
