using System.Collections.Immutable;
using AccountProcessor.Core.Services;

namespace AccountProcessor.Core.Wallet;

/// <summary> Where Slack picks are read from (abstracted so month-end logic can be tested without Slack) </summary>
public interface IWalletPickSource
{
    /// <summary> False if Slack isn't configured: month-end processing silently does nothing </summary>
    bool IsAvailable { get; }

    /// <summary> All match records for payments made on or after <paramref name="paidFrom"/> </summary>
    Task<WrappedResult<ImmutableArray<WalletMatchRecord>>> GetRecordsAsync(DateOnly paidFrom, CancellationToken ct);
}

/// <summary> Used when Slack isn't configured </summary>
public class NoWalletPickSource : IWalletPickSource
{
    public bool IsAvailable => false;

    public Task<WrappedResult<ImmutableArray<WalletMatchRecord>>> GetRecordsAsync(DateOnly paidFrom, CancellationToken ct) =>
        Task.FromResult(WrappedResult.Create(ImmutableArray<WalletMatchRecord>.Empty));
}

/// <summary> Display-friendly row for the UI (kept to simple types so it serialises cleanly over HTTP) </summary>
public record WalletPickRow(
    DateOnly PaidOn,
    string Merchant,
    decimal Amount,
    string Section,
    DateOnly? BankDate,
    string? BankDescription,
    string? Detail);

public record WalletMonthEndResult(bool SlackAvailable, ImmutableArray<WalletPickRow> Applied, ImmutableArray<WalletPickRow> NeedAttention)
{
    public static WalletMonthEndResult NotAvailable { get; } = new(false, [], []);
}

public interface IWalletMonthEndService
{
    Task<WrappedResult<WalletMonthEndResult>> ApplyPicksAsync(CategoriseRequest request, CancellationToken ct);
}

/// <summary>
/// Month-end: applies once-only picks made in Slack to the matching bank transactions (as "match once" rules),
/// where the pairing is unambiguous (see <see cref="WalletReconciler"/>). Scoped, like <see cref="ITransactionCategoriser"/>.
/// </summary>
public class WalletMonthEndService(IWalletPickSource pickSource, ITransactionCategoriser categoriser) : IWalletMonthEndService
{
    public async Task<WrappedResult<WalletMonthEndResult>> ApplyPicksAsync(CategoriseRequest request, CancellationToken ct)
    {
        if (!pickSource.IsAvailable)
        {
            return WrappedResult.Create(WalletMonthEndResult.NotAvailable);
        }
        if (!categoriser.CanCategoriseTransactions())
        {
            return WrappedResult.Fail<WalletMonthEndResult>("Could not load model");
        }

        var month = request.Month.TrimToMonth();
        var monthEnd = month.AddMonths(1).AddDays(-1);

        //A payment late in the previous month can appear on the bank statement in this month
        var recordsResult = await pickSource.GetRecordsAsync(month.AddDays(-WalletReconciler.WindowDays), ct);
        if (!recordsResult.IsSuccess)
        {
            return recordsResult.MapFail<WalletMonthEndResult>();
        }
        var reconciliation = WalletReconciler.Reconcile(recordsResult.Result!, request.Transactions);

        var unmatched = categoriser.Categorise(new CategoriseRequest(request.Transactions, month)).UnMatched
            .Select(u => u.Transaction)
            .ToImmutableHashSet();
        var sections = categoriser.GetSelectorData(month).Sections ?? [];

        var applied = ImmutableArray.CreateBuilder<WalletPickRow>();
        var needAttention = ImmutableArray.CreateBuilder<WalletPickRow>();

        foreach (var pair in reconciliation.Paired.Where(p => p.Transaction.IsInMonth(month)))
        {
            if (!unmatched.Contains(pair.Transaction))
            {
                continue; //Already categorised (by this, on an earlier run, or by a rule) - nothing to do
            }
            var pick = pair.Pick;
            var section = sections
                .Select(s => s.Header)
                .FirstOrDefault(h => WalletSectionOption.KeyFor(h) == _SectionKeyOf(pick));
            if (section == null)
            {
                needAttention.Add(_Row(pick, pair.Transaction, "Picked section no longer exists for this month"));
                continue;
            }

            //Match on the bank's exact description: the Slack "Match on" pattern was for the Wallet title, which may differ
            var result = categoriser.MatchOnce(new MatchRequest(pair.Transaction, section, MatchOn: null, OverrideDescription: pick.Description));
            if (result.IsSuccess)
            {
                applied.Add(_Row(pick, pair.Transaction, detail: null));
            }
            else
            {
                needAttention.Add(_Row(pick, pair.Transaction, result.Error));
            }
        }

        foreach (var item in reconciliation.Unresolved)
        {
            var paidOn = item.Pick.ToNotification().PaidOnDate;
            var relevant = item.Candidates.Any(c => c.IsInMonth(month)) ||
                           (item.Candidates.IsEmpty && paidOn >= month && paidOn <= monthEnd);
            if (!relevant || (item.Candidates.Length > 0 && item.Candidates.All(c => !unmatched.Contains(c))))
            {
                continue; //Another month, or every candidate is already categorised
            }
            needAttention.Add(_Row(item.Pick, transaction: null, item.Reason));
        }

        return WrappedResult.Create(new WalletMonthEndResult(true, applied.ToImmutable(), needAttention.ToImmutable()));
    }

    private static string _SectionKeyOf(WalletMatchRecord pick) =>
        $"{pick.PickedCategory}|{pick.PickedSection}|{pick.PickedSectionMonth ?? ""}";

    private static WalletPickRow _Row(WalletMatchRecord pick, Transaction? transaction, string? detail)
    {
        var section = pick.PickedSectionMonth.IsNullOrEmpty()
            ? $"{pick.PickedCategory}: {pick.PickedSection}"
            : $"{pick.PickedCategory}: {pick.PickedSection} ({pick.PickedSectionMonth})";
        var notification = pick.ToNotification();
        return new WalletPickRow(notification.PaidOnDate, notification.Merchant, pick.Amount, section, transaction?.Date, transaction?.Description, detail);
    }
}
