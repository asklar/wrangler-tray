# Wrangler Tray

A Windows system tray app that monitors your Cloudflare Workers and Pages deployments and notifies you when they complete or fail.

![.NET 10](https://img.shields.io/badge/.NET-10.0-blue)
![WPF](https://img.shields.io/badge/UI-WPF-purple)
![Cloudflare](https://img.shields.io/badge/Cloudflare-API-orange)

## Features

- **System tray app** — runs quietly in the background, click the tray icon to see deployments
- **Monitors both Workers and Pages** deployments across all your Cloudflare accounts
- **Windows toast notifications** when deployments succeed, fail, or are newly created
- **Dual authentication:**
  - `wrangler login` — browser-based OAuth (preferred, reuses Cloudflare's own flow)
  - API Token — paste a token from the Cloudflare dashboard (no wrangler required)
- **Auto-detects wrangler** and offers to install it via npm if missing
- **Configurable** polling interval, notification preferences, startup with Windows

## Requirements

- Windows 10 or later
- (Optional) Node.js + wrangler CLI for browser-based login

## Installation

1. Download the latest `WranglerTray-vX.X.X-win-x64.zip` from [Releases](https://github.com/asklar/wrangler-tray/releases)
2. Extract the zip to a folder (e.g. `C:\Program Files\WranglerTray`)
3. Run `WranglerTray.exe`

The release is a self-contained single-file binary — no .NET runtime installation required.

## Getting Started

1. **Run `WranglerTray.exe`** — the app starts in the system tray

2. **Right-click the tray icon** → Settings

3. **Log in** using either:
   - Click "Login with Wrangler" to open your browser and authenticate with Cloudflare
   - Or paste a Cloudflare API token with read permissions for Workers and Pages

4. **Left-click the tray icon** to see your recent deployments

## API Token Permissions

If using an API token, create one at [dash.cloudflare.com/profile/api-tokens](https://dash.cloudflare.com/profile/api-tokens) with:
- `Account` → `Workers Scripts` → `Read`
- `Account` → `Cloudflare Pages` → `Read`

## Authentication Lifecycle

Deployment requests read Wrangler's local credentials and expiration time without
starting a process. Startup does not invoke Wrangler to restore a session.
The app runs a non-interactive `wrangler whoami` only when the access token has
actually expired or a Cloudflare API request returns HTTP 401. Wrangler remains
responsible for renewing and storing its own OAuth credentials; `wrangler login`
only runs when you click "Login with Wrangler".

Concurrent requests share renewal work. Each renewal has a 30-second timeout;
temporary failures retry after 1, 2, 4, 8, then at most every 15 minutes instead
of launching Wrangler on every deployment poll. Network or CLI failures are
reported without treating them as a logout. Credentials updated by another
Wrangler process are picked up on the next request.

Deleted or cleared credentials, an expired token without a refresh token, an
explicit Wrangler login-required error (including `invalid_grant`), or a token
still rejected after renewal require signing in again in Settings.
API tokens are not automatically renewed; an HTTP
401 requires a replacement token. HTTP 403 (insufficient permissions) does not
trigger renewal or logout.

## Architecture

```
WranglerTray/
├── Models/           — Data models and API DTOs
├── Services/         — Auth, API client, polling monitor, notifications, settings
├── ViewModels/       — MVVM view models (CommunityToolkit.Mvvm)
├── Views/            — WPF windows (deployment list, settings)
└── App.xaml.cs       — Entry point, tray icon setup, service wiring
```

## Building from Source

Requires [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```bash
cd WranglerTray
dotnet run                # run in debug mode
dotnet publish -c Release -r win-x64 /p:PublishAot=true  # native AOT build
```

## Offline Integration Tests

Run the test suite from the repository root on Windows:

```powershell
dotnet test .\WranglerTray.Tests\WranglerTray.Tests.csproj
```

`WranglerTray.Tests\Mocks\AppTestHarness.cs` composes the real authentication,
API client, deployment monitor, and notification services with two reusable fakes:

- **MockWranglerAuth** simulates login and renewal, writes Wrangler-format TOML
  into a unique temporary directory, and isolates the encrypted API-token file.
  Login cancellation, renewal failure/revocation, external credential changes,
  and delayed operations can be controlled without launching Wrangler or a browser.
- **MockCloudflareBackend** intercepts HTTP in process. Synthetic JSON fixtures
  cover every endpoint currently consumed by the app: accounts, user identity,
  Workers scripts/deployments, and Pages projects/deployments. It supports token
  expiry/revocation, changing deployment state, pagination metadata, queued HTTP
  errors (including `Retry-After`), network errors, malformed payloads, and
  explicitly paused responses. Unregistered routes and real hosts fail rather
  than falling back to the network.

The harness records outbound requests, monitor errors, and actual toast XML
instead of displaying desktop notifications. Its manual clock controls token
expiry and renewal backoff; call `PollAsync` explicitly rather than starting
the real polling timer. For example:

```csharp
using var app = new AppTestHarness();
await app.Monitor.PollAsync();
app.Cloudflare.SetPagesDeploymentStatus(
    "account-a", "site-a", "pages-deployment-a", "success");
await app.Monitor.PollAsync();
Assert.Single(app.Notifications);
```

Configure accepted HTTP tokens separately from Wrangler's local credentials to
test server-side rejection and rotation. `OnLogin`/`OnRefresh` control custom
auth outcomes; `PauseNextRequest` provides an explicit start/release barrier for
race scenarios without sleeps.

The monitoring tests also exercise the real deployment-list view model
on a test-only STA dispatcher. Its injected settings-save callback rejects writes;
the tests never construct `WranglerTray.App` or show windows. Paused HTTP responses
make logout, Stop, and account-switch races reproducible without sleeps.

The monitoring regressions cover last-good history during partial failures,
independent project recovery, notification preferences, and invalidated polls.
Run them separately from the original authentication/API controls if needed:

```powershell
dotnet test .\WranglerTray.Tests\WranglerTray.Tests.csproj --filter "Category!=MonitoringRegression"
dotnet test .\WranglerTray.Tests\WranglerTray.Tests.csproj --filter "Category=MonitoringRegression"
```

These are integration tests, not WPF UI automation or an emulator
of all Cloudflare behavior. They do not execute the real CLI process runner,
exercise browser OAuth, or establish that the fixtures match future API changes.
Successful scopes update even when another project fails. Failed scopes keep their
last-good rows, and the error remains visible until a poll completes without
errors. Changing accounts or authentication sessions discards the old monitoring
baseline; the new account's first load is quiet. A successful empty first load
still establishes a baseline, so later deployments can notify normally.

## Manual App Smoke Test

The offline suite verifies service and view-model behavior. Use this checklist
for the real Wrangler CLI/browser, Cloudflare account permissions, WPF/tray UI,
settings persistence, and Windows toast delivery. The candidate uses your normal
per-user settings and credentials; use non-production Workers/Pages projects for
test deployments.

1. **Start only the candidate.** Exit the installed app using its tray **Exit**
   command, not just by closing Settings. From the candidate checkout run
   `dotnet run --project .\WranglerTray\WranglerTray.csproj --configuration Release`.
   Confirm one tray icon appears; the single-instance guard must not leave the
   installed app running instead of the candidate.
2. **Check real authentication.** Open Settings and confirm the restored identity
   and account list. To exercise browser OAuth, explicitly log out and choose
   **Login with Wrangler**; expect the browser only after that action. If API-token
   login is part of your usage, also test a token with the read permissions above.
3. **Check ordinary polling.** Select an account, open the deployment list, and
   refresh. Verify familiar Workers/Pages rows, project filters, skipped-build
   filtering, dashboard links, and an advancing last-checked time. The first
   successful load must not replay old deployment notifications.
4. **Check a real Pages build.** After that initial load, enable success/failure
   notifications and leave new-deployment notifications off. Trigger a build in
   a test Pages project. Verify its active/terminal status and exactly one
   completion toast, including after several more refreshes. If practical, repeat
   with an intentionally failed test build. Check Windows notification settings
   and Notification Center if no toast is visible; the offline toast capture
   cannot verify operating-system delivery.
5. **Check a transient outage.** When safe, briefly disconnect networking and
   refresh. Expect an error in the deployment list and tray tooltip, with
   last-good rows retained rather than a misleading empty list. Reconnect and
   refresh (or wait for automatic polling): current data should return, the error
   should clear after all scopes recover, and monitoring should resume without
   another browser login. A deployment that completed during the outage should
   notify once, not on every subsequent poll.
6. **Check session boundaries.** While a refresh is running, switch accounts or
   log out. Old rows should clear immediately, and the old refresh must not bring
   them back or issue completion toasts. Sign in/select the intended account and
   confirm a quiet initial load followed by normal updates. If responses finish
   too quickly to overlap the actions, record that the manual race was not
   exercised; the offline tests use explicit response barriers for this case.
7. **Check normal desktop use and restart.** Open/hide the deployment flyout,
   navigate to Settings, change the polling interval and notification preferences,
   and confirm the app remains responsive. Exit from the tray, relaunch the same
   candidate, and verify saved preferences/authentication, a single tray icon,
   normal polling, and no historical-notification burst.

## Releasing

Push a version tag to trigger the GitHub Actions release pipeline:

```bash
git tag v1.0.0
git push origin v1.0.0
```

This builds a native AOT binary, zips it, and publishes it as a GitHub Release.

## License

MIT
