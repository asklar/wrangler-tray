using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Web;
using WranglerTray.Models;
using WranglerTray.Services;

namespace WranglerTray.Tests.Mocks;

internal sealed class MockCloudflareOAuth : HttpMessageHandler
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"WranglerTray.Tests-{Guid.NewGuid():N}");
    private readonly ConcurrentDictionary<string, string> _codes = new();
    private readonly ConcurrentQueue<OAuthRequest> _requests = new();
    private readonly HttpClient _http;
    private int _loginCalls;
    private int _refreshCalls;
    private int _revokeCalls;

    public ManualTimeProvider Clock { get; }
    public string OAuthPath => Path.Combine(_directory, "oauth.dat");
    public string CredentialPath => Path.Combine(_directory, "cred.dat");
    public int LoginCalls => Volatile.Read(ref _loginCalls);
    public int RefreshCalls => Volatile.Read(ref _refreshCalls);
    public int RevokeCalls => Volatile.Read(ref _revokeCalls);
    public bool LoginSucceeds { get; set; } = true;
    public string LoginAccessToken { get; set; } = "login-token";
    public string RefreshedAccessToken { get; set; } = "renewed-token";
    public string? RefreshedRefreshToken { get; set; } = "rotated-refresh-token";
    public string? RefreshError { get; set; }
    public HttpStatusCode RefreshStatus { get; set; } = HttpStatusCode.BadRequest;
    public HttpStatusCode RevokeStatus { get; set; } = HttpStatusCode.OK;
    public TimeSpan? RetryAfter { get; set; }
    public Func<Task<OAuthTokens>>? OnRefresh { get; set; }
    public Func<Task>? OnRevoke { get; set; }
    public Func<Uri, string, CancellationToken, Task<Uri>>? OnAuthorize { get; set; }
    public Func<OAuthRequest, HttpResponseMessage>? TokenResponse { get; set; }
    public IReadOnlyList<OAuthRequest> Requests => _requests.ToArray();
    public ConcurrentQueue<Uri> AuthorizationRequests { get; } = new();
    public CloudflareOAuthClient Client { get; }

    public MockCloudflareOAuth(ManualTimeProvider? clock = null)
    {
        Clock = clock ?? new ManualTimeProvider();
        Directory.CreateDirectory(_directory);
        _http = new(this, disposeHandler: false);
        Client = new(_http, Clock, AuthorizeAsync);
    }

    public CloudflareAuthService CreateAuthService(AuthMode savedMode = AuthMode.CloudflareOAuth)
    {
        var auth = new CloudflareAuthService(Client, Clock, CredentialPath, OAuthPath);
        auth.TryRestoreAuth(new AppSettings { AuthMode = savedMode });
        return auth;
    }

    public void WriteCredentials(string? token, DateTimeOffset? expiry, bool hasRefresh = true)
        => new ProtectedCredentialStore(OAuthPath, "WranglerTray_OAuth").Write(
            JsonSerializer.Serialize(new OAuthTokens(token!, hasRefresh ? "mock-refresh-credential" : null, expiry)));

    public OAuthTokens? ReadCredentials()
    {
        string? value = new ProtectedCredentialStore(OAuthPath, "WranglerTray_OAuth").Read();
        return value == null ? null : JsonSerializer.Deserialize<OAuthTokens>(value);
    }

    public void DeleteCredentials() => File.Delete(OAuthPath);

    private Task<Uri> AuthorizeAsync(Uri uri, string state, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _loginCalls);
        AuthorizationRequests.Enqueue(uri);
        if (OnAuthorize != null) return OnAuthorize(uri, state, cancellationToken);
        if (!LoginSucceeds) return Task.FromCanceled<Uri>(new CancellationToken(true));
        return Task.FromResult(CompleteAuthorization(uri, state));
    }

    public Uri CompleteAuthorization(Uri uri, string state)
    {
        if (uri.GetLeftPart(UriPartial.Path) != $"{CloudflareOAuthClient.Issuer}/oauth2/auth")
            throw new InvalidOperationException("The mock only accepts Cloudflare authorization requests.");
        var query = HttpUtility.ParseQueryString(uri.Query);
        if (query["client_id"] != CloudflareOAuthClient.ClientId ||
            query["redirect_uri"] != CloudflareOAuthClient.RedirectUri.AbsoluteUri ||
            query["response_type"] != "code" || query["code_challenge_method"] != "S256" ||
            query["state"] != state || query["code_challenge"] is not { Length: 43 } challenge)
            throw new InvalidOperationException("Invalid PKCE authorization request.");
        string code = Guid.NewGuid().ToString("N");
        _codes[code] = challenge;
        return new Uri(CloudflareOAuthClient.RedirectUri,
            $"?code={code}&state={Uri.EscapeDataString(state)}&iss={Uri.EscapeDataString(CloudflareOAuthClient.Issuer)}");
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Method != HttpMethod.Post || request.RequestUri?.GetLeftPart(UriPartial.Authority) != CloudflareOAuthClient.Issuer)
            throw new InvalidOperationException("Unexpected mock OAuth request; there is no network fallback.");
        var fields = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(cancellationToken));
        var form = fields.AllKeys.ToDictionary(key => key!, key => fields[key]!, StringComparer.Ordinal);
        if (form.GetValueOrDefault("client_id") != CloudflareOAuthClient.ClientId || form.ContainsKey("client_secret"))
            throw new InvalidOperationException("Public OAuth clients must use their client ID without a client secret.");
        var recorded = new OAuthRequest(request.RequestUri.AbsolutePath, form);
        _requests.Enqueue(recorded);
        if (recorded.Path == "/oauth2/revoke")
        {
            Interlocked.Increment(ref _revokeCalls);
            if (OnRevoke != null) await OnRevoke();
            return JsonResponse(RevokeStatus, "{}");
        }
        if (recorded.Path != "/oauth2/token")
            throw new InvalidOperationException("Unknown mock OAuth endpoint.");
        string? grant = form.GetValueOrDefault("grant_type");
        if (grant == "refresh_token")
        {
            Interlocked.Increment(ref _refreshCalls);
            if (TokenResponse != null) return TokenResponse(recorded);
            if (OnRefresh != null) return TokensResponse(await OnRefresh());
            if (RefreshError != null)
            {
                var response = JsonResponse(RefreshStatus, JsonSerializer.Serialize(new { error = RefreshError }));
                if (RetryAfter.HasValue) response.Headers.RetryAfter = new RetryConditionHeaderValue(RetryAfter.Value);
                return response;
            }
            return TokensResponse(new(RefreshedAccessToken, RefreshedRefreshToken, Clock.GetUtcNow().AddHours(1)));
        }
        if (grant != "authorization_code" || form.GetValueOrDefault("redirect_uri") != CloudflareOAuthClient.RedirectUri.AbsoluteUri ||
            !_codes.TryRemove(form.GetValueOrDefault("code") ?? "", out string? expectedChallenge))
            throw new InvalidOperationException("Invalid mock authorization code or redirect.");
        string challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"])))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        if (challenge != expectedChallenge)
            throw new InvalidOperationException("The PKCE verifier does not match the authorization request.");
        return TokenResponse?.Invoke(recorded) ?? TokensResponse(new(LoginAccessToken, "login-refresh-token", Clock.GetUtcNow().AddHours(1)));
    }

    private HttpResponseMessage TokensResponse(OAuthTokens tokens)
    {
        var json = new JsonObject
        {
            ["access_token"] = tokens.AccessToken,
            ["token_type"] = "bearer",
            ["refresh_token"] = tokens.RefreshToken
        };
        if (tokens.ExpiresAt.HasValue)
            json["expires_in"] = (int)(tokens.ExpiresAt.Value - Clock.GetUtcNow()).TotalSeconds;
        return JsonResponse(HttpStatusCode.OK, json.ToJsonString());
    }

    public static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _http.Dispose();
            File.Delete(OAuthPath);
            File.Delete(CredentialPath);
            Directory.Delete(_directory);
        }
        base.Dispose(disposing);
    }

    internal sealed record OAuthRequest(string Path, IReadOnlyDictionary<string, string> Form);
}
