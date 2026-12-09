using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;

namespace WranglerTray.Services;

internal sealed record OAuthTokens(string AccessToken, string? RefreshToken, DateTimeOffset? ExpiresAt);

internal sealed class OAuthLoginRequiredException()
    : InvalidOperationException("Cloudflare access was revoked or expired. Sign in again in Settings.");

internal sealed class OAuthRequestException(string message, TimeSpan? retryAfter = null)
    : InvalidOperationException(message)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

internal sealed class CloudflareOAuthClient
{
    internal const string ClientId = "b24e5b7eab44f332f9d9fc166d223ea2";
    internal const string Issuer = "https://dash.cloudflare.com";
    internal const string Scopes = "page.read workers-scripts.metadata_read account-settings.read offline_access";
    internal static readonly Uri RedirectUri = new("http://127.0.0.1:42817/oauth/callback");
    private static readonly Uri TokenEndpoint = new($"{Issuer}/oauth2/token");
    private static readonly Uri RevokeEndpoint = new($"{Issuer}/oauth2/revoke");
    private static readonly HttpClient DefaultHttpClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    private readonly HttpClient _http;
    private readonly TimeProvider _clock;
    private readonly Func<Uri, string, CancellationToken, Task<Uri>> _authorize;

    public CloudflareOAuthClient() : this(DefaultHttpClient, TimeProvider.System,
        (uri, state, cancellation) => new OAuthCallbackListener(RedirectUri)
            .AuthorizeAsync(uri, state, OpenBrowser, cancellation))
    {
    }

    internal CloudflareOAuthClient(HttpClient http, TimeProvider clock,
        Func<Uri, string, CancellationToken, Task<Uri>> authorize)
    {
        _http = http;
        _clock = clock;
        _authorize = authorize;
    }

    public async Task<OAuthTokens> LoginAsync(CancellationToken cancellationToken)
    {
        string verifier = RandomValue();
        string state = RandomValue();
        string challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var parameters = new Dictionary<string, string>
        {
            ["client_id"] = ClientId,
            ["response_type"] = "code",
            ["redirect_uri"] = RedirectUri.AbsoluteUri,
            ["scope"] = Scopes,
            ["state"] = state,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256"
        };
        var authorizationUri = new Uri($"{Issuer}/oauth2/auth?" + string.Join("&",
            parameters.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}")));
        var callback = await _authorize(authorizationUri, state, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsExpectedCallback(callback, RedirectUri, state))
            throw new InvalidOperationException("Cloudflare returned an invalid sign-in callback. Try signing in again.");

        var query = HttpUtility.ParseQueryString(callback.Query);
        if (query["iss"] is { } issuer && issuer != Issuer)
            throw new InvalidOperationException("Cloudflare returned an unexpected authorization issuer.");
        if (query["error"] != null)
            throw new InvalidOperationException("Cloudflare sign-in was not authorized. Try signing in again.");
        string? code = query["code"];
        if (string.IsNullOrWhiteSpace(code))
            throw new InvalidOperationException("Cloudflare did not return an authorization code.");

        return await RequestTokensAsync(new()
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = ClientId,
            ["redirect_uri"] = RedirectUri.AbsoluteUri,
            ["code"] = code,
            ["code_verifier"] = verifier
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<OAuthTokens> RefreshAsync(string refreshToken, CancellationToken cancellationToken)
    {
        var tokens = await RequestTokensAsync(new()
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = ClientId,
            ["refresh_token"] = refreshToken
        }, cancellationToken).ConfigureAwait(false);
        return tokens with { RefreshToken = tokens.RefreshToken ?? refreshToken };
    }

    public async Task RevokeAsync(string refreshToken, CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = ClientId,
            ["token"] = refreshToken,
            ["token_type_hint"] = "refresh_token"
        });
        using var response = await _http.PostAsync(RevokeEndpoint, content, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new OAuthRequestException(
                "Signed out locally, but Cloudflare could not revoke access. You can revoke it under Connected Applications in Cloudflare.");
    }

    private async Task<OAuthTokens> RequestTokensAsync(Dictionary<string, string> parameters,
        CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent(parameters);
        using var response = await _http.PostAsync(TokenEndpoint, content, cancellationToken).ConfigureAwait(false);
        var retry = response.Headers.RetryAfter;
        var retryAfter = retry?.Delta ?? (retry?.Date - _clock.GetUtcNow());
        if (retryAfter <= TimeSpan.Zero) retryAfter = null;
        JsonDocument document;
        try
        {
            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            throw new OAuthRequestException("Cloudflare returned an invalid authentication response.", retryAfter);
        }
        using (document)
        {
            var root = document.RootElement;
            if (!response.IsSuccessStatusCode)
            {
                var error = ReadString(root, "error");
                if ((int)response.StatusCode is >= 400 and < 500 && error is "invalid_grant" or "invalid_token")
                    throw new OAuthLoginRequiredException();
                if (error is "invalid_client" or "unauthorized_client" or "invalid_scope" or "unsupported_grant_type")
                    throw new OAuthRequestException("Cloudflare rejected the OAuth client configuration. Check the client ID, scopes, and grant types.");
                throw new OAuthRequestException(
                    $"Cloudflare authentication is temporarily unavailable (HTTP {(int)response.StatusCode}).",
                    retryAfter);
            }

            string? token = ReadString(root, "access_token");
            string? type = ReadString(root, "token_type");
            if (string.IsNullOrWhiteSpace(token) || !string.Equals(type, "bearer", StringComparison.OrdinalIgnoreCase))
                throw new OAuthRequestException("Cloudflare did not return a valid bearer token.");
            DateTimeOffset? expiry = null;
            if (root.TryGetProperty("expires_in", out var expires))
            {
                if (expires.ValueKind != JsonValueKind.Number || !expires.TryGetInt32(out int seconds) || seconds <= 0)
                    throw new OAuthRequestException("Cloudflare returned an invalid token lifetime.");
                expiry = _clock.GetUtcNow().AddSeconds(seconds);
            }
            return new(token, ReadString(root, "refresh_token"), expiry);
        }
    }

    internal static bool IsExpectedCallback(Uri callback, Uri redirectUri, string expectedState)
    {
        if (!callback.IsAbsoluteUri || callback.Scheme != redirectUri.Scheme ||
            callback.Host != redirectUri.Host || callback.Port != redirectUri.Port ||
            callback.AbsolutePath != redirectUri.AbsolutePath || callback.Fragment.Length != 0 ||
            callback.UserInfo.Length != 0)
            return false;
        var query = HttpUtility.ParseQueryString(callback.Query);
        foreach (string key in new[] { "state", "code", "error", "iss" })
            if (query.GetValues(key)?.Length > 1) return false;
        var state = query["state"];
        return state != null && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(state), Encoding.UTF8.GetBytes(expectedState));
    }

    private static string? ReadString(JsonElement root, string property)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string RandomValue() => Base64Url(RandomNumberGenerator.GetBytes(32));
    private static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static void OpenBrowser(Uri uri)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            if (process == null)
                throw new InvalidOperationException("Could not open the default browser for Cloudflare sign-in.");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException("Could not open the default browser. Check your Windows default browser and try again.");
        }
    }
}
