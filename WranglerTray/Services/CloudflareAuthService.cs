using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Tomlyn;
using WranglerTray.Models;

namespace WranglerTray.Services;

public class CloudflareAuthService
{
    private string? _cachedToken;
    private AuthMode _authMode = AuthMode.None;
    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly string[] _configPaths;
    private readonly Func<Task<WranglerRefreshResult>> _refreshWrangler;
    private readonly Func<Task<bool>> _loginWrangler;
    private readonly string _credentialFilePath;
    private readonly TimeProvider _clock;
    private int _authRevision;
    private int _refreshRevision = -1;
    private int _refreshFailures;
    private DateTimeOffset _nextRefreshAttempt;
    private string? _lastRejectedTokenRefreshed;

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
        : this(WranglerConfigPaths, TryRefreshWranglerTokenAsync, TimeProvider.System,
            () => RunWranglerLoginAsync(WranglerConfigPaths), CredFilePath)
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

    public AuthMode AuthMode { get { lock (_stateLock) return _authMode; } }
    public bool IsAuthenticated { get { lock (_stateLock) return _authMode != AuthMode.None; } }

    public event EventHandler? AuthStateChanged;

    /// <summary>
    /// Try to restore auth from persisted state (wrangler config or credential manager).
    /// </summary>
    public void TryRestoreAuth(AppSettings settings)
    {
        try
        {
            RestoreAuth(settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            App.LogError("RestoreAuth", ex);
            SetAuthState(AuthMode.None, null);
        }
    }

    private void RestoreAuth(AppSettings settings)
    {
        var mode = settings.AuthMode;
        string? token = null;
        switch (mode)
        {
            case AuthMode.WranglerLogin:
                var config = ReadWranglerConfigRaw();
                token = config.Token;
                if (token == null && !config.HasRefreshToken)
                    mode = AuthMode.None;
                break;
            case AuthMode.ApiToken:
                token = ReadCredentialManager();
                if (token == null)
                    mode = AuthMode.None;
                break;
            default:
                mode = AuthMode.None;
                break;
        }

        // Auto-detect an existing wrangler login if no saved auth. Only trust it
        // when a refresh token is present, so the access token can be renewed later.
        if (mode == AuthMode.None && settings.AuthMode != AuthMode.ApiToken)
        {
            var config = ReadWranglerConfigRaw();
            if (config.HasRefreshToken)
            {
                token = config.Token;
                mode = AuthMode.WranglerLogin;
                settings.AuthMode = mode;
            }
        }

        lock (_stateLock)
        {
            _cachedToken = token;
            _authMode = mode;
            _authRevision++;
        }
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

            var (token, expiry, _) = ReadWranglerConfigRaw();
            if (token == null || expiry <= _clock.GetUtcNow()) return false;

            SetAuthState(AuthMode.WranglerLogin, token);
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
        var lastWrites = configPaths.ToDictionary(
            p => p,
            p => File.Exists(p) ? File.GetLastWriteTimeUtc(p) : DateTime.MinValue);

        var psi = CmdPsi("wrangler", "login", redirect: false);
        psi.UseShellExecute = true;
        psi.CreateNoWindow = false;
        using var proc = Process.Start(psi);
        if (proc == null) return false;

        // Poll for any config file to be written/updated (up to 5 minutes).
        var timeout = TimeSpan.FromMinutes(5);
        var start = DateTime.UtcNow;
        while (DateTime.UtcNow - start < timeout)
        {
            await Task.Delay(1000);
            if (proc.HasExited ||
                lastWrites.Any(kv => File.Exists(kv.Key) && File.GetLastWriteTimeUtc(kv.Key) > kv.Value))
                break;
        }

        // cmd.exe can remain running after Wrangler has written its credentials.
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
        SetAuthState(AuthMode.ApiToken, token);
        AuthStateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Read shared Wrangler credentials before each request. Only invoke the CLI
    /// after actual expiry or a rejected token, never merely to check login state.
    /// </summary>
    public async Task<string?> GetAccessTokenAsync(string? rejectedToken = null)
    {
        await _refreshGate.WaitAsync();
        try
        {
            int revision;
            string? cachedToken;
            lock (_stateLock)
            {
                if (_authMode != AuthMode.WranglerLogin)
                    return _cachedToken;
                revision = _authRevision;
                cachedToken = _cachedToken;
            }

            var config = ReadWranglerConfigRaw();
            if (_refreshRevision != revision || config.Token != cachedToken)
            {
                _refreshRevision = revision;
                _refreshFailures = 0;
                _nextRefreshAttempt = DateTimeOffset.MinValue;
                _lastRejectedTokenRefreshed = null;
            }

            if (!TryCacheToken(revision, config.Token))
                return null;

            bool rejected = rejectedToken != null && rejectedToken == config.Token;
            if (IsTokenValid(config) && (!rejected || rejectedToken == _lastRejectedTokenRefreshed))
                return config.Token;

            if (!config.HasRefreshToken)
            {
                MarkAuthLost(revision);
                return null;
            }

            if (_clock.GetUtcNow() < _nextRefreshAttempt)
                throw new InvalidOperationException(
                    $"Cloudflare token renewal is temporarily unavailable. Retrying after {_nextRefreshAttempt:u}.");

            _refreshFailures++;
            var retryDelay = TimeSpan.FromMinutes(
                Math.Min(15, Math.Pow(2, Math.Min(_refreshFailures - 1, 4))));
            _nextRefreshAttempt = _clock.GetUtcNow() + retryDelay;
            var result = await _refreshWrangler();
            var fresh = ReadWranglerConfigRaw();
            if (!TryCacheToken(revision, fresh.Token))
                return null;

            if (IsTokenValid(fresh) && (result == WranglerRefreshResult.Success || fresh.Token != config.Token))
            {
                _refreshFailures = 0;
                _nextRefreshAttempt = DateTimeOffset.MinValue;
                _lastRejectedTokenRefreshed = rejectedToken;
                return fresh.Token;
            }

            if (result == WranglerRefreshResult.LoginRequired || !fresh.HasRefreshToken)
            {
                MarkAuthLost(revision);
                return null;
            }

            _nextRefreshAttempt = _clock.GetUtcNow() + retryDelay;
            throw new InvalidOperationException(
                $"Cloudflare token renewal failed. Check your connection and Wrangler installation. Retrying after {_nextRefreshAttempt:u}.");
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private bool IsTokenValid((string? Token, DateTimeOffset? Expiry, bool HasRefreshToken) config)
        => config.Token != null && (config.Expiry == null || config.Expiry > _clock.GetUtcNow());

    private bool TryCacheToken(int revision, string? token)
    {
        lock (_stateLock)
        {
            if (_authRevision != revision) return false;
            _cachedToken = token;
            return true;
        }
    }

    private void SetAuthState(AuthMode mode, string? token)
    {
        lock (_stateLock)
        {
            _cachedToken = token;
            _authMode = mode;
            _authRevision++;
        }
    }

    /// <summary>
    /// Mark the session as unauthenticated (e.g. a 401 that couldn't be refreshed)
    /// without deleting stored credentials, and notify listeners so the UI can
    /// prompt the user to log in again.
    /// </summary>
    public void MarkAuthLost(string rejectedToken)
    {
        lock (_stateLock)
        {
            if (_cachedToken != rejectedToken || _authMode == AuthMode.None) return;
            _cachedToken = null;
            _authMode = AuthMode.None;
            _authRevision++;
        }
        AuthStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void MarkAuthLost(int revision)
    {
        lock (_stateLock)
        {
            if (_authRevision != revision || _authMode == AuthMode.None) return;
            _cachedToken = null;
            _authMode = AuthMode.None;
            _authRevision++;
        }
        AuthStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Logout()
    {
        if (AuthMode == AuthMode.ApiToken)
            DeleteCredentialManager();

        SetAuthState(AuthMode.None, null);
        AuthStateChanged?.Invoke(this, EventArgs.Empty);
    }

    #region Wrangler Token Reading

    /// <summary>
    /// Read the wrangler OAuth config from disk without side effects.
    /// </summary>
    private (string? Token, DateTimeOffset? Expiry, bool HasRefreshToken) ReadWranglerConfigRaw()
    {
        try
        {
            var configPath = _configPaths.FirstOrDefault(File.Exists);
            if (configPath == null) return (null, null, false);

            var document = Toml.Parse(File.ReadAllText(configPath));
            if (document.HasErrors)
                throw new InvalidDataException("Wrangler's credential file contains invalid TOML.");
            var model = Toml.ToModel(document);

            string? token = model.TryGetValue("oauth_token", out var t) ? t?.ToString() : null;

            DateTimeOffset? expiry = null;
            if (model.TryGetValue("expiration_time", out var e) &&
                DateTimeOffset.TryParse(e?.ToString(), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var exp))
                expiry = exp;
            else if (model.ContainsKey("expiration_time"))
                throw new InvalidDataException("Wrangler's token expiration_time is invalid.");

            bool hasRefresh = model.TryGetValue("refresh_token", out var r) &&
                !string.IsNullOrWhiteSpace(r?.ToString());

            return (string.IsNullOrWhiteSpace(token) ? null : token, expiry, hasRefresh);
        }
        catch (FileNotFoundException)
        {
            return (null, null, false);
        }
        catch (DirectoryNotFoundException)
        {
            return (null, null, false);
        }
    }

    /// <summary>
    /// Run a trivial wrangler command to force token refresh.
    /// Wrangler auto-refreshes its OAuth token when it detects expiry.
    /// </summary>
    private static async Task<WranglerRefreshResult> TryRefreshWranglerTokenAsync()
    {
        try
        {
            var psi = CmdPsi("wrangler", "whoami");
            psi.Environment["CI"] = "true";
            psi.Environment["WRANGLER_SEND_METRICS"] = "false";
            using var proc = Process.Start(psi);
            if (proc == null) return WranglerRefreshResult.Failed;

            // Drain both streams concurrently so a full pipe cannot hang renewal.
            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                await proc.WaitForExitAsync(timeout.Token);
                await Task.WhenAll(stdout, stderr).WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
                return WranglerRefreshResult.Failed;
            }

            // Do not retain or log CLI output: it may contain credential details.
            return ClassifyRefreshResult(proc.ExitCode, stdout.Result, stderr.Result);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return WranglerRefreshResult.Failed;
        }
    }

    internal static WranglerRefreshResult ClassifyRefreshResult(int exitCode, string stdout, string stderr)
    {
        // whoami can report a logged-out session with exit code zero.
        string[] loginRequiredMessages =
        [
            "invalid_grant",
            "You are not authenticated. Please run `wrangler login`.",
            "Your auth token has expired and could not be refreshed, and the environment is non-interactive."
        ];
        if (loginRequiredMessages.Any(message =>
            stdout.Contains(message, StringComparison.OrdinalIgnoreCase) ||
            stderr.Contains(message, StringComparison.OrdinalIgnoreCase)))
            return WranglerRefreshResult.LoginRequired;

        return exitCode == 0 ? WranglerRefreshResult.Success : WranglerRefreshResult.Failed;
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
