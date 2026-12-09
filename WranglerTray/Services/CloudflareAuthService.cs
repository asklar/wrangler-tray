using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WranglerTray.Models;

namespace WranglerTray.Services;

public class CloudflareAuthService
{
    private readonly object _stateLock = new();
    private readonly CloudflareOAuthClient _oauth;
    private readonly TimeProvider _clock;
    private readonly ProtectedCredentialStore _apiStore;
    private readonly ProtectedCredentialStore _oauthStore;
    private SemaphoreSlim _refreshGate = new(1, 1);
    private AuthMode _authMode;
    private string? _cachedToken;
    private OAuthTokens? _tokens;
    private int _authRevision;
    private int _refreshFailures;
    private DateTimeOffset _nextRefreshAttempt;
    private string? _lastRejectedTokenRefreshed;

    public CloudflareAuthService() : this(new CloudflareOAuthClient(), TimeProvider.System,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WranglerTray", "cred.dat"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WranglerTray", "oauth.dat"))
    {
    }

    internal CloudflareAuthService(CloudflareOAuthClient oauth, TimeProvider clock,
        string credentialFilePath, string oauthFilePath)
    {
        _oauth = oauth;
        _clock = clock;
        _apiStore = new(credentialFilePath, "WranglerTray_ApiToken");
        _oauthStore = new(oauthFilePath, "WranglerTray_OAuth");
    }

    public AuthMode AuthMode { get { lock (_stateLock) return _authMode; } }
    public bool IsAuthenticated => AuthMode != AuthMode.None;
    internal int SessionRevision { get { lock (_stateLock) return _authRevision; } }
    public event EventHandler? AuthStateChanged;

    public void TryRestoreAuth(AppSettings settings)
    {
        try
        {
            lock (_stateLock)
            {
                var tokens = settings.AuthMode == AuthMode.CloudflareOAuth ? ReadOAuthTokens() : null;
                string? apiToken = settings.AuthMode == AuthMode.ApiToken ? _apiStore.Read() : null;
                SetState(tokens != null ? AuthMode.CloudflareOAuth :
                    apiToken != null ? AuthMode.ApiToken : AuthMode.None, tokens?.AccessToken ?? apiToken, tokens);
                // Wrangler-issued credentials belong to a different OAuth client and cannot be migrated.
                settings.AuthMode = _authMode;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            App.LogError("RestoreAuth", ex);
            lock (_stateLock) SetState(AuthMode.None, null);
            settings.AuthMode = AuthMode.None;
        }
    }

    public async Task<bool> LoginAsync(CancellationToken cancellationToken = default)
    {
        int revision = SessionRevision;
        var tokens = await _oauth.LoginAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(tokens.RefreshToken))
            throw new OAuthRequestException("Cloudflare did not grant renewable access. Enable the Refresh Token grant and offline_access scope.");
        lock (_stateLock)
        {
            if (_authRevision != revision) return false;
            _oauthStore.Write(JsonSerializer.Serialize(tokens));
            _apiStore.Delete();
            SetState(AuthMode.CloudflareOAuth, tokens.AccessToken, tokens);
        }
        AuthStateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void SetApiToken(string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        lock (_stateLock)
        {
            _apiStore.Write(token);
            _oauthStore.Delete();
            SetState(AuthMode.ApiToken, token);
        }
        AuthStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<string?> GetAccessTokenAsync(string? rejectedToken = null)
    {
        int revision;
        SemaphoreSlim gate;
        lock (_stateLock)
        {
            if (_authMode != AuthMode.CloudflareOAuth) return _cachedToken;
            revision = _authRevision;
            gate = _refreshGate;
        }
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            OAuthTokens? cached;
            lock (_stateLock)
            {
                if (_authRevision != revision) return null;
                cached = _tokens;
            }
            var tokens = ReadOAuthTokens();
            if (tokens == null)
            {
                MarkAuthLost(revision);
                return null;
            }
            lock (_stateLock)
            {
                if (_authRevision != revision) return null;
                if (tokens != cached) ResetRefreshState();
                _tokens = tokens;
                _cachedToken = tokens.AccessToken;
            }
            TimeSpan delay;
            lock (_stateLock)
            {
                if (_authRevision != revision) return null;
                bool rejected = rejectedToken != null && rejectedToken == tokens.AccessToken;
                if (IsValid(tokens) && (!rejected || rejectedToken == _lastRejectedTokenRefreshed))
                    return tokens.AccessToken;
                if (_clock.GetUtcNow() < _nextRefreshAttempt)
                    throw new InvalidOperationException($"Cloudflare token renewal is temporarily unavailable. Retry after {_nextRefreshAttempt.ToLocalTime():T}.");
                delay = TimeSpan.FromMinutes(Math.Min(15, Math.Pow(2, Math.Min(_refreshFailures++, 4))));
                _nextRefreshAttempt = _clock.GetUtcNow() + delay;
            }
            if (string.IsNullOrWhiteSpace(tokens.RefreshToken))
            {
                MarkAuthLost(revision);
                return null;
            }
            try
            {
                var fresh = await _oauth.RefreshAsync(tokens.RefreshToken, CancellationToken.None).ConfigureAwait(false);
                lock (_stateLock)
                {
                    if (_authRevision != revision) return null;
                    if (!IsValid(fresh))
                        throw new OAuthRequestException("Cloudflare did not return a usable renewed token.");
                    _oauthStore.Write(JsonSerializer.Serialize(fresh));
                    _tokens = fresh;
                    _cachedToken = fresh.AccessToken;
                    ResetRefreshState();
                    _lastRejectedTokenRefreshed = rejectedToken;
                }
                return fresh.AccessToken;
            }
            catch (OAuthLoginRequiredException)
            {
                MarkAuthLost(revision);
                return null;
            }
            catch (Exception ex) when (ex is OAuthRequestException or HttpRequestException or OperationCanceledException)
            {
                lock (_stateLock)
                {
                    if (_authRevision != revision) return null;
                    if (ex is OAuthRequestException { RetryAfter: { } retryAfter } && retryAfter > delay)
                        delay = retryAfter;
                    _nextRefreshAttempt = _clock.GetUtcNow() + delay;
                }
                string detail = ex is OAuthRequestException ? ex.Message : "Check your internet connection and try again.";
                throw new InvalidOperationException($"Cloudflare token renewal failed. {detail} Retry after {_nextRefreshAttempt.ToLocalTime():T}.");
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public void MarkAuthLost(string rejectedToken)
    {
        int revision;
        lock (_stateLock)
        {
            if (_cachedToken != rejectedToken || _authMode == AuthMode.None) return;
            revision = _authRevision;
        }
        MarkAuthLost(revision);
    }

    private void MarkAuthLost(int revision) => ClearSession(revision);

    private void ClearSession(int? expectedRevision = null)
    {
        bool changed = false;
        try
        {
            lock (_stateLock)
            {
                if (expectedRevision.HasValue &&
                    (_authRevision != expectedRevision || _authMode == AuthMode.None)) return;
                SetState(AuthMode.None, null);
                changed = true;
                _apiStore.Delete();
                _oauthStore.Delete();
            }
        }
        finally
        {
            if (changed)
                AuthStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Logout() => ClearSession();

    public async Task LogoutAsync()
    {
        string? refreshToken;
        lock (_stateLock) refreshToken = _tokens?.RefreshToken;
        Logout();
        if (refreshToken != null)
            await _oauth.RevokeAsync(refreshToken, CancellationToken.None).ConfigureAwait(false);
    }

    private bool IsValid(OAuthTokens tokens)
        => !string.IsNullOrWhiteSpace(tokens.AccessToken) && (tokens.ExpiresAt == null || tokens.ExpiresAt > _clock.GetUtcNow());

    private OAuthTokens? ReadOAuthTokens()
    {
        string? value = _oauthStore.Read();
        if (value == null) return null;
        try
        {
            var tokens = JsonSerializer.Deserialize<OAuthTokens>(value);
            if (tokens == null || string.IsNullOrWhiteSpace(tokens.AccessToken))
                throw new InvalidDataException("Stored Cloudflare credentials are invalid. Sign in again in Settings.");
            return tokens;
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Stored Cloudflare credentials are invalid. Sign in again in Settings.");
        }
    }

    private void SetState(AuthMode mode, string? token, OAuthTokens? tokens = null)
    {
        _authMode = mode;
        _cachedToken = token;
        _tokens = tokens;
        _authRevision++;
        _refreshGate = new(1, 1);
        ResetRefreshState();
    }

    private void ResetRefreshState()
    {
        _refreshFailures = 0;
        _nextRefreshAttempt = DateTimeOffset.MinValue;
        _lastRejectedTokenRefreshed = null;
    }
}

internal sealed class ProtectedCredentialStore(string path, string purpose)
{
    public string? Read()
    {
        try
        {
            byte[] encrypted = File.ReadAllBytes(path);
            if (encrypted.Length == 0) return null;
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(encrypted, Encoding.UTF8.GetBytes(purpose),
                DataProtectionScope.CurrentUser));
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (CryptographicException)
        {
            throw new InvalidDataException("Stored Cloudflare credentials could not be decrypted. Sign in again in Settings.");
        }
    }

    public void Write(string value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(value), Encoding.UTF8.GetBytes(purpose),
            DataProtectionScope.CurrentUser);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, encrypted);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public void Delete() => File.Delete(path);
}
