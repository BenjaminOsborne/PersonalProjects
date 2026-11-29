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
