See: `{GoogleDrive}\Finances\Accounting\AccountProcessor` for the README.md on adding user-secrets tokens for connecting to slack

## Running in Docker (Linux container)

Prerequisites: Docker Desktop (WSL2 backend), and Google Drive for Desktop in **Mirror** mode so
`C:\Users\Ben\GoogleDrive\Finances\Accounting\AccountProcessor\MatchModel.json` is a real file on disk.

```powershell
copy .env.example .env    # then fill in SLACK_BOT_TOKEN / SLACK_APP_TOKEN
docker compose up -d --build
start http://localhost:8080
```

- **Match file**: the Drive folder is bind-mounted live at `/data` (`ACCOUNTPROCESSOR_MODEL_PATH=/data/MatchModel.json`).
  It is not a copy: app writes go straight to the mirrored folder (and so to the cloud), and Drive's changes are seen on the next read.
  The *folder* is mounted rather than the file, because Drive replaces files by rename, which a single-file mount would miss.
  Change the location with `MODEL_DIR` in `.env`.
- **Slack**: tokens come from `.env` (gitignored) as `Slack__BotToken` / `Slack__AppToken`. The container runs as Production, so user-secrets are not used.
  Leave them blank to run without Slack.
- Runs over plain HTTP on `HOST_PORT` (default 8080). Culture is `en-GB` and time zone `Europe/London`, matching Windows.
- Avoid running the Windows (`dotnet run`) instance at the same time: both write the same file, and the last write wins.
- Logs: `docker compose logs -f`. Stop: `docker compose down`.
