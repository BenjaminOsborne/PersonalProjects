# AccountProcessor.E2ETests

Playwright smoke tests that drive the real app through the **WebAssembly** UI.
Detailed behaviour is covered by the faster in-process tests in `AccountProcessor.Tests`.

Each test hosts the app on Kestrel (via `WebApplicationFactory`) with `UseServerMode=false`,
and points the match model at a temp copy of `AccountProcessor.Tests/TestData/TestMatchModel.json`
(via the `ACCOUNTPROCESSOR_MODEL_PATH` environment variable), so your real Google Drive model is never touched.

## One-off setup (install the browser)

```powershell
dotnet build
pwsh AccountProcessor.E2ETests/bin/Debug/net11.0/playwright.ps1 install chromium
```

## Run

```powershell
dotnet test AccountProcessor.E2ETests
```

- `HEADED=1` runs with a visible browser (slowed down).
- On failure, a Playwright trace is written to `bin/Debug/net11.0/playwright-traces/<test>.zip`;
  open it with `pwsh bin/Debug/net11.0/playwright.ps1 show-trace <file>`.
