using AccountProcessor.Core.Wallet;
using SlackNet;
using SlackNet.Blocks;
using SlackNet.Events;
using SlackNet.Interaction;

namespace AccountProcessor.Slack;

/// <summary> Queues live messages; <see cref="WalletSlackBackgroundService"/> processes them in order </summary>
public class WalletMessageEventHandler(SlackWalletState state) : IEventHandler<MessageEvent>
{
    public Task Handle(MessageEvent slackEvent)
    {
        state.LiveMessages.Writer.TryWrite(slackEvent);
        return Task.CompletedTask;
    }
}

/// <summary> "Categorise…" / "Change…" open the form; the suggestion button applies a once-only pick directly; "Ignore" marks it as not needing a category </summary>
public class WalletButtonHandler(
    ISlackApiClient slack,
    WalletSlackProcessor processor,
    ILogger<WalletButtonHandler> logger) : IBlockActionHandler<ButtonAction>
{
    public async Task Handle(ButtonAction action, BlockActionRequest request)
    {
        if (action.ActionId is not (WalletSlackBlocks.ActionOpenForm or WalletSlackBlocks.ActionAcceptSuggestion or WalletSlackBlocks.ActionIgnore))
        {
            return;
        }
        var context = WalletActionContext.FromJson(action.Value);
        if (context == null)
        {
            logger.LogWarning("Slack wallet: button {Action} had no context", action.ActionId);
            return;
        }
        context = context with { PostChannel = request.Channel?.Id, PostTs = request.Message?.Ts };

        if (action.ActionId == WalletSlackBlocks.ActionOpenForm)
        {
            var options = processor.GetSectionOptions(context.Record.ToNotification().Month);
            await slack.Views.Open(WalletSlackBlocks.Form(context, options), triggerId: request.TriggerId);
            return;
        }

        if (action.ActionId == WalletSlackBlocks.ActionIgnore)
        {
            await processor.ApplyIgnoreAsync(context, CancellationToken.None);
            return;
        }

        var suggestedPick = new WalletPick(context.SectionValue, context.MatchOn, context.Record.ToNotification().DefaultDescription, OnceOnly: true);
        var result = await processor.ApplyPickAsync(context, suggestedPick, CancellationToken.None);
        if (!result.IsSuccess)
        {
            //Suggestion no longer valid (e.g. section removed): fall back to the form
            logger.LogWarning("Slack wallet: suggestion failed: {Errors}", string.Join("; ", result.Error!.Errors.Values));
            var options = processor.GetSectionOptions(context.Record.ToNotification().Month);
            await slack.Views.Open(WalletSlackBlocks.Form(context, options), triggerId: request.TriggerId);
        }
    }
}

/// <summary> Validates the form; errors are shown inline against the field </summary>
public class WalletFormSubmissionHandler(WalletSlackProcessor processor, ILogger<WalletFormSubmissionHandler> logger) : IViewSubmissionHandler
{
    public async Task<ViewSubmissionResponse> Handle(ViewSubmission viewSubmission)
    {
        var context = WalletActionContext.FromJson(viewSubmission.View.PrivateMetadata);
        if (context == null)
        {
            logger.LogWarning("Slack wallet: form submitted without context");
            return new ViewErrorsResponse { Errors = new Dictionary<string, string> { [WalletSlackBlocks.BlockSection] = "Form expired - press Categorise… again" } };
        }

        var pick = WalletSlackBlocks.ReadForm(viewSubmission.View.State);
        var result = await processor.ApplyPickAsync(context, pick, CancellationToken.None);
        if (!result.IsSuccess)
        {
            return new ViewErrorsResponse
            {
                Errors = result.Error!.Errors.ToDictionary(e => WalletSlackBlocks.BlockIdFor(e.Key), e => e.Value)
            };
        }
        return ViewSubmissionResponse.Null;
    }

    public Task HandleClose(ViewClosed viewClosed) => Task.CompletedTask;
}
