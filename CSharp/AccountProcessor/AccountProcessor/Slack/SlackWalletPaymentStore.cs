using System.Collections.Immutable;
using AccountProcessor.Core.Wallet;

namespace AccountProcessor.Slack;

/// <summary>
/// Wallet payments from the in-memory cache the background service keeps of #wallet (payments) and #wallet-match (picks).
/// No Slack calls: the categoriser reads this on every UI action. Empty until the service has caught up after start-up.
/// </summary>
public class SlackWalletPaymentStore(SlackWalletState state) : IWalletPaymentStore
{
    public ImmutableArray<WalletPayment> GetPayments()
    {
        var feed = state.FeedPayments;
        var records = state.MatchRecords;
        return feed.Keys
            .Union(records.Keys)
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
