using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tomlyn;
using Tomlyn.Model;
using WranglerTray.Models;

namespace WranglerTray.Services;

public class CloudflareAuthService
{
    private string? _cachedToken;
    private AuthMode _authMode = AuthMode.None;
    private readonly string[] _configPaths;
    private readonly Func<Task<WranglerRefreshResult>> _refreshWrangler;
    private readonly Func<Task<bool>> _loginWrangler;
    private readonly TimeProvider _clock;
    private readonly string _credentialFilePath;

    private static readonly string CredentialTarget = "WranglerTray_ApiToken";
    private static readonly string[] WranglerConfigPaths =
    [
        // Modern wrangler (v3+): %APPDATA%\xdg.config\.wrangler\config\default.toml
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "xdg.config", ".wrangler", "config", "default.toml"),
        // Legacy: ~/.wrangler/config/default.toml
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".wrangler", "config", "default.toml"),
    ];

    public CloudflareAuthService()
        : this(WranglerConfigPaths,
            () => Task.FromResult(TryRefreshWranglerToken() ? WranglerRefreshResult.Success : WranglerRefreshResult.Failed),
            TimeProvider.System, () => RunWranglerLoginAsync(WranglerConfigPaths), CredFilePath)
    {
    }

    internal CloudflareAuthService(
        string[] configPaths,
        Func<Task<WranglerRefreshResult>> refreshWrangler,
        TimeProvider clock,
        Func<Task<bool>> loginWrangler,
        string credentialFilePath)
    {
        _configPaths = configPaths;
        _refreshWrangler = refreshWrangler;
        _clock = clock;
        _loginWrangler = loginWrangler;
        _credentialFilePath = credentialFilePath;
    }

    public AuthMode AuthMode => _authMode;
    public bool IsAuthenticated => _authMode != AuthMode.None && _cachedToken != null;

    public event EventHandler? AuthStateChanged;

    /// <summary>
    /// Try to restore auth from persisted state (wrangler config or credential manager).
    /// </summary>
    public void TryRestoreAuth(AppSettings settings)
    {
        _authMode = settings.AuthMode;
        switch (_authMode)
        {
            case AuthMode.WranglerLogin:
                _cachedToken = ReadWranglerToken();
                break;
            case AuthMode.ApiToken:
                _cachedToken = ReadCredentialManager();
                break;
        }

        // Auto-detect an existing wrangler login if no saved auth. Only trust it
        // when a refresh token is present, so the access token can be renewed later.
        if (_cachedToken == null && _authMode != AuthMode.ApiToken)
        {
            var (_, _, hasRefresh) = ReadWranglerConfigRaw();
            if (hasRefresh)
            {
                _cachedToken = ReadWranglerToken();
                if (_cachedToken != null)
                {
                    _authMode = AuthMode.WranglerLogin;
                    settings.AuthMode = AuthMode.WranglerLogin;
                }
            }
        }

        if (_cachedToken == null)
            _authMode = AuthMode.None;
    }

    /// <summary>
    /// Create a ProcessStartInfo that runs a command through cmd.exe,
    /// which is required on Windows for .cmd/.bat scripts like wrangler and npm.
    /// </summary>
    private static ProcessStartInfo CmdPsi(string command, string args, bool redirect = true)
    {
        return new ProcessStartInfo("cmd.exe", $"/c {command} {args}")
        {
            RedirectStandardOutput = redirect,
            RedirectStandardError = redirect,
            UseShellExecute = !redirect,
            CreateNoWindow = true
        };
    }

    /// <summary>
    /// Detect if wrangler CLI is available on PATH.
    /// </summary>
    public static bool IsWranglerAvailable()
    {
        try
        {
            using var proc = Process.Start(CmdPsi("wrangler", "--version"));
            proc?.WaitForExit(10000);
            return proc?.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Detect if npm is available on PATH.
    /// </summary>
    public static bool IsNpmAvailable()
    {
        try
        {
            using var proc = Process.Start(CmdPsi("npm", "--version"));
            proc?.WaitForExit(10000);
            return proc?.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Get the installed wrangler version string, or null if not available.
    /// </summary>
    public static string? GetWranglerVersion()
    {
        try
        {
            using var proc = Process.Start(CmdPsi("wrangler", "--version"));
            if (proc == null) return null;
            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(10000);
            return proc.ExitCode == 0 ? output.Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Install wrangler globally via npm. Returns true on success.
    /// </summary>
    public static async Task<(bool Success, string Output)> InstallWranglerAsync()
    {
        try
        {
            using var proc = Process.Start(CmdPsi("npm", "install -g wrangler"));
            if (proc == null) return (false, "Failed to start npm process.");

            var stdout = await proc.StandardOutput.ReadToEndAsync();
            var stderr = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();

            var output = string.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
            return (proc.ExitCode == 0, output.Trim());
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// Returns a status summary of wrangler/npm availability.
    /// </summary>
    public static WranglerEnvironmentStatus CheckEnvironment()
    {
        var status = new WranglerEnvironmentStatus
        {
            IsWranglerInstalled = IsWranglerAvailable(),
            IsNpmInstalled = IsNpmAvailable()
        };
        if (status.IsWranglerInstalled)
            status.WranglerVersion = GetWranglerVersion();
        return status;
    }

    /// <summary>
    /// Launch `wrangler login` and wait for user to complete the flow.
    /// Polls for the config file to appear rather than waiting for the
    /// process to exit, since cmd.exe /c can hang after wrangler finishes.
    /// </summary>
    public async Task<bool> LoginWithWranglerAsync()
    {
        try
        {
            if (!await _loginWrangler()) return false;

            var token = ReadWranglerToken();
            if (token == null) return false;

            _cachedToken = token;
            _authMode = AuthMode.WranglerLogin;
            AuthStateChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> RunWranglerLoginAsync(string[] configPaths)
    {
        var psi = CmdPsi("wrangler", "login", redirect: false);
        psi.UseShellExecute = true;
        psi.CreateNoWindow = false;
        using var proc = Process.Start(psi);
        if (proc == null) return false;

        // Record the config timestamps before login so we can detect changes
        var lastWrites = configPaths.ToDictionary(
            p => p,
            p => File.Exists(p) ? File.GetLastWriteTimeUtc(p) : DateTime.MinValue);

        // Poll for any config file to be written/updated (up to 5 minutes)
        var timeout = TimeSpan.FromMinutes(5);
        var start = DateTime.UtcNow;
        while (DateTime.UtcNow - start < timeout)
        {
            await Task.Delay(1000);

            if (proc.HasExited)
                break;

            if (lastWrites.Any(kv => File.Exists(kv.Key) &&
                File.GetLastWriteTimeUtc(kv.Key) > kv.Value))
                break;
        }

        // Give wrangler a moment to finish writing, then kill if still running
        if (!proc.HasExited)
        {
            await Task.Delay(2000);
            if (!proc.HasExited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
        }
        return true;
    }

    /// <summary>
    /// Set an API token from the settings UI.
    /// </summary>
    public void SetApiToken(string token)
    {
        WriteCredentialManager(token);
        _cachedToken = token;
        _authMode = AuthMode.ApiToken;
        AuthStateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Get the current access token for API calls.
    /// </summary>
    public string? GetAccessToken()
    {
        return _cachedToken;
    }

    /// <summary>
    /// Refresh the cached token from disk if using wrangler login.
    /// Call this once before a batch of API calls, not on every request.
    /// </summary>
    public void RefreshTokenIfNeeded()
    {
        if (_authMode == AuthMode.WranglerLogin)
        {
            var fresh = ReadWranglerToken();
            if (fresh != null) _cachedToken = fresh;
        }
    }

    /// <summary>
    /// Force a wrangler token refresh (used when an API call returns 401).
    /// Runs `wrangler whoami`, which makes wrangler renew its OAuth token using
    /// the stored refresh token, then reloads the token from disk. Returns true
    /// only if a currently-valid token is now cached.
    /// </summary>
    public async Task<bool> ForceRefreshTokenAsync()
    {
        if (_authMode != AuthMode.WranglerLogin) return false;

        await Task.Run(() => RefreshWranglerToken());

        var (fresh, expiry, _) = ReadWranglerConfigRaw();
        if (fresh != null && (expiry == null || expiry > _clock.GetUtcNow().UtcDateTime))
        {
            _cachedToken = fresh;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Mark the session as unauthenticated (e.g. a 401 that couldn't be refreshed)
    /// without deleting stored credentials, and notify listeners so the UI can
    /// prompt the user to log in again.
    /// </summary>
    public void MarkAuthLost()
    {
        if (_authMode == AuthMode.None && _cachedToken == null) return;
        _cachedToken = null;
        _authMode = AuthMode.None;
        AuthStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Logout()
    {
        if (_authMode == AuthMode.ApiToken)
            DeleteCredentialManager();

        _cachedToken = null;
        _authMode = AuthMode.None;
        AuthStateChanged?.Invoke(this, EventArgs.Empty);
    }

    #region Wrangler Token Reading

    private string? FindWranglerConfigPath()
    {
        return _configPaths.FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// Read the wrangler OAuth config from disk without side effects.
    /// </summary>
    private (string? Token, DateTime? Expiry, bool HasRefreshToken) ReadWranglerConfigRaw()
    {
        try
        {
            var configPath = FindWranglerConfigPath();
            if (configPath == null) return (null, null, false);

            var model = Toml.ToModel(File.ReadAllText(configPath));

            string? token = model.TryGetValue("oauth_token", out var t) ? t?.ToString() : null;

            DateTime? expiry = null;
            if (model.TryGetValue("expiration_time", out var e) &&
                DateTime.TryParse(e?.ToString(), null,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var exp))
                expiry = exp;

            bool hasRefresh = model.TryGetValue("refresh_token", out var r) &&
                !string.IsNullOrWhiteSpace(r?.ToString());

            return (token, expiry, hasRefresh);
        }
        catch
        {
            return (null, null, false);
        }
    }

    /// <summary>
    /// Read the wrangler OAuth token, refreshing via the wrangler CLI if it is
    /// expired (or about to expire). If refresh fails, the current (possibly
    /// expired) token is still returned so the caller stays "logged in" and can
    /// recover via an on-demand refresh when an API call returns 401.
    /// </summary>
    private string? ReadWranglerToken()
    {
        var (token, expiry, _) = ReadWranglerConfigRaw();
        if (token == null) return null;

        // Refresh proactively if within a minute of expiry.
        if (expiry.HasValue && expiry.Value <= _clock.GetUtcNow().UtcDateTime.AddMinutes(1))
        {
            if (RefreshWranglerToken())
            {
                var (fresh, _, _) = ReadWranglerConfigRaw();
                if (fresh != null) return fresh;
            }
        }

        return token;
    }

    private bool RefreshWranglerToken()
        => _refreshWrangler().GetAwaiter().GetResult() == WranglerRefreshResult.Success;

    /// <summary>
    /// Run a trivial wrangler command to force token refresh.
    /// Wrangler auto-refreshes its OAuth token when it detects expiry.
    /// </summary>
    private static bool TryRefreshWranglerToken()
    {
        try
        {
            using var proc = Process.Start(CmdPsi("wrangler", "whoami"));
            if (proc == null) return false;
            proc.StandardOutput.ReadToEnd();
            proc.StandardError.ReadToEnd();
            proc.WaitForExit(30000);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    #endregion

    #region Windows Credential Manager (DPAPI)

    private static readonly string CredFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "WranglerTray", "cred.dat");

    private void WriteCredentialManager(string token)
    {
        var dir = Path.GetDirectoryName(_credentialFilePath)!;
        Directory.CreateDirectory(dir);

        var encrypted = ProtectedData.Protect(
            Encoding.UTF8.GetBytes(token),
            Encoding.UTF8.GetBytes(CredentialTarget),
            DataProtectionScope.CurrentUser);

        File.WriteAllBytes(_credentialFilePath, encrypted);
    }

    private string? ReadCredentialManager()
    {
        try
        {
            if (!File.Exists(_credentialFilePath)) return null;

            var encrypted = File.ReadAllBytes(_credentialFilePath);
            var decrypted = ProtectedData.Unprotect(
                encrypted,
                Encoding.UTF8.GetBytes(CredentialTarget),
                DataProtectionScope.CurrentUser);

            return Encoding.UTF8.GetString(decrypted);
        }
        catch
        {
            return null;
        }
    }

    private void DeleteCredentialManager()
    {
        try { File.Delete(_credentialFilePath); } catch { }
    }

    #endregion
}

internal enum WranglerRefreshResult { Success, Failed, LoginRequired }

public class WranglerEnvironmentStatus
{
    public bool IsWranglerInstalled { get; set; }
    public bool IsNpmInstalled { get; set; }
    public string? WranglerVersion { get; set; }

    public bool CanInstallWrangler => !IsWranglerInstalled && IsNpmInstalled;
    public bool NeedsNodeJs => !IsWranglerInstalled && !IsNpmInstalled;
}
