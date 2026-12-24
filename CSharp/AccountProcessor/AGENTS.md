# Account Processor

AccountProcessor is a Blazor Server application that categorises bank transactions into a report.
- Bank Transactions are loaded in a CSV format.
- They are then categorised into a Category and a section within it
- The matching rules for this are loaded from a local json file, synced with Google Drive

The application exports:
- A transaction list (which is then saved for long term record)
- The categorised transactions into a spreadsheet, to be imported into a long term report

It is built on ASP.NET Core 11

## Slack Wallet integration

A background service (`AccountProcessor/Slack`, logic in `AccountProcessor.Core/Wallet`) watches Google Wallet payments posted to Slack `#wallet`,
reacts ✅ to ones the match rules already categorise, and posts the rest to `#wallet-match` with a form to pick a section.
It only runs when `Slack:BotToken` and `Slack:AppToken` are configured. See `AccountProcessor/Slack/README.md`.
Repeat webhook pushes of the same payment (same merchant, amount and card within `Slack:DuplicateWindowMinutes`, default 5, of the previous copy;
`WalletDuplicates`) get a bot 🔁 and a thread reply instead of a `#wallet-match` post, and are left out of month-end pairing.
On start-up, `#wallet-match` posts still awaiting a pick that repeat another payment are deleted (`DeleteRepeatPostsAsync`); one copy is always kept, and
picked / ignored posts are never deleted.

The form's section picker follows the app: the 4 most recently used sections (`RecentSections`, by newest rule `CreatedAt`) in a
"Recently used" option group above "All sections". Their copies at the top carry a `recent:`-prefixed value (Slack option values
should be unique), stripped by `WalletSlackBlocks.ReadForm`; both groups together stay within Slack's 100 options.

What a pick in Slack does:
- **Permanent rule** (Once only unticked): written to the model straight away, with `"Source": "Slack"` on the match.
  "Change…" in Slack deletes the previous rule first, but only if it is Slack-sourced (rules created in the app are never touched).
  `Source` is optional and omitted from the json when null.
  Then every other `#wallet-match` post awaiting a pick is re-checked against the rules (`RecheckPendingAsync`, also run at start-up),
  and ones that now match are marked "Matched by existing rule".
- **Once only**: kept in Slack only (message metadata on the `#wallet-match` post) - never written to the model from Slack.
- **Ignore** (e.g. a work expense card): recorded in Slack only (`ignored` in the metadata), ⏩ on the `#wallet` message. Removes a previous
  Slack-sourced rule like "Change…" does; never offered as a suggestion at month end.

Month-end (Categorise tab), Slack is an extra source for `TransactionCategoriser`, via `IWalletPaymentStore`:
- Bank transactions are paired with Wallet payments (`WalletPairing`): same amount, bank date from the payment day to 3 days after.
- An unmatched transaction's suggestion comes from a paired payment's Slack pick (section, once only, description), ahead of
  suggestions from previous transactions. Accepting it with "+" writes the usual rule / match-once on the bank description.
- Every row carries its paired `WalletPayment`(s) (all candidates if ambiguous), shown as map / Slack links with a tooltip of what happened in Slack.
- The store is an in-memory cache kept by the background service (`SlackWalletPaymentStore`), so categorising never calls Slack.
  Without Slack it is `NoWalletPaymentStore` (also what tests pass). Slack keeps 90 days of history on the free plan.
- Tests and the E2E host set `Slack:Enabled=false` so they never touch real Slack.
