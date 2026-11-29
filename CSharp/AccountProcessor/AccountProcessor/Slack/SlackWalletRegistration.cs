using AccountProcessor.Core.Wallet;
using SlackNet.Blocks;
using SlackNet.Events;
using SlackNet.Extensions.DependencyInjection;

namespace AccountProcessor.Slack;

public static class SlackWalletRegistration
{
    /// <summary>
    /// Registers the Wallet -> Slack categorisation service. No-op (logs at startup) unless Slack tokens are configured,
    /// so tests and anyone running without Slack are unaffected.
    /// </summary>
    public static void AddSlackWallet(this WebApplicationBuilder builder)
    {
        var options = builder.Configuration.GetSection(SlackWalletOptions.SectionName).Get<SlackWalletOptions>() ?? new SlackWalletOptions();
        builder.Services.AddSingleton(options);
        builder.Services.AddScoped<IWalletMatchService, WalletMatchService>();
        builder.Services.AddScoped<IWalletMonthEndService, WalletMonthEndService>();

        if (!options.IsConfigured)
        {
            builder.Services.AddSingleton<IWalletPickSource, NoWalletPickSource>();
            builder.Services.AddHostedService<SlackWalletDisabledNotice>();
            return;
        }

        builder.Services.AddSingleton<IWalletPickSource, SlackWalletPickSource>();

        builder.Services.AddSingleton<SlackWalletState>();
        builder.Services.AddSingleton<WalletSlackProcessor>();
        builder.Services.AddSlackNet(c => c
            .UseApiToken(options.BotToken!)
            .UseAppLevelToken(options.AppToken!)
            .RegisterEventHandler<MessageEvent, WalletMessageEventHandler>()
            .RegisterBlockActionHandler<ButtonAction, WalletButtonHandler>()
            .RegisterViewSubmissionHandler<WalletFormSubmissionHandler>(WalletSlackBlocks.FormCallbackId));
        builder.Services.AddHostedService<WalletSlackBackgroundService>();
    }
}

internal class SlackWalletDisabledNotice(ILogger<SlackWalletDisabledNotice> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("Slack wallet service not running: set Slack:BotToken and Slack:AppToken to enable it");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
