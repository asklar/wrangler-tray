using System.Net;
using WranglerTray.Models;
using WranglerTray.Services;
using WranglerTray.Tests.Mocks;
using Xunit;

namespace WranglerTray.Tests;

public sealed class CloudflareAuthTests : IDisposable
{
    private readonly MockCloudflareOAuth _oauth = new();
    private ManualTimeProvider Clock => _oauth.Clock;

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.Forbidden, true)]
    public async Task ApiTokenRejectionDoesNotInvokeOAuthAndDistinguishesMissingPermission(
        HttpStatusCode status, bool remainsAuthenticated)
    {
        var auth = _oauth.CreateAuthService(AuthMode.None);
        auth.SetApiToken("api-token");
        using var backend = new MockCloudflareBackend(Clock);
        backend.AcceptToken("api-token");
        backend.FailNext("accounts", status);
        using var client = backend.CreateClient();
        var api = new CloudflareApiService(auth, client);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => api.GetAccountsAsync());

        Assert.Equal(status, error.StatusCode);
        Assert.Equal(remainsAuthenticated, auth.IsAuthenticated);
        Assert.Equal(remainsAuthenticated, File.Exists(_oauth.CredentialPath));
        Assert.Empty(_oauth.Requests);
        Assert.Equal(0, _oauth.LoginCalls);
        if (remainsAuthenticated) Assert.Single(await api.GetAccountsAsync());
        else await Assert.ThrowsAsync<InvalidOperationException>(() => api.GetAccountsAsync());
    }

    [Theory]
    [InlineData(30)]
    [InlineData(3600)]
    [InlineData(null)]
    public async Task ValidTokensNeverContactOAuthIncludingWithinOneMinuteOfExpiry(int? secondsToExpiry)
    {
        WriteCredentials("current", secondsToExpiry.HasValue ? Clock.GetUtcNow().AddSeconds(secondsToExpiry.Value) : null);
        var auth = CreateAuth();
        for (int i = 0; i < 10; i++)
            Assert.Equal("current", await auth.GetAccessTokenAsync());
        Assert.Equal(0, _oauth.RefreshCalls);
        Assert.Empty(_oauth.Requests);
    }

    [Fact]
    public async Task ExpiryRefreshesOnceForConcurrentRequests()
    {
        WriteCredentials("expired", Clock.GetUtcNow());
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var auth = CreateAuth(async () =>
        {
            started.SetResult();
            await complete.Task;
            return Renewed("renewed");
        });
        Assert.Equal(0, _oauth.RefreshCalls);
        var requests = Enumerable.Range(0, 10).Select(_ => auth.GetAccessTokenAsync()).ToArray();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        complete.SetResult();
        Assert.All(await Task.WhenAll(requests), token => Assert.Equal("renewed", token));
        Assert.Equal(1, _oauth.RefreshCalls);
    }

    [Fact]
    public async Task TemporaryFailuresBackOffWithoutLoggingOutAndRecover()
    {
        WriteCredentials("expired", Clock.GetUtcNow());
        bool recover = false;
        var auth = CreateAuth(() => recover ? Task.FromResult(Renewed("renewed"))
            : Task.FromException<OAuthTokens>(new OAuthRequestException("Simulated outage.")));
        foreach (int delay in new[] { 1, 2, 4, 8, 15, 15 })
        {
            int callsBefore = _oauth.RefreshCalls;
            await Assert.ThrowsAsync<InvalidOperationException>(() => auth.GetAccessTokenAsync());
            Clock.Advance(TimeSpan.FromMinutes(delay).Subtract(TimeSpan.FromSeconds(1)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => auth.GetAccessTokenAsync());
            Assert.Equal(callsBefore + 1, _oauth.RefreshCalls);
            Assert.True(auth.IsAuthenticated);
            Clock.Advance(TimeSpan.FromSeconds(1));
        }
        recover = true;
        Assert.Equal("renewed", await auth.GetAccessTokenAsync());
    }

    [Fact]
    public async Task ExternalTokenReplacementBypassesFailedRefreshBackoff()
    {
        WriteCredentials("expired", Clock.GetUtcNow());
        var auth = CreateAuth();
        await Assert.ThrowsAsync<InvalidOperationException>(() => auth.GetAccessTokenAsync());
        WriteCredentials("external", Clock.GetUtcNow().AddHours(1));
        Assert.Equal("external", await auth.GetAccessTokenAsync());
        Assert.Equal(1, _oauth.RefreshCalls);
    }

    [Fact]
    public async Task MalformedRenewalResponseBacksOffWithoutReplacingStoredCredentials()
    {
        WriteCredentials("expired", Clock.GetUtcNow());
        var auth = CreateAuth();
        _oauth.TokenResponse = _ => MockCloudflareOAuth.JsonResponse(HttpStatusCode.OK, "<html>Unavailable</html>");
        await Assert.ThrowsAsync<InvalidOperationException>(() => auth.GetAccessTokenAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => auth.GetAccessTokenAsync());
        Assert.Equal("expired", _oauth.ReadCredentials()?.AccessToken);
        Assert.True(auth.IsAuthenticated);
        Assert.Equal(1, _oauth.RefreshCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExternalLogoutClearsCachedCredentialsAndNotifiesOnce(bool deleteFile)
    {
        WriteCredentials("current", Clock.GetUtcNow().AddHours(1));
        var auth = CreateAuth();
        int changes = 0;
        auth.AuthStateChanged += (_, _) => changes++;
        if (deleteFile) File.Delete(_oauth.OAuthPath);
        else File.WriteAllText(_oauth.OAuthPath, "");
        Assert.Null(await auth.GetAccessTokenAsync());
        Assert.Null(await auth.GetAccessTokenAsync());
        Assert.False(auth.IsAuthenticated);
        Assert.Equal(1, changes);
        Assert.Equal(0, _oauth.RefreshCalls);
    }

    [Fact]
    public async Task RevokedRefreshTokenRequiresLoginWithoutFurtherAttempts()
    {
        WriteCredentials("expired", Clock.GetUtcNow());
        var auth = CreateAuth();
        _oauth.RefreshError = "invalid_grant";
        _oauth.RefreshStatus = HttpStatusCode.BadRequest;
        Assert.Null(await auth.GetAccessTokenAsync());
        Assert.Null(await auth.GetAccessTokenAsync());
        Assert.False(auth.IsAuthenticated);
        Assert.Equal(1, _oauth.RefreshCalls);
        Assert.False(File.Exists(_oauth.OAuthPath));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "invalid_grant")]
    [InlineData(HttpStatusCode.Unauthorized, "invalid_grant")]
    [InlineData(HttpStatusCode.BadRequest, "invalid_token")]
    public async Task ExplicitOAuthLoginFailuresAreNotTreatedAsTemporary(HttpStatusCode status, string error)
    {
        WriteCredentials("expired", Clock.GetUtcNow());
        var auth = CreateAuth();
        _oauth.RefreshError = error;
        _oauth.RefreshStatus = status;
        Assert.Null(await auth.GetAccessTokenAsync());
        Assert.False(auth.IsAuthenticated);
        Assert.Equal(1, _oauth.RefreshCalls);
    }

    [Fact]
    public async Task UnreachableAuthServerIsNotTreatedAsLogout()
    {
        WriteCredentials("expired", Clock.GetUtcNow());
        var auth = CreateAuth(() => Task.FromException<OAuthTokens>(new HttpRequestException("Simulated offline connection.")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => auth.GetAccessTokenAsync());
        Assert.True(auth.IsAuthenticated);
        Assert.Equal(1, _oauth.RefreshCalls);
    }

    [Fact]
    public async Task SuccessfulResponseWithoutUsableCredentialsBacksOffRatherThanAssumingLogout()
    {
        WriteCredentials("expired", Clock.GetUtcNow());
        var auth = CreateAuth();
        _oauth.TokenResponse = _ => MockCloudflareOAuth.JsonResponse(HttpStatusCode.OK,
            """{"access_token":"invalid-renewal","token_type":"bearer","expires_in":0}""");
        await Assert.ThrowsAsync<InvalidOperationException>(() => auth.GetAccessTokenAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => auth.GetAccessTokenAsync());
        Assert.True(auth.IsAuthenticated);
        Assert.Equal(1, _oauth.RefreshCalls);
    }

    [Fact]
    public async Task ExpiredTokenWithoutRefreshTokenRequiresLoginWithoutContactingOAuth()
    {
        WriteCredentials("expired", Clock.GetUtcNow(), hasRefresh: false);
        var auth = CreateAuth();
        Assert.Null(await auth.GetAccessTokenAsync());
        Assert.False(auth.IsAuthenticated);
        Assert.Equal(0, _oauth.RefreshCalls);
    }

    [Fact]
    public async Task LogoutDuringRefreshCannotRestoreTheOldSession()
    {
        WriteCredentials("expired", Clock.GetUtcNow());
        var complete = new TaskCompletionSource<OAuthTokens>(TaskCreationOptions.RunContinuationsAsynchronously);
        var auth = CreateAuth(() => complete.Task);
        var request = auth.GetAccessTokenAsync();
        auth.Logout();
        complete.SetResult(Renewed("renewed"));
        Assert.Null(await request);
        Assert.False(auth.IsAuthenticated);
        Assert.False(File.Exists(_oauth.OAuthPath));
    }

    [Fact]
    public async Task ConcurrentRejectionsOfSameTokenShareRefreshEvenWhenProviderDoesNotRotateIt()
    {
        WriteCredentials("rejected", null);
        var auth = CreateAuth(() => Task.FromResult(new OAuthTokens("rejected", "refresh", null)));
        var tokens = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => auth.GetAccessTokenAsync(rejectedToken: "rejected")));
        Assert.All(tokens, token => Assert.Equal("rejected", token));
        Assert.Equal(1, _oauth.RefreshCalls);
    }

    [Fact]
    public async Task UnauthorizedResponseRetriesWithNewToken()
    {
        WriteCredentials("old", Clock.GetUtcNow().AddHours(1));
        var auth = CreateAuth(() => Task.FromResult(Renewed("new")));
        using var backend = new MockCloudflareBackend(Clock);
        backend.AcceptToken("new");
        using var client = backend.CreateClient();
        var api = new CloudflareApiService(auth, client);
        await api.GetAccountsAsync();
        Assert.Equal(new[] { "old", "new" }, backend.Requests.Select(request => request.Token));
        Assert.True(auth.IsAuthenticated);
        Assert.Equal(1, _oauth.RefreshCalls);
    }

    [Fact]
    public async Task FailedRenewalAfterUnauthorizedSurfacesTransientErrorWithoutLosingSession()
    {
        WriteCredentials("rejected", Clock.GetUtcNow().AddHours(1));
        var auth = CreateAuth();
        using var backend = new MockCloudflareBackend(Clock);
        using var client = backend.CreateClient();
        var api = new CloudflareApiService(auth, client);
        await Assert.ThrowsAsync<InvalidOperationException>(() => api.GetAccountsAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => api.GetAccountsAsync());
        Assert.True(auth.IsAuthenticated);
        Assert.Equal(1, _oauth.RefreshCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedSessionReturnsUnauthorizedNotDisposedResponse(bool loginRequired)
    {
        WriteCredentials("rejected", Clock.GetUtcNow().AddHours(1));
        var auth = CreateAuth();
        _oauth.RefreshError = loginRequired ? "invalid_grant" : null;
        _oauth.RefreshStatus = HttpStatusCode.BadRequest;
        _oauth.RefreshedAccessToken = "rejected";
        using var backend = new MockCloudflareBackend(Clock);
        using var client = backend.CreateClient();
        var api = new CloudflareApiService(auth, client);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => api.GetAccountsAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
        Assert.False(auth.IsAuthenticated);
        Assert.Equal(1, _oauth.RefreshCalls);
    }

    [Fact]
    public async Task PermissionDeniedDoesNotRefreshOrLogOut()
    {
        WriteCredentials("current", Clock.GetUtcNow().AddHours(1));
        var auth = CreateAuth();
        using var backend = new MockCloudflareBackend(Clock);
        backend.AcceptToken("current");
        backend.FailNext("accounts", HttpStatusCode.Forbidden);
        using var client = backend.CreateClient();
        var api = new CloudflareApiService(auth, client);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => api.GetAccountsAsync());
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        Assert.True(auth.IsAuthenticated);
        Assert.Equal(0, _oauth.RefreshCalls);
    }

    private CloudflareAuthService CreateAuth(Func<Task<OAuthTokens>>? refresh = null)
    {
        _oauth.RefreshError = "temporarily_unavailable";
        _oauth.RefreshStatus = HttpStatusCode.ServiceUnavailable;
        _oauth.OnRefresh = refresh;
        return _oauth.CreateAuthService();
    }

    private OAuthTokens Renewed(string token) => new(token, "renewed-refresh-token", Clock.GetUtcNow().AddHours(1));
    private void WriteCredentials(string token, DateTimeOffset? expiry, bool hasRefresh = true)
        => _oauth.WriteCredentials(token, expiry, hasRefresh);
    public void Dispose() => _oauth.Dispose();
}
