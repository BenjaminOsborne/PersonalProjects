# Account Processor

AccountProcessor is a Blazor Server application that categorises bank transactions into a report.
- Bank Transactions are loaded in a CSV format.
- They are then categorised into a Category and a section within it
- The matching rules for this are loaded from a local json file, synced with Google Drive

The application exports:
- A transaction list (which is then saved for long term record)
- The categorised transactions into a spreadsheet, to be imported into a long term report

It is built on ASP.NET Core 11