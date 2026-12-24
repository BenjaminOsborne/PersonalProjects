# Slack Wallet categorisation

A background service that watches the Google Wallet feed in Slack and lets you categorise phone payments as they happen.

## Flow

1. The Wallet webhook posts each phone payment into `#wallet`.
2. The service runs the payment title through the existing match rules:
   - **Matched** → reacts ✅ on the `#wallet` message. Nothing else.
   - **Not matched** → posts into `#wallet-match` (with a link back to the original) and reacts 🔍 on the `#wallet` message.
   - **Duplicate** → the phone sometimes pushes the same payment more than once. A message with the same merchant, amount and card as an earlier one,
     with a payment time within 5 minutes of it, gets 🔁 and a thread reply linking to the original - no post in `#wallet-match`, and it's
     left out of month-end pairing. The map link is ignored (location can shift between pushes). Repeats collapse into the first push
     (each compared with the previous copy). Anything that differs, or arrives later, is a new payment.
     Repeats that already have a `#wallet-match` post are deleted on start-up (below).
3. In `#wallet-match`:
   - **Categorise…** opens a form: *Section* (`Category: Section`, filtered to the payment's month), *Once only*, *Match on*, *Description*.
   - **✓ &lt;Section&gt;** (shown when a previous one-off match suggests a section) records that section once only, in one tap.
   - **Ignore** is for a payment that doesn't need categorising (e.g. a work expense card): the post shows "⏩ Ignored" and 🔍 becomes ⏩
     on the `#wallet` message. Nothing is written to the model (a permanent rule a previous Slack pick added is removed), and it isn't suggested
     at month end. **Categorise…** on the ignored post undoes it. A picked post also has **Ignore**.
   - After saving, the post is updated to show the pick (**Change…** re-opens the form) and 🔍 becomes ✅ on the `#wallet` message. The post is kept.
4. What a pick does:
   - **Once only unticked** → a permanent match rule is added to the model straight away (validated against the Wallet title), with `"Source": "Slack"`.
     **Change…** replaces it: the previous rule is deleted first, but only if it has `"Source": "Slack"` (rules created in the app are never touched).
     Every other `#wallet-match` post still awaiting a pick is then re-checked against the rules (in the background), so ones the new rule matches
     update to "✅ … Matched by existing rule" without needing a pick each.
   - **Once only ticked** → recorded in Slack only (nothing written to the model). It's offered as a suggestion when categorising in the app (below),
     because the bank's date for the payment can differ from the payment date.

## In the app

When categorising, bank transactions are paired with Wallet payments: **same amount**, bank date from the **payment day to 3 days after**.

- **Unmatched rows**: if a paired payment was categorised in Slack, its section, *Once only* and *Description* are pre-filled as the suggestion
  (taking priority over a suggestion from a previous transaction). Click **+** to accept - this writes the usual rule / match-once on the bank's description.
- **All rows** (matched or not) show a 📍 map link and a Slack link for the paired payment, or for each candidate (with its time) if more than one could be it.

This reads an in-memory cache kept by the background service (no Slack calls while categorising), so it appears once the service has caught up after start-up.
Slack keeps 90 days of history on the free plan, so older months show no Wallet details (their categorisation is safe in the model).

## State and recovery

All state lives in Slack, so there's no local database:
- A **bot** ✅ on a `#wallet` message = done, a bot ⏩ = ignored (also done), a bot 🔁 = duplicate (also done). A bot 🔍 = awaiting a pick in `#wallet-match`. Reactions from anyone else are ignored.
- If a `#wallet-match` post is deleted, its `#wallet` message is processed again on the next start-up (✅ if a rule now matches, else a fresh post).
- Each `#wallet-match` post carries message metadata (`event_type: wallet_match`) with the source message's `ts`, plus the pick once made.

On start-up the service reads all visible `#wallet-match` posts, then scans all visible `#wallet` history (90 days on free Slack)
and processes every message without a bot reaction. Posting happens before reacting, and a post found for an unreacted message just gets its 🔍,
so a crash between the two never duplicates a post. Messages that can't be parsed are logged and left unreacted (retried on next start-up).

After the catch-up, repeat posts are cleared up (e.g. from before duplicates were detected): where several `#wallet-match` posts are for the same payment
(same duplicate rule as above), those still awaiting a pick are deleted and their `#wallet` message gets 🔁 and a thread reply in place of 🔍.
One is always kept: the one you picked / ignored, else the first. Picked or ignored posts are never deleted.
The repeated messages in `#wallet` itself stay, as a bot can only delete its own messages.

Then (and after each Slack pick that adds a permanent rule), every `#wallet-match` post still awaiting a pick is re-checked against the current rules. Any that now match
(e.g. you added a rule in the app since) are updated to "✅ … Matched by existing rule", and 🔍 becomes ✅ on the `#wallet` message.

## Slack app setup

In your Slack app's settings (https://api.slack.com/apps):

1. **Socket Mode**: enable it. Create an **App-Level Token** with scope `connections:write` (`xapp-...`).
2. **OAuth & Permissions** → Bot Token Scopes:
   - `channels:history`, `channels:read`, `chat:write`, `reactions:write`
   - plus `groups:history`, `groups:read` if either channel is private
3. **Event Subscriptions**: enable, and subscribe to bot event `message.channels` (and `message.groups` if private).
4. **Interactivity & Shortcuts**: enable (no Request URL is needed with Socket Mode).
5. Reinstall the app to the workspace, and copy the **Bot User OAuth Token** (`xoxb-...`).
6. Create `#wallet-match`, and `/invite` the bot to both `#wallet` and `#wallet-match`.

Equivalent app manifest fragment:

```yaml
features:
  bot_user:
    display_name: Account Processor
oauth_config:
  scopes:
    bot: [channels:history, channels:read, chat:write, reactions:write]
settings:
  event_subscriptions:
    bot_events: [message.channels]
  interactivity:
    is_enabled: true
  socket_mode_enabled: true
```

## Configuration

Tokens go in user-secrets (or environment variables `Slack__BotToken` / `Slack__AppToken`), never `appsettings.json`:

```powershell
cd AccountProcessor
dotnet user-secrets set "Slack:BotToken" "xoxb-..."
dotnet user-secrets set "Slack:AppToken" "xapp-..."
```

Optional settings (defaults shown):

```json
"Slack": { "Enabled": true, "FeedChannel": "wallet", "MatchChannel": "wallet-match", "DuplicateWindowMinutes": 5 }
```

Without both tokens the service doesn't start (the app logs a notice), so tests and Slack-free runs are unaffected.
User-secrets are only loaded in the Development environment, which is what `dotnet run` / `CmdRun.bat` use.

## Code

- `AccountProcessor.Core/Wallet` – Slack-independent logic: message parsing, categorisation / pick validation, metadata record, processing plan, duplicate detection (`WalletDuplicates`),
  pairing with bank transactions (`WalletPairing`, used by `TransactionCategoriser` via `IWalletPaymentStore`).
  Unit tested in `AccountProcessor.Tests/WalletTests.cs` and `WalletSuggestionTests.cs`.
- `AccountProcessor/Slack` – SlackNet integration: background service, payment cache (`SlackWalletPaymentStore`), Block Kit layouts, event / button / form handlers.
- `AccountProcessor.Client/Pages/WalletLinks.razor` – map / Slack links shown on the Categorise tab rows.
