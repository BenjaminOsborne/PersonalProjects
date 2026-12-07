using AccountProcessor.Core.Wallet;

namespace AccountProcessor.Slack;

/// <summary> Bound from the "Slack" config section. Tokens belong in user-secrets / environment variables, never appsettings.json. </summary>
public class SlackWalletOptions
{
    public const string SectionName = "Slack";

    /// <summary> Set false to switch the Slack service off without removing tokens </summary>
    public bool Enabled { get; set; } = true;

    /// <summary> Bot User OAuth Token ("xoxb-...") </summary>
    public string? BotToken { get; set; }

    /// <summary> App-Level Token with connections:write ("xapp-...") - required for Socket Mode </summary>
    public string? AppToken { get; set; }

    /// <summary> Channel the Wallet webhook posts into (read only, plus reactions) </summary>
    public string FeedChannel { get; set; } = "wallet";

    /// <summary> Channel the bot posts unmatched transactions into </summary>
    public string MatchChannel { get; set; } = "wallet-match";

    /// <summary> A repeat push of the same payment (merchant, amount, card) within this many minutes is a duplicate: no post in the match channel </summary>
    public double DuplicateWindowMinutes { get; set; } = WalletDuplicates.DefaultWindow.TotalMinutes;

    public TimeSpan DuplicateWindow => TimeSpan.FromMinutes(DuplicateWindowMinutes);

    public bool IsConfigured =>
        Enabled && !string.IsNullOrWhiteSpace(BotToken) && !string.IsNullOrWhiteSpace(AppToken);
}
