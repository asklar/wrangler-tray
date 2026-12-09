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

`MonitoringRegressionTests` also exercises the real deployment-list view model
on a test-only STA dispatcher. Its injected settings-save callback rejects writes;
the tests never construct `WranglerTray.App` or show windows. Paused HTTP responses
make logout, Stop, and account-switch races reproducible without sleeps.

The monitoring regressions assert desired behavior and intentionally expose
failures in the current product. Run them separately from the existing controls:

```powershell
dotnet test .\WranglerTray.Tests\WranglerTray.Tests.csproj --filter "Category!=MonitoringRegression"
dotnet test .\WranglerTray.Tests\WranglerTray.Tests.csproj --filter "Category=MonitoringRegression"
```

These are integration tests, not WPF UI automation or an emulator
of all Cloudflare behavior. They do not execute the real CLI process runner,
exercise browser OAuth, or establish that the fixtures match future API changes.
The existing monitoring issues identified in the codebase review remain separate
work; adding this harness does not fix them.

## Releasing

Push a version tag to trigger the GitHub Actions release pipeline:

```bash
git tag v1.0.0
git push origin v1.0.0
```

This builds a native AOT binary, zips it, and publishes it as a GitHub Release.

## License

MIT
