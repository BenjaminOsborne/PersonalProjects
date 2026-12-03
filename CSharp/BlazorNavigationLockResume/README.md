# NavigationLock keeps asking "Leave site?" after a circuit resumes

A minimal Blazor Server app and a Playwright test that show `NavigationLock` with `ConfirmExternalNavigation="true"`
staying on after the page that had it is left, once the circuit has been paused and resumed.

Found with .NET SDK 11.0.100 and `Microsoft.AspNetCore.App` 11.0.0.

## What happens

1. Open a page with `<NavigationLock ConfirmExternalNavigation="true" />`. Closing or reloading the tab asks "Leave
   site?", as expected.
2. Pause and resume the circuit: `Blazor.pauseCircuit()` then `Blazor.resumeCircuit()`. A server does this to every
   circuit when it shuts down gracefully, such as during a release.
3. Go to a page with no `NavigationLock`.

**Expected:** closing or reloading the tab no longer asks.

**Actual:** it still asks, on every page, until the tab is reloaded.

Without step 2, it works as expected.

## Why

In `blazor.web.js`, `NavigationLock`'s JavaScript keeps one `Set` of ids for the life of the tab. In effect, as the
shipped script is minified:

```js
const ids = new Set();
enableNavigationPrompt(id)  { if (ids.size === 0) window.addEventListener("beforeunload", handler); ids.add(id); }
disableNavigationPrompt(id) { ids.delete(id); if (ids.size === 0) window.removeEventListener("beforeunload", handler); }
```

Each `NavigationLock` instance makes its own id. When the circuit pauses, the lock's id stays in the set. The old
circuit has gone, so it can never remove it. The resumed circuit renders a new `NavigationLock`, which adds a new id,
and later removes only that one when the page is left. The id from before the pause stays in the set, so the
`beforeunload` listener is never removed.

Nothing clears the set when a circuit resumes.

## Running it

Needs the .NET 11 SDK. The first run downloads Chromium for Playwright.

```bash
dotnet test
```

`LeavingThePageWithTheLock_StopsTheBrowserAskingBeforeLeavingAsync` runs twice:

- `pauseAndResume: false` passes
- `pauseAndResume: true` fails: `With no NavigationLock on the page, closing or reloading the tab should not ask.
  Expected: False, But was: True`

The test raises `beforeunload` on the page and checks whether a listener cancels it, rather than reloading the page,
so the result does not depend on how a headless browser handles the dialog.

To see it by hand, run the app (`dotnet run --project App`), open it, click something on the page (browsers only ask
after the page has been used), then in the browser console run `await Blazor.pauseCircuit(); await
Blazor.resumeCircuit();`, follow the link, and reload.

## A possible fix

Forget the ids from an earlier circuit when a new one starts or resumes. For example, clear the set when a circuit
starts, or key each id by its circuit and drop the ids of any other circuit.
