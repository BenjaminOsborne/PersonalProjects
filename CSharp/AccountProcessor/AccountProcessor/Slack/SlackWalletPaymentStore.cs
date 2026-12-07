using System.Collections.Immutable;
using AccountProcessor.Core.Wallet;

namespace AccountProcessor.Slack;

/// <summary>
/// Wallet payments from the in-memory cache the background service keeps of #wallet (payments) and #wallet-match (picks).
/// No Slack calls: the categoriser reads this on every UI action. Empty until the service has caught up after start-up.
/// Duplicate pushes of a payment (<see cref="WalletDuplicates"/>) are left out, unless they have their own #wallet-match post (from before duplicates were detected).
/// </summary>
public class SlackWalletPaymentStore(SlackWalletState state, SlackWalletOptions? options = null) : IWalletPaymentStore
{
    private readonly TimeSpan _duplicateWindow = options?.DuplicateWindow ?? WalletDuplicates.DefaultWindow;

    public ImmutableArray<WalletPayment> GetPayments()
    {
        var feed = state.FeedPayments;
        var records = state.MatchRecords;
        var duplicates = WalletDuplicates.FindOriginals(feed.Values, _duplicateWindow);
        return feed.Keys
            .Union(records.Keys)
            .Where(ts => !duplicates.ContainsKey(ts) || records.ContainsKey(ts))
            .Select(ts =>
            {
                var hasRecord = records.TryGetValue(ts, out var record);
                var notification = feed.TryGetValue(ts, out var fromFeed)
                    ? fromFeed
                    : record.Record.ToNotification(); //Feed message gone (e.g. deleted) but the post remains
                var slackUrl = hasRecord && record.PostTs != null
                    ? state.PermalinkFor(state.MatchChannelId, record.PostTs)
                    : state.PermalinkFor(state.FeedChannelId, ts);
                return new WalletPayment(notification, hasRecord ? record.Record : null, slackUrl);
            })
            .ToImmutableArray();
    }
}
