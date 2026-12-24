using SlackNet;
using SlackNet.SocketMode;
using SlackNet.WebApi;

namespace AccountProcessor.Slack;

/// <summary>
/// 1. Resolves channel names and the bot's user id
/// 2. Connects Socket Mode (no public endpoint needed) for live messages and button/form interactions
/// 3. Catches up on the whole visible feed history, deletes repeat posts of the same payment, then re-checks posts still awaiting a pick against the current rules
/// 4. Processes live feed messages one at a time (so catch-up and live events never race)
/// </summary>
public class WalletSlackBackgroundService(
    ISlackApiClient slack,
    ISlackSocketModeClient socketMode,
    SlackWalletOptions options,
    SlackWalletState state,
    WalletSlackProcessor processor,
    ILogger<WalletSlackBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan _retryDelay = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _InitialiseAsync(stoppingToken);
                break;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Slack wallet: start-up failed, retrying in {Delay}", _retryDelay);
                await Task.Delay(_retryDelay, stoppingToken);
            }
        }

        await foreach (var message in state.LiveMessages.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await processor.ProcessLiveAsync(message, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                //Left without a reaction, so it is retried by the next start-up catch-up
                logger.LogError(ex, "Slack wallet: failed to process message {Ts}", message.Ts);
            }
        }
    }

    private async Task _InitialiseAsync(CancellationToken ct)
    {
        var auth = await slack.Auth.Test(ct);
        var feedId = await _FindChannelId(options.FeedChannel, ct);
        var matchId = await _FindChannelId(options.MatchChannel, ct);
        var botUserId = auth.UserId ?? throw new InvalidOperationException("Slack auth.test returned no bot user id - check Slack:BotToken is a bot (xoxb-) token");
        state.SetResolved(feedId, matchId, botUserId, auth.Url);
        logger.LogInformation("Slack wallet: reading #{Feed}, posting to #{Match} as {Bot}", options.FeedChannel, options.MatchChannel, auth.User);

        //Connect before catching up, so nothing posted during catch-up is missed (it queues in LiveMessages)
        if (!socketMode.Connected)
        {
            await socketMode.Connect(new SocketModeConnectionOptions(), ct);
        }

        await processor.LoadPostedAsync(ct);
        await processor.CatchUpAsync(ct);
        await processor.DeleteRepeatPostsAsync(ct);
        await processor.RecheckPendingAsync("start-up", ct);
    }

    private async Task<string> _FindChannelId(string name, CancellationToken ct)
    {
        var trimmed = name.TrimStart('#');
        string? cursor = null;
        do
        {
            var page = await slack.Conversations.List(
                excludeArchived: true,
                limit: 1000,
                types: [ConversationType.PublicChannel, ConversationType.PrivateChannel],
                cursor: cursor,
                cancellationToken: ct);
            var found = page.Channels.FirstOrDefault(c => c.Name == trimmed || c.Id == trimmed);
            if (found != null)
            {
                if (!found.IsMember)
                {
                    throw new InvalidOperationException($"Bot is not a member of #{trimmed} - invite it with /invite");
                }
                return found.Id;
            }
            cursor = page.ResponseMetadata?.NextCursor;
        } while (!string.IsNullOrEmpty(cursor));

        throw new InvalidOperationException($"Slack channel #{trimmed} not found (or bot lacks channels:read / groups:read)");
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (socketMode.Connected)
        {
            await socketMode.DisconnectAsync();
        }
        await base.StopAsync(cancellationToken);
    }
}
