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
  - Native Cloudflare browser sign-in using OAuth Authorization Code with PKCE
  - API Token — paste a read-only token from the Cloudflare dashboard
- **Self-contained** — no .NET runtime, Node.js, npm, or Wrangler installation required by releases
- **Configurable** polling interval, notification preferences, startup with Windows

## Requirements

- Windows 10 or later
- A default web browser and internet connection for Cloudflare browser sign-in

## Installation

1. Download the latest `WranglerTray-vX.X.X-win-x64.zip` from [Releases](https://github.com/asklar/wrangler-tray/releases)
2. Extract the zip to a folder you can write to (e.g. `%LOCALAPPDATA%\Programs\WranglerTray`)
3. Run `WranglerTray.exe`

The release bundles the .NET runtime. Neither authentication method needs Node.js,
npm, or a separately installed Wrangler CLI.

## App Updates

Wrangler Tray checks the latest published GitHub release at startup and every six
hours, even when you are signed out, and shows a tray notification when an update
is available. Choose **Check for updates** from the tray
menu or Settings to check immediately. Settings shows the installed version,
available update, and any check or download error.

Choose **Install and restart** and confirm to download and install an update.
The app never installs or restarts without confirmation. Updates use the
self-contained Windows x64 release; no GitHub account or extra tools are needed.
Drafts, prereleases, and older versions are not installed.

Downloads are checked against the release asset's SHA-256 checksum before any
installed files change. The installer waits for the app to exit, backs up the
installation, replaces its files, and restarts it. The backup is discarded only
after the new app confirms startup. If replacement or startup fails, or startup
is not confirmed within 30 seconds, the installer stops the new app, attempts to
restore and restart the previous version, and reports the error. Failed updates
retain their backup for recovery. Settings and credentials remain in your
existing per-user data folder. Installation requires
a writable app folder; protected locations such as Program Files should be
updated manually or moved to a per-user folder. Updates require Windows
PowerShell to be permitted by your device's policy.

## Getting Started

1. **Run `WranglerTray.exe`** — the app starts in the system tray

2. **Left-click the tray icon** → **Sign in with Cloudflare** to open your browser
   and approve read-only access. The sign-in action is available directly in the
   deployment window whenever you are signed out. After successful browser
   sign-in from the deployment window or Settings, the deployment flyout reopens
   once. Background credential renewal does not reopen it.

3. Alternatively, open **Settings** and paste a Cloudflare API token with read
   permissions for Workers and Pages.

4. **Left-click the tray icon** to see your recent deployments.

## API Token Permissions

If using an API token, create one at [dash.cloudflare.com/profile/api-tokens](https://dash.cloudflare.com/profile/api-tokens) with:
- `Account` → `Workers Scripts` → `Read`
- `Account` → `Cloudflare Pages` → `Read`

## Authentication Lifecycle

Cloudflare sign-in uses the app's own public OAuth client, Authorization Code with
PKCE (S256), and the system browser. There is no embedded client secret, CLI
process, or hosted callback service. The registered callback is exactly
`http://127.0.0.1:42817/oauth/callback`. The app exclusively binds the IPv4 loopback
port before opening the browser; if the port is occupied or blocked, Settings
shows an error without starting login. It does not choose an unregistered port.
The listener is closed on completion, cancellation, closing the sign-in window, or a
five-minute timeout. Callback path, host, state, duplicate parameters, and any
returned issuer are validated before exchanging an authorization code.

OAuth credentials are encrypted with Windows DPAPI for the current user in
`%APPDATA%\WranglerTray\oauth.dat`; API tokens retain the compatible encrypted
`cred.dat` store. OAuth token updates are written atomically, including rotated
refresh tokens. Existing Wrangler-issued credentials are not reused: they belong
to a different OAuth client. Users previously signed in through Wrangler must
sign in once using the native Cloudflare button; the app does not read or change
their shared Wrangler credentials.

Concurrent requests share renewal work. Each renewal has a 30-second timeout;
temporary failures retry after 1, 2, 4, 8, then at most every 15 minutes instead
of contacting the token endpoint on every deployment poll. A longer server
`Retry-After` is honored. Network failures are reported without treating them as
a logout. Valid tokens, including those near expiry, do not trigger renewal.
Renewal happens on actual expiry or HTTP 401, never by opening a browser.

Deleted or cleared credentials, an expired token without a refresh token, an
explicit OAuth login-required error (including `invalid_grant`), or a token
still rejected after renewal require signing in again in Settings.
Logout clears local credentials immediately and attempts to revoke the OAuth
refresh token. If revocation cannot reach Cloudflare, Settings says so and directs
the user to Connected Applications. A late login or renewal cannot restore a
signed-out session or overwrite a newer session.
API-token submissions are verified before credentials are saved or the app reports
being signed in. Failed or cancelled verification leaves the token entry available
for retry; closing Settings cancels pending verification.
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

```powershell
dotnet run --project .\WranglerTray\WranglerTray.csproj
dotnet publish .\WranglerTray\WranglerTray.csproj -c Release -r win-x64 --self-contained true /p:PublishSingleFile=true /p:IncludeNativeLibrariesForSelfExtract=true -o .\publish
```

## Offline Integration Tests

Run the test suite from the repository root on Windows:

```powershell
dotnet test .\WranglerTray.Tests\WranglerTray.Tests.csproj
```

Update tests use simulated GitHub responses and archives to cover version
ordering, confirmation, download integrity, and unsafe archives. Installer tests
run the embedded Windows PowerShell script against temporary app folders and
real small test executables to exercise confirmed startup, crashes, hung startup,
launch failures, and rollback without restarting your installed app. Waiting for
the original app to exit and displaying error dialogs are replaced by fakes.

`WranglerTray.Tests\Mocks\AppTestHarness.cs` composes the real authentication,
API client, deployment monitor, and notification services with two reusable fakes:

- **MockCloudflareOAuth** replaces the browser callback and intercepts OAuth HTTP
  requests without a network fallback. The real OAuth client generates PKCE,
  exchanges authorization codes, parses token responses, and refreshes/revokes
  tokens. The mock checks the verifier against its issued code, records requests,
  controls failures/delays, and isolates the real DPAPI stores in a temporary directory.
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

Configure accepted HTTP tokens separately from the app's OAuth credentials to
test server-side rejection and rotation. `OnAuthorize`/`OnRefresh` control custom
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

The callback tests additionally exercise actual loopback sockets: occupied ports,
unrelated requests, successful callbacks, cancellation, and listener cleanup.
The Settings tests use the same STA dispatcher to verify visible sign-in errors
and cancellation without writing normal user settings or opening a browser.

These are integration tests, not full WPF UI automation or an emulator
of all Cloudflare behavior. They do not exercise real browser OAuth or establish
that the fixtures match future API changes.
Successful scopes update even when another project fails. Failed scopes keep their
last-good rows, and the error remains visible until a poll completes without
errors. Changing accounts or authentication sessions discards the old monitoring
baseline; the new account's first load is quiet. A successful empty first load
still establishes a baseline, so later deployments can notify normally.
At the start of a session, the saved account preference is checked against the
complete, paginated list of accessible accounts. If that preference belongs to a
previous identity, monitoring uses an accessible account without requiring Settings.
An explicit account switch that is no longer accessible reports an error instead
of silently monitoring a different account. Account resolution is cached until the
session or selection changes, rather than repeated on every poll.

## Manual App Smoke Test

The offline suite verifies service and view-model behavior. Use this checklist
for the real browser flow, Cloudflare account permissions, WPF/tray UI,
settings persistence, and Windows toast delivery. The candidate uses your normal
per-user settings and credentials; use non-production Workers/Pages projects for
test deployments.

1. **Start only the candidate.** Exit the installed app using its tray **Exit**
   command, not just by closing Settings. From the candidate checkout run
   `dotnet run --project .\WranglerTray\WranglerTray.csproj --configuration Release`.
   Confirm one tray icon appears; the single-instance guard must not leave the
   installed app running instead of the candidate.
2. **Check real authentication.** Open Settings and confirm the restored identity
   and account list. To exercise browser OAuth, explicitly log out, open the
   deployment window, and choose **Sign in with Cloudflare** without navigating
   back to Settings; expect the browser only after that action. Test
   cancel and deny as well as a successful login. Confirm sign-in works with no
   Node.js/npm/Wrangler on PATH. If API-token login is part of your usage, also
   test a token with the read permissions above. A private OAuth client can only
   be authorized by members of its owning Cloudflare account; public distribution
   needs a verified publisher domain and public client visibility.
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

This builds a self-contained Windows x64 release, zips it, and publishes it as a GitHub Release.

## License

MIT
