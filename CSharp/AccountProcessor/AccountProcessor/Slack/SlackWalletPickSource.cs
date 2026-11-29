using System.Collections.Immutable;
using AccountProcessor.Core;
using AccountProcessor.Core.Wallet;

namespace AccountProcessor.Slack;

/// <summary> Reads match records (including picks) from the #wallet-match post metadata </summary>
public class SlackWalletPickSource(SlackWalletState state, WalletSlackProcessor processor, ILogger<SlackWalletPickSource> logger) : IWalletPickSource
{
    /// <summary> How long to wait for the background service to finish connecting (e.g. just after app start-up) </summary>
    private static readonly TimeSpan _readyTimeout = TimeSpan.FromSeconds(15);

    public bool IsAvailable => true;

    public async Task<WrappedResult<ImmutableArray<WalletMatchRecord>>> GetRecordsAsync(DateOnly paidFrom, CancellationToken ct)
    {
        try
        {
            await state.Ready.WaitAsync(_readyTimeout, ct);
        }
        catch (TimeoutException)
        {
            return WrappedResult.Fail<ImmutableArray<WalletMatchRecord>>("Slack not connected yet (check the Slack wallet log) - try again shortly");
        }

        try
        {
            //Posts are made after the payment, so anything posted from a day before is a superset (then filtered by payment date)
            var paidFromUtc = new DateTimeOffset(paidFrom.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var records = await processor.ReadMatchRecordsAsync(paidFromUtc.AddDays(-1), ct);
            var filtered = records
                .Where(r => r.ToNotification().PaidOnDate >= paidFrom)
                .ToImmutableArray();
            return WrappedResult.Create(filtered);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Slack wallet: failed to read picks");
            return WrappedResult.Fail<ImmutableArray<WalletMatchRecord>>($"Failed to read Slack picks: {ex.Message}");
        }
    }
}
