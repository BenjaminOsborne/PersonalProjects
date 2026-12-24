using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Threading.Channels;
using Channel = System.Threading.Channels.Channel;
using AccountProcessor.Core;
using AccountProcessor.Core.Wallet;
using SlackNet;
using SlackNet.Events;
using SlackNet.WebApi;

namespace AccountProcessor.Slack;

/// <summary> Resolved at startup by <see cref="WalletSlackBackgroundService"/> </summary>
public class SlackWalletState
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string FeedChannelId { get; private set; } = "";
    public string MatchChannelId { get; private set; } = "";
    public string BotUserId { get; private set; } = "";
    /// <summary> e.g. "https://myteam.slack.com/" - used to build message links without an API call </summary>
    public string WorkspaceUrl { get; private set; } = "";

    /// <summary> Feed messages that have a post in the match channel </summary>
    public ConcurrentDictionary<string, byte> PostedSourceTs { get; } = new();

    /// <summary> Cache of parsed feed payments, keyed by feed message ts (read by the categoriser via <see cref="SlackWalletPaymentStore"/>) </summary>
    public ConcurrentDictionary<string, WalletNotification> FeedPayments { get; } = new();

    /// <summary> Cache of match-channel records (with picks) and their post ts, keyed by feed message ts </summary>
    public ConcurrentDictionary<string, (WalletMatchRecord Record, string? PostTs)> MatchRecords { get; } = new();

    public void SetRecord(WalletMatchRecord record, string? postTs) =>
        MatchRecords.AddOrUpdate(record.SourceTs, (record, postTs), (_, existing) => (record, postTs ?? existing.PostTs));

    /// <summary> Match-channel posts still awaiting a pick (not picked, auto-matched or ignored), oldest first </summary>
    public IReadOnlyList<(string PostTs, WalletMatchRecord Record)> PendingPosts() =>
        MatchRecords.Values
            .Where(r => r.PostTs != null && !r.Record.IsResolved)
            .Select(r => (r.PostTs!, r.Record))
            .OrderBy(r => r.Item1, SlackTsComparer.Instance)
            .ToList();

    /// <summary>
    /// Pending posts (no pick yet) that repeat another payment (<see cref="WalletDuplicates"/>), e.g. posted before duplicates were detected.
    /// One copy of each payment is always kept: the earliest one resolved in Slack, else the first push. Resolved posts are never returned.
    /// </summary>
    public IReadOnlyList<(string PostTs, WalletMatchRecord Record, string KeptTs)> PendingRepeatPosts(TimeSpan duplicateWindow)
    {
        var payments = MatchRecords.Values
            .Where(r => !FeedPayments.ContainsKey(r.Record.SourceTs)) //Feed message gone (e.g. deleted) but the post remains
            .Select(r => r.Record.ToNotification())
            .Concat(FeedPayments.Values);
        var originals = WalletDuplicates.FindOriginals(payments, duplicateWindow);
        string OriginalOf(string ts) => originals.GetValueOrDefault(ts, ts);

        var resolvedCopies = MatchRecords.Values
            .Where(r => r.Record.IsResolved)
            .GroupBy(r => OriginalOf(r.Record.SourceTs))
            .ToDictionary(g => g.Key, g => g.Select(r => r.Record.SourceTs).Min(SlackTsComparer.Instance)!);

        return PendingPosts()
            .Select(p =>
            {
                var original = OriginalOf(p.Record.SourceTs);
                return (p.PostTs, p.Record, KeptTs: resolvedCopies.GetValueOrDefault(original, original));
            })
            .Where(p => p.KeptTs != p.Record.SourceTs)
            .ToList();
    }

    public string? PermalinkFor(string channelId, string? ts) =>
        WorkspaceUrl.IsNullOrEmpty() || channelId.IsNullOrEmpty() || ts.IsNullOrEmpty()
            ? null
            : $"{WorkspaceUrl.TrimEnd('/')}/archives/{channelId}/p{ts!.Replace(".", "")}";

    /// <summary> Live feed messages, processed one at a time by the background service </summary>
    public Channel<MessageEvent> LiveMessages { get; } = System.Threading.Channels.Channel.CreateUnbounded<MessageEvent>(new UnboundedChannelOptions { SingleReader = true });

    public Task Ready => _ready.Task;

    public void SetResolved(string feedChannelId, string matchChannelId, string botUserId, string? workspaceUrl)
    {
        FeedChannelId = feedChannelId;
        MatchChannelId = matchChannelId;
        BotUserId = botUserId;
        WorkspaceUrl = workspaceUrl ?? "";
        _ready.TrySetResult();
    }
}

/// <summary> All Slack reads/writes for the Wallet feed. Categorisation runs in a fresh DI scope per call (the model file is re-read each time). </summary>
public class WalletSlackProcessor(
    ISlackApiClient slack,
    SlackWalletState state,
    SlackWalletOptions options,
    IServiceScopeFactory scopeFactory,
    ILogger<WalletSlackProcessor> logger)
{
    /// <summary> One re-check at a time (start-up, or after each pick that adds a rule) </summary>
    private readonly SemaphoreSlim _recheckLock = new(1, 1);

    /// <summary> Reads all visible match-channel posts to find which feed messages already have one </summary>
    public async Task LoadPostedAsync(CancellationToken ct)
    {
        await foreach (var message in _ReadHistory(state.MatchChannelId, ct))
        {
            if (_ReadRecord(message) is { } record)
            {
                state.PostedSourceTs.TryAdd(record.SourceTs, 0);
                state.SetRecord(record, message.Ts);
            }
        }
        logger.LogInformation("Slack wallet: found {Count} existing posts in match channel", state.PostedSourceTs.Count);
    }

    /// <summary> Scans the whole visible feed history (oldest first) and processes anything without a bot reaction </summary>
    public async Task CatchUpAsync(CancellationToken ct)
    {
        var messages = new List<MessageEvent>();
        await foreach (var message in _ReadHistory(state.FeedChannelId, ct))
        {
            if (_IsFeedMessage(message))
            {
                messages.Add(message);
            }
        }

        var processed = 0;
        foreach (var message in messages.OrderBy(m => m.Ts, StringComparer.Ordinal))
        {
            var botReactions = (message.Reactions ?? [])
                .Where(r => r.Users?.Contains(state.BotUserId) == true)
                .Select(r => r.Name)
                .ToImmutableArray();
            if (await ProcessAsync(new FeedMessage(message.Ts, _TextOf(message), botReactions), ct))
            {
                processed++;
            }
        }
        logger.LogInformation("Slack wallet: catch-up scanned {Total} feed messages, processed {Processed}", messages.Count, processed);
    }

    /// <summary>
    /// Deletes match-channel posts still awaiting a pick that repeat another payment, and marks their feed message 🔁.
    /// Live duplicates never get a post, so this only clears up ones posted before duplicates were detected (or missed). Runs after the start-up catch-up.
    /// </summary>
    public async Task DeleteRepeatPostsAsync(CancellationToken ct)
    {
        var deleted = 0;
        foreach (var (postTs, record, keptTs) in state.PendingRepeatPosts(options.DuplicateWindow))
        {
            if (state.MatchRecords.TryGetValue(record.SourceTs, out var latest) && latest.Record.IsResolved)
            {
                continue; //Picked or ignored in Slack while this was running
            }
            try
            {
                //React first: 🔁 stops the feed message being re-posted. A crash before the delete is caught on the next start-up, as the post is still pending.
                await _TryReact(record.SourceChannel, record.SourceTs, WalletFeedPlanner.ReactionDuplicate, ct);
                await _TryUnreact(record.SourceChannel, record.SourceTs, WalletFeedPlanner.ReactionNeedsMatch, ct);
            }
            catch (SlackException ex) when (ex.ErrorCode == "message_not_found")
            {
                //Feed message deleted: nothing to mark, still delete its post
            }
            catch (SlackException ex)
            {
                logger.LogError(ex, "Slack wallet: failed to mark {Ts} as a duplicate - keeping its post", record.SourceTs);
                continue;
            }

            try
            {
                await slack.Chat.Delete(postTs, state.MatchChannelId, ct);
            }
            catch (SlackException ex) when (ex.ErrorCode == "message_not_found")
            {
                //Already deleted
            }
            catch (SlackException ex)
            {
                logger.LogError(ex, "Slack wallet: failed to delete repeat post {PostTs}", postTs); //Retried on the next start-up
                continue;
            }
            state.MatchRecords.TryRemove(record.SourceTs, out _);
            state.PostedSourceTs.TryRemove(record.SourceTs, out _);
            deleted++;
            logger.LogInformation("Slack wallet: deleted repeat post for {Merchant} £{Amount} ({Ts}), a duplicate of {KeptTs}", record.Merchant, record.Amount, record.SourceTs, keptTs);

            await _TryThreadRepeatPostLink(record.SourceTs, keptTs, ct);
        }
        logger.LogInformation("Slack wallet: deleted {Deleted} repeat posts", deleted);
    }

    /// <summary>
    /// Re-runs pending posts (no pick yet) through the current rules. Any that now match - e.g. a rule added in the app or by a pick in Slack since,
    /// or a parsing fix - are updated to show the match, and 🔍 becomes ✅ on the feed message.
    /// Runs after the start-up catch-up, and after each Slack pick that adds a permanent rule.
    /// </summary>
    /// <param name="reason"> For logging, e.g. "start-up" </param>
    public async Task RecheckPendingAsync(string reason, CancellationToken ct)
    {
        await _recheckLock.WaitAsync(ct);
        try
        {
            await _RecheckPendingAsync(reason, ct);
        }
        finally
        {
            _recheckLock.Release();
        }
    }

    private async Task _RecheckPendingAsync(string reason, CancellationToken ct)
    {
        var pending = state.PendingPosts();
        var resolved = 0;
        foreach (var (postTs, record) in pending)
        {
            WalletEvaluation evaluation;
            using (var scope = scopeFactory.CreateScope())
            {
                var service = scope.ServiceProvider.GetRequiredService<IWalletMatchService>();
                if (!service.CanCategorise())
                {
                    return;
                }
                evaluation = service.Evaluate(record.ToNotification());
            }
            if (evaluation is not WalletEvaluation.Matched matched)
            {
                continue;
            }
            if (state.MatchRecords.TryGetValue(record.SourceTs, out var latest) && latest.Record.IsResolved)
            {
                continue; //Picked or ignored in Slack while this re-check was running
            }

            var updated = record.WithAutoMatch(matched.Section, matched.Match, DateTimeOffset.UtcNow);
            try
            {
                await _UpdatePostAndMarkDone(state.MatchChannelId, postTs, updated, ct);
                state.SetRecord(updated, postTs);
            }
            catch (SlackException ex)
            {
                //Stays pending; retried by the next re-check
                logger.LogError(ex, "Slack wallet: failed to update pending post {PostTs}", postTs);
                continue;
            }
            resolved++;
            logger.LogInformation("Slack wallet: pending {Merchant} £{Amount} now matches {Section}", updated.Merchant, updated.Amount, matched.Section.Name);
        }
        logger.LogInformation("Slack wallet: re-checked {Total} pending posts ({Reason}), {Resolved} now match a rule", pending.Count, reason, resolved);
    }

    public async Task ProcessLiveAsync(MessageEvent message, CancellationToken ct)
    {
        if (message.Channel != state.FeedChannelId || !_IsFeedMessage(message))
        {
            return;
        }
        await ProcessAsync(new FeedMessage(message.Ts, _TextOf(message), []), ct);
    }

    /// <returns> True if any action was taken </returns>
    public async Task<bool> ProcessAsync(FeedMessage message, CancellationToken ct)
    {
        var parsed = WalletNotificationParser.Parse(message.Text, message.Ts);
        if (parsed.IsSuccess)
        {
            state.FeedPayments[message.Ts] = parsed.Result!; //Cache every payment (incl. already processed) for map links when categorising
        }

        var action = WalletFeedPlanner.Plan(message, state.PostedSourceTs.Keys.ToHashSet());
        switch (action)
        {
            case FeedAction.Skip:
                return false;
            case FeedAction.MarkNeedsMatch:
                await _TryReact(state.FeedChannelId, message.Ts, WalletFeedPlanner.ReactionNeedsMatch, ct);
                return true;
        }

        if (!parsed.IsSuccess)
        {
            //No reaction: will be retried (and logged) on each startup, e.g. once the parser supports a new format
            logger.LogWarning("Slack wallet: could not parse feed message {Ts}: {Error}", message.Ts, parsed.Error);
            return false;
        }
        var notification = parsed.Result!;

        if (WalletDuplicates.FindOriginalOf(notification, state.FeedPayments.Values, options.DuplicateWindow) is { } originalTs)
        {
            await _MarkDuplicate(message, notification, originalTs, ct);
            return true;
        }

        using var scope = scopeFactory.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IWalletMatchService>();
        if (!service.CanCategorise())
        {
            logger.LogWarning("Slack wallet: match model not found - leaving {Ts} unprocessed", message.Ts);
            return false;
        }

        switch (service.Evaluate(notification))
        {
            case WalletEvaluation.Matched matched:
                logger.LogInformation("Slack wallet: {Merchant} £{Amount} matched {Section}", notification.Merchant, notification.Amount, matched.Section.Name);
                if (message.BotReactions.Contains(WalletFeedPlanner.ReactionNeedsMatch))
                {
                    await _TryUnreact(state.FeedChannelId, message.Ts, WalletFeedPlanner.ReactionNeedsMatch, ct); //Re-processed after its post was deleted
                }
                await _TryReact(state.FeedChannelId, message.Ts, WalletFeedPlanner.ReactionMatched, ct);
                break;

            case WalletEvaluation.Unmatched unmatched:
                var record = WalletMatchRecord.For(state.FeedChannelId, notification);
                var permalink = await _TryGetPermalink(state.FeedChannelId, message.Ts, ct);
                var (text, blocks) = WalletSlackBlocks.UnmatchedPost(record, permalink, unmatched.Suggestion);
                //Post first (with metadata), then react: a crash in between is caught by PostedSourceTs on the next run
                var posted = await slack.Chat.PostMessage(new Message
                {
                    Channel = state.MatchChannelId,
                    Text = text,
                    Blocks = blocks,
                    UnfurlLinks = false,
                    UnfurlMedia = false,
                    MetadataJson = _ToMetadata(record)
                }, ct);
                state.PostedSourceTs.TryAdd(notification.SourceTs, 0);
                state.SetRecord(record, posted.Ts);
                await _TryReact(state.FeedChannelId, message.Ts, WalletFeedPlanner.ReactionNeedsMatch, ct);
                logger.LogInformation("Slack wallet: {Merchant} £{Amount} posted for matching", notification.Merchant, notification.Amount);
                break;
        }
        return true;
    }

    /// <summary> A repeat push of an earlier payment: 🔁 (in place of any 🔍) and a thread reply linking to the original. No match-channel post. </summary>
    private async Task _MarkDuplicate(FeedMessage message, WalletNotification notification, string originalTs, CancellationToken ct)
    {
        if (message.BotReactions.Contains(WalletFeedPlanner.ReactionNeedsMatch))
        {
            await _TryUnreact(state.FeedChannelId, message.Ts, WalletFeedPlanner.ReactionNeedsMatch, ct); //Re-processed after its post was deleted
        }
        //React first: the reaction is the state. A crash before the reply only loses the (cosmetic) reply.
        await _TryReact(state.FeedChannelId, message.Ts, WalletFeedPlanner.ReactionDuplicate, ct);
        logger.LogInformation("Slack wallet: {Merchant} £{Amount} ({Ts}) is a duplicate of {OriginalTs}", notification.Merchant, notification.Amount, message.Ts, originalTs);

        await _TryThreadRepeatPostLink(message.Ts, originalTs, ct);
    }

    /// <summary> Thread reply on a duplicate feed message linking to the original. Cosmetic, so a failure is only logged. </summary>
    private async Task _TryThreadRepeatPostLink(string ts, string originalTs, CancellationToken ct)
    {
        var original = await _TryGetPermalink(state.FeedChannelId, originalTs, ct);
        try
        {
            await slack.Chat.PostMessage(new Message
            {
                Channel = state.FeedChannelId,
                ThreadTs = ts,
                Text = original != null
                    ? $":repeat: Duplicate of <{original}|this payment> - skipped"
                    : ":repeat: Duplicate of an earlier payment - skipped",
                UnfurlLinks = false,
                UnfurlMedia = false
            }, ct);
        }
        catch (SlackException ex)
        {
            logger.LogWarning("Slack wallet: could not reply to duplicate {Ts}: {Error}", ts, ex.Message);
        }
    }

    /// <summary> Validates and applies a pick; on success updates the match post and swaps 🔍 for ✅ on the feed message </summary>
    public async Task<OneOf<WalletPickResult, WalletPickErrors>> ApplyPickAsync(WalletActionContext context, WalletPick pick, CancellationToken ct)
    {
        OneOf<WalletPickResult, WalletPickErrors> result;
        using (var scope = scopeFactory.CreateScope())
        {
            result = scope.ServiceProvider.GetRequiredService<IWalletMatchService>().ApplyPick(context.Record.ToNotification(), pick, previous: context.Record);
        }
        if (!result.IsSuccess)
        {
            return result;
        }

        var updated = context.Record.WithPick(result.Success!, DateTimeOffset.UtcNow);
        await _SaveResolved(context, updated, ct);
        logger.LogInformation("Slack wallet: {Merchant} picked {Section} (once only: {Once})", updated.Merchant, updated.PickedSection, updated.OnceOnly);
        if (result.Success!.RuleAdded)
        {
            _RecheckPendingInBackground($"rule added for {updated.Merchant}");
        }
        return result;
    }

    /// <summary> "Ignore" (e.g. a work expense card): removes any rule a previous Slack pick added, updates the post, and swaps 🔍 (or ✅) for ⏩ on the feed message </summary>
    public async Task ApplyIgnoreAsync(WalletActionContext context, CancellationToken ct)
    {
        using (var scope = scopeFactory.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<IWalletMatchService>().ApplyIgnore(context.Record.ToNotification(), previous: context.Record);
        }
        var updated = context.Record.WithIgnore(DateTimeOffset.UtcNow);
        await _SaveResolved(context, updated, ct);
        logger.LogInformation("Slack wallet: {Merchant} £{Amount} ignored", updated.Merchant, updated.Amount);
    }

    /// <summary> Other pending posts may match the new rule. Not awaited, so the Slack button / form responds straight away. </summary>
    private void _RecheckPendingInBackground(string reason) =>
        _ = Task.Run(async () =>
        {
            try
            {
                await RecheckPendingAsync(reason, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Slack wallet: re-check of pending posts failed ({Reason})", reason);
            }
        });

    private async Task _SaveResolved(WalletActionContext context, WalletMatchRecord updated, CancellationToken ct)
    {
        state.SetRecord(updated, context.PostTs); //The pick is made (and any rule written), so suggest it straight away
        try
        {
            await _UpdatePostAndMarkDone(context.PostChannel, context.PostTs, updated, ct);
        }
        catch (Exception ex)
        {
            //The pick (and any rule) is already applied; don't fail the submission over the cosmetic update
            logger.LogError(ex, "Slack wallet: failed to update post for {Ts}", updated.SourceTs);
        }
    }

    /// <summary> Replaces the match post with the picked / ignored layout + metadata, and sets ✅ (or ⏩ if ignored) on the feed message in place of 🔍 </summary>
    private async Task _UpdatePostAndMarkDone(string? postChannel, string? postTs, WalletMatchRecord updated, CancellationToken ct)
    {
        if (postChannel != null && postTs != null)
        {
            var permalink = await _TryGetPermalink(updated.SourceChannel, updated.SourceTs, ct);
            var (text, blocks) = updated.IsIgnored
                ? WalletSlackBlocks.IgnoredPost(updated, permalink)
                : WalletSlackBlocks.PickedPost(updated, permalink);
            await slack.Chat.Update(new MessageUpdate
            {
                ChannelId = postChannel,
                Ts = postTs,
                Text = text,
                Blocks = blocks,
                MetadataJson = _ToMetadata(updated)
            }, ct);
        }
        var (done, replaced) = updated.IsIgnored
            ? (WalletFeedPlanner.ReactionIgnored, WalletFeedPlanner.ReactionMatched)
            : (WalletFeedPlanner.ReactionMatched, WalletFeedPlanner.ReactionIgnored);
        await _TryUnreact(updated.SourceChannel, updated.SourceTs, WalletFeedPlanner.ReactionNeedsMatch, ct);
        await _TryUnreact(updated.SourceChannel, updated.SourceTs, replaced, ct); //"Change…" between picked and ignored
        await _TryReact(updated.SourceChannel, updated.SourceTs, done, ct);
    }

    public ImmutableArray<WalletSectionOption> GetSectionOptions(DateOnly month)
    {
        using var scope = scopeFactory.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IWalletMatchService>().GetSectionOptions(month);
    }

    public static WalletMatchRecord? ReadRecord(MessageEvent message) => _ReadRecord(message);

    private static WalletMatchRecord? _ReadRecord(MessageEvent message) =>
        message.Metadata?.EventType == WalletMatchRecord.EventType
            ? WalletMatchRecord.FromJson(message.Metadata.Payload?.ToString())
            : null;

    private static MessageMetadata _ToMetadata(WalletMatchRecord record) => new()
    {
        EventType = WalletMatchRecord.EventType,
        Payload = JsonData.Parse(record.ToJson())
    };

    /// <summary> Top-level messages posted by people or the webhook (ignores edits, joins, thread replies etc.) </summary>
    private static bool _IsFeedMessage(MessageEvent message) =>
        (message.Subtype == null || message.Subtype == "bot_message") &&
        (message.ThreadTs == null || message.ThreadTs == message.Ts);

    private static string? _TextOf(MessageEvent message) =>
        !message.Text.IsNullOrWhiteSpace()
            ? message.Text
            : message.Attachments?.Select(a => a.Text ?? a.Fallback).FirstOrDefault(t => !t.IsNullOrWhiteSpace());

    private async IAsyncEnumerable<MessageEvent> _ReadHistory(string channelId, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        string? cursor = null;
        do
        {
            var page = await slack.Conversations.History(channelId, limit: 200, includeAllMetadata: true, cursor: cursor, cancellationToken: ct);
            foreach (var message in page.Messages)
            {
                yield return message;
            }
            cursor = page.HasMore ? page.ResponseMetadata?.NextCursor : null;
        } while (!cursor.IsNullOrEmpty());
    }

    private async Task<string?> _TryGetPermalink(string channelId, string ts, CancellationToken ct)
    {
        try
        {
            return (await slack.Chat.GetPermalink(channelId, ts, ct)).Permalink;
        }
        catch (SlackException ex)
        {
            logger.LogWarning("Slack wallet: no permalink for {Ts}: {Error}", ts, ex.Message);
            return null;
        }
    }

    private async Task _TryReact(string channelId, string ts, string reaction, CancellationToken ct)
    {
        try
        {
            await slack.Reactions.AddToMessage(reaction, channelId, ts, ct);
        }
        catch (SlackException ex) when (ex.ErrorCode == "already_reacted")
        {
        }
    }

    private async Task _TryUnreact(string channelId, string ts, string reaction, CancellationToken ct)
    {
        try
        {
            await slack.Reactions.RemoveFromMessage(reaction, channelId, ts, ct);
        }
        catch (SlackException ex) when (ex.ErrorCode == "no_reaction")
        {
        }
    }
}
