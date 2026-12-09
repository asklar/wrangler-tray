using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using WranglerTray.Models;
using WranglerTray.Services;
using WranglerTray.Tests.Mocks;
using Xunit;

namespace WranglerTray.Tests;

public sealed class NativeOAuthTests
{
    [Fact]
    public async Task LoginUsesRegisteredPublicClientAndPkceAndRestoresEncryptedCredentials()
    {
        using var oauth = new MockCloudflareOAuth();
        var auth = oauth.CreateAuthService(AuthMode.None);
        Assert.True(await auth.LoginAsync());
        var authorization = HttpUtility.ParseQueryString(Assert.Single(oauth.AuthorizationRequests).Query);
        var exchange = Assert.Single(oauth.Requests).Form;
        Assert.Equal("page.read workers-scripts.metadata_read account-settings.read offline_access", authorization["scope"]);
        Assert.Equal("http://127.0.0.1:42817/oauth/callback", authorization["redirect_uri"]);
        Assert.Equal("authorization_code", exchange["grant_type"]);
        Assert.Equal(authorization["redirect_uri"], exchange["redirect_uri"]);
        Assert.Equal(43, authorization["state"]!.Length);
        Assert.Equal(43, exchange["code_verifier"].Length);
        string challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(exchange["code_verifier"])))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Equal(challenge, authorization["code_challenge"]);
        Assert.DoesNotContain("client_secret", exchange.Keys);
        string stored = Encoding.UTF8.GetString(File.ReadAllBytes(oauth.OAuthPath));
        Assert.DoesNotContain("login-token", stored);
        Assert.DoesNotContain("login-refresh-token", stored);
        Assert.Equal(AuthMode.CloudflareOAuth, auth.AuthMode);
        Assert.Equal("login-token", await oauth.CreateAuthService().GetAccessTokenAsync());
        Assert.Equal(1, oauth.LoginCalls);
        Assert.Equal(0, oauth.RefreshCalls);
    }

    [Theory]
    [InlineData("state=wrong&code=code")]
    [InlineData("state={state}&state=duplicate&code=code")]
    [InlineData("state={state}&code=one&code=two")]
    [InlineData("state={state}&code=code&iss=https%3A%2F%2Fexample.invalid")]
    [InlineData("state={state}&error=access_denied")]
    [InlineData("state={state}")]
    public async Task InvalidAuthorizationResponsesDoNotExchangeOrPersistTokens(string query)
    {
        using var oauth = new MockCloudflareOAuth();
        oauth.OnAuthorize = (_, state, _) => Task.FromResult(new Uri(CloudflareOAuthClient.RedirectUri,
            "?" + query.Replace("{state}", Uri.EscapeDataString(state))));
        var auth = oauth.CreateAuthService(AuthMode.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => auth.LoginAsync());
        Assert.False(auth.IsAuthenticated);
        Assert.False(File.Exists(oauth.OAuthPath));
        Assert.Empty(oauth.Requests);
    }

    [Theory]
    [InlineData("""{"access_token":"secret-value","token_type":"mac","expires_in":3600}""")]
    [InlineData("""{"token_type":"bearer","expires_in":3600}""")]
    [InlineData("""{"access_token":"secret-value","token_type":"bearer","expires_in":"invalid"}""")]
    [InlineData("""{"access_token":"secret-value","token_type":"bearer","expires_in":-1}""")]
    [InlineData("""{"error":"invalid_client","error_description":"secret-value"}""")]
    public async Task InvalidTokenResponsesAreSafeAndDoNotAuthenticate(string response)
    {
        using var oauth = new MockCloudflareOAuth();
        oauth.TokenResponse = _ => MockCloudflareOAuth.JsonResponse(HttpStatusCode.OK, response);
        var auth = oauth.CreateAuthService(AuthMode.None);
        var error = await Assert.ThrowsAsync<OAuthRequestException>(() => auth.LoginAsync());
        Assert.DoesNotContain("secret-value", error.ToString());
        Assert.False(auth.IsAuthenticated);
        Assert.False(File.Exists(oauth.OAuthPath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefreshedCredentialsRetainTheCorrectRefreshTokenAcrossRestart(bool rotate)
    {
        using var oauth = new MockCloudflareOAuth();
        oauth.WriteCredentials("expired", oauth.Clock.GetUtcNow());
        oauth.RefreshedRefreshToken = rotate ? "rotated-token" : null;
        var auth = oauth.CreateAuthService();
        Assert.Equal("renewed-token", await auth.GetAccessTokenAsync());
        string expected = rotate ? "rotated-token" : "mock-refresh-credential";
        Assert.Equal(expected, oauth.ReadCredentials()?.RefreshToken);
        oauth.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal("renewed-token", await oauth.CreateAuthService().GetAccessTokenAsync());
        Assert.Equal(expected, oauth.Requests.Last().Form["refresh_token"]);
        Assert.Equal(2, oauth.RefreshCalls);
    }

    [Fact]
    public async Task RateLimitedRenewalHonorsRetryAfterWithoutLosingTheSession()
    {
        using var oauth = new MockCloudflareOAuth();
        oauth.WriteCredentials("expired", oauth.Clock.GetUtcNow());
        oauth.RefreshError = "temporarily_unavailable";
        oauth.RefreshStatus = HttpStatusCode.TooManyRequests;
        oauth.RetryAfter = TimeSpan.FromMinutes(10);
        var auth = oauth.CreateAuthService();
        await Assert.ThrowsAsync<InvalidOperationException>(() => auth.GetAccessTokenAsync());
        oauth.Clock.Advance(TimeSpan.FromMinutes(9));
        await Assert.ThrowsAsync<InvalidOperationException>(() => auth.GetAccessTokenAsync());
        Assert.Equal(1, oauth.RefreshCalls);
        Assert.True(auth.IsAuthenticated);
        oauth.Clock.Advance(TimeSpan.FromMinutes(1));
        oauth.RefreshError = null;
        Assert.Equal("renewed-token", await auth.GetAccessTokenAsync());
        Assert.Equal(2, oauth.RefreshCalls);
    }

    [Fact]
    public async Task OldRenewalCannotOverwriteOrBlockANewApiTokenSession()
    {
        using var oauth = new MockCloudflareOAuth();
        oauth.WriteCredentials("expired", oauth.Clock.GetUtcNow());
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource<OAuthTokens>(TaskCreationOptions.RunContinuationsAsynchronously);
        oauth.OnRefresh = () => { started.SetResult(); return complete.Task; };
        var auth = oauth.CreateAuthService();
        var oldRequest = auth.GetAccessTokenAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        auth.SetApiToken("replacement-api-token");
        Assert.Equal("replacement-api-token", await auth.GetAccessTokenAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        complete.SetResult(new("obsolete-token", "obsolete-refresh", oauth.Clock.GetUtcNow().AddHours(1)));
        Assert.Null(await oldRequest);
        Assert.Equal(AuthMode.ApiToken, auth.AuthMode);
        Assert.False(File.Exists(oauth.OAuthPath));
        Assert.Equal("replacement-api-token", await oauth.CreateAuthService(AuthMode.ApiToken).GetAccessTokenAsync());
    }

    [Fact]
    public async Task OldFailedRenewalCannotPoisonTheBackoffOfANewOAuthSession()
    {
        using var oauth = new MockCloudflareOAuth();
        oauth.WriteCredentials("expired", oauth.Clock.GetUtcNow());
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource<OAuthTokens>(TaskCreationOptions.RunContinuationsAsynchronously);
        oauth.OnRefresh = () => { started.SetResult(); return complete.Task; };
        var auth = oauth.CreateAuthService();
        var oldRequest = auth.GetAccessTokenAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        auth.Logout();
        Assert.True(await auth.LoginAsync());
        Assert.Equal("login-token", await auth.GetAccessTokenAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        complete.SetException(new OAuthRequestException("Obsolete renewal failure."));
        Assert.Null(await oldRequest);
        oauth.Clock.Advance(TimeSpan.FromHours(1));
        oauth.OnRefresh = null;
        Assert.Equal("renewed-token", await auth.GetAccessTokenAsync());
        Assert.True(auth.IsAuthenticated);
    }

    [Fact]
    public async Task LateInteractiveLoginCannotUndoLogout()
    {
        using var oauth = new MockCloudflareOAuth();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        Uri? callback = null;
        oauth.OnAuthorize = (uri, state, _) =>
        {
            callback = oauth.CompleteAuthorization(uri, state);
            started.SetResult();
            return complete.Task;
        };
        var auth = oauth.CreateAuthService(AuthMode.None);
        var login = auth.LoginAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        auth.Logout();
        complete.SetResult(callback!);
        Assert.False(await login);
        Assert.False(auth.IsAuthenticated);
        Assert.False(File.Exists(oauth.OAuthPath));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task LogoutAlwaysClearsLocalCredentialsAndAttemptsToRevokeTheRefreshToken(HttpStatusCode status)
    {
        using var oauth = new MockCloudflareOAuth();
        var auth = oauth.CreateAuthService(AuthMode.None);
        await auth.LoginAsync();
        oauth.RevokeStatus = status;
        if (status == HttpStatusCode.OK) await auth.LogoutAsync();
        else await Assert.ThrowsAsync<OAuthRequestException>(() => auth.LogoutAsync());
        Assert.False(auth.IsAuthenticated);
        Assert.False(File.Exists(oauth.OAuthPath));
        Assert.Equal(1, oauth.RevokeCalls);
        var revoke = Assert.Single(oauth.Requests, request => request.Path == "/oauth2/revoke");
        Assert.Equal("login-refresh-token", revoke.Form["token"]);
        Assert.Equal("refresh_token", revoke.Form["token_type_hint"]);
    }

    [Fact]
    public void LegacyWranglerModeRequiresNativeLoginWithoutReadingOrRefreshingWranglerCredentials()
    {
        using var oauth = new MockCloudflareOAuth();
        oauth.WriteCredentials("native-token", oauth.Clock.GetUtcNow().AddHours(1));
        var auth = oauth.CreateAuthService(AuthMode.WranglerLogin);
        Assert.False(auth.IsAuthenticated);
        Assert.Empty(oauth.Requests);
        Assert.Equal(0, oauth.LoginCalls);
        Assert.True(File.Exists(oauth.OAuthPath));
    }
}
