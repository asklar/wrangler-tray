using System.Net;
using WranglerTray.Services;
using WranglerTray.Tests.Mocks;
using Xunit;

namespace WranglerTray.Tests;

public sealed class CloudflareAuthTests : IDisposable
{
    private readonly MockWranglerAuth _wrangler = new();
    private ManualTimeProvider _clock => _wrangler.Clock;
    private string ConfigPath => _wrangler.ConfigPath;
    private int _refreshCalls => _wrangler.RefreshCalls;

    [Theory]
    [InlineData(30)]
    [InlineData(3600)]
    [InlineData(null)]
    public async Task ValidTokensNeverLaunchWranglerIncludingWithinOneMinuteOfExpiry(int? secondsToExpiry)
    {
        WriteConfig("current", secondsToExpiry.HasValue ? _clock.GetUtcNow().AddSeconds(secondsToExpiry.Value) : null);
        var auth = CreateAuth();

        for (int i = 0; i < 10; i++)
            Assert.Equal("current", await auth.GetAccessTokenAsync());

        Assert.Equal(0, _refreshCalls);
    }

    [Fact]
    public async Task ExpiryRefreshesOnceForConcurrentRequests()
    {
        WriteConfig("expired", _clock.GetUtcNow());
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var auth = CreateAuth(async () =>
        {
            started.SetResult();
            await complete.Task;
            WriteConfig("renewed", _clock.GetUtcNow().AddHours(1));
            return WranglerRefreshResult.Success;
        });
        Assert.Equal(0, _refreshCalls); // Restoring credentials must not start a process.

        var requests = Enumerable.Range(0, 10).Select(_ => auth.GetAccessTokenAsync()).ToArray();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        complete.SetResult();

        Assert.All(await Task.WhenAll(requests), token => Assert.Equal("renewed", token));
        Assert.Equal(1, _refreshCalls);
    }

    [Fact]
    public async Task TemporaryFailuresBackOffWithoutLoggingOutAndRecover()
    {
        WriteConfig("expired", _clock.GetUtcNow());
        bool recover = false;
        var auth = CreateAuth(() =>
        {
            if (!recover) return Task.FromResult(WranglerRefreshResult.Failed);
            WriteConfig("renewed", _clock.GetUtcNow().AddHours(1));
            return Task.FromResult(WranglerRefreshResult.Success);
        });

        foreach (int delay in new[] { 1, 2, 4, 8, 15, 15 })
        {
            int callsBefore = _refreshCalls;
            await Assert.ThrowsAsync<InvalidOperationException>(() => auth.GetAccessTokenAsync());
            _clock.Advance(TimeSpan.FromMinutes(delay).Subtract(TimeSpan.FromSeconds(1)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => auth.GetAccessTokenAsync());
            Assert.Equal(callsBefore + 1, _refreshCalls);
            Assert.True(auth.IsAuthenticated);
            _clock.Advance(TimeSpan.FromSeconds(1));
        }

        recover = true;
        Assert.Equal("renewed", await auth.GetAccessTokenAsync());
    }

    [Fact]
    public async Task ExternalTokenReplacementBypassesFailedRefreshBackoff()
    {
        WriteConfig("expired", _clock.GetUtcNow());
        var auth = CreateAuth();
        await Assert.ThrowsAsync<InvalidOperationException>(() => auth.GetAccessTokenAsync());
        WriteConfig("external", _clock.GetUtcNow().AddHours(1));

        Assert.Equal("external", await auth.GetAccessTokenAsync());
        Assert.Equal(1, _refreshCalls);
    }

    [Fact]
    public async Task FailureReadingCredentialsAfterRenewalDoesNotLaunchAnotherProcess()
    {
        WriteConfig("expired", _clock.GetUtcNow());
        var auth = CreateAuth(() =>
        {
            File.WriteAllText(ConfigPath, "expiration_time = \"invalid\"");
            return Task.FromResult(WranglerRefreshResult.Success);
        });

        await Assert.ThrowsAsync<InvalidDataException>(() => auth.GetAccessTokenAsync());
        WriteConfig("expired", _clock.GetUtcNow());
        await Assert.ThrowsAsync<InvalidOperationException>(() => auth.GetAccessTokenAsync());

        Assert.True(auth.IsAuthenticated);
        Assert.Equal(1, _refreshCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExternalLogoutClearsCachedCredentialsAndNotifiesOnce(bool deleteFile)
    {
        WriteConfig("current", _clock.GetUtcNow().AddHours(1));
        var auth = CreateAuth();
        int changes = 0;
        auth.AuthStateChanged += (_, _) => changes++;
        if (deleteFile)
            File.Delete(ConfigPath);
        else
            File.WriteAllText(ConfigPath, "");

        Assert.Null(await auth.GetAccessTokenAsync());
        Assert.Null(await auth.GetAccessTokenAsync());
        Assert.False(auth.IsAuthenticated);
        Assert.Equal(1, changes);
        Assert.Equal(0, _refreshCalls);
    }

    [Fact]
    public async Task RevokedRefreshTokenRequiresLoginWithoutFurtherAttempts()
    {
        WriteConfig("expired", _clock.GetUtcNow());
        var auth = CreateAuth(() => Task.FromResult(WranglerRefreshResult.LoginRequired));

        Assert.Null(await auth.GetAccessTokenAsync());
        Assert.Null(await auth.GetAccessTokenAsync());
        Assert.False(auth.IsAuthenticated);
        Assert.Equal(1, _refreshCalls);
    }

    [Theory]
    [InlineData(0, "You are not authenticated. Please run `wrangler login`.", "")]
    [InlineData(1, "", "invalid_grant")]
    [InlineData(1, "", "Your auth token has expired and could not be refreshed, and the environment is non-interactive.")]
    public void ExplicitWranglerLoginFailuresAreNotTreatedAsTemporary(int exitCode, string stdout, string stderr)
    {
        Assert.Equal(WranglerRefreshResult.LoginRequired,
            CloudflareAuthService.ClassifyRefreshResult(exitCode, stdout, stderr));
    }

    [Fact]
    public void UnreachableAuthServerIsNotTreatedAsLogout()
    {
        Assert.Equal(WranglerRefreshResult.Failed,
            CloudflareAuthService.ClassifyRefreshResult(1, "",
                "Your auth token has expired and could not be refreshed because the Cloudflare auth server could not be reached."));
    }

    [Fact]
    public async Task SuccessfulCommandWithoutRenewedCredentialsBacksOffRatherThanAssumingLogout()
    {
        WriteConfig("expired", _clock.GetUtcNow());
        var auth = CreateAuth(() => Task.FromResult(WranglerRefreshResult.Success));

        await Assert.ThrowsAsync<InvalidOperationException>(() => auth.GetAccessTokenAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => auth.GetAccessTokenAsync());

        Assert.True(auth.IsAuthenticated);
        Assert.Equal(1, _refreshCalls);
    }

    [Fact]
    public async Task ExpiredTokenWithoutRefreshTokenRequiresLoginWithoutLaunchingWrangler()
    {
        WriteConfig("expired", _clock.GetUtcNow(), hasRefresh: false);
        var auth = CreateAuth();

        Assert.Null(await auth.GetAccessTokenAsync());
        Assert.False(auth.IsAuthenticated);
        Assert.Equal(0, _refreshCalls);
    }

    [Fact]
    public async Task LogoutDuringRefreshCannotRestoreTheOldSession()
    {
        WriteConfig("expired", _clock.GetUtcNow());
        var complete = new TaskCompletionSource<WranglerRefreshResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var auth = CreateAuth(() => complete.Task);
        var request = auth.GetAccessTokenAsync();
        auth.Logout();
        WriteConfig("renewed", _clock.GetUtcNow().AddHours(1));
        complete.SetResult(WranglerRefreshResult.Success);

        Assert.Null(await request);
        Assert.False(auth.IsAuthenticated);
    }

    [Fact]
    public async Task ConcurrentRejectionsOfSameTokenShareRefreshEvenWhenCliDoesNotRotateIt()
    {
        WriteConfig("rejected", null);
        var auth = CreateAuth(() => Task.FromResult(WranglerRefreshResult.Success));

        var tokens = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => auth.GetAccessTokenAsync(rejectedToken: "rejected")));

        Assert.All(tokens, token => Assert.Equal("rejected", token));
        Assert.Equal(1, _refreshCalls);
    }

    [Fact]
    public async Task UnauthorizedResponseRetriesWithNewToken()
    {
        WriteConfig("old", _clock.GetUtcNow().AddHours(1));
        var auth = CreateAuth(() =>
        {
            WriteConfig("new", _clock.GetUtcNow().AddHours(1));
            return Task.FromResult(WranglerRefreshResult.Success);
        });
        using var backend = new MockCloudflareBackend(_clock);
        backend.AcceptToken("new");
        using var client = backend.CreateClient();
        var api = new CloudflareApiService(auth, client);

        await api.GetAccountsAsync();

        Assert.Equal(new[] { "old", "new" }, backend.Requests.Select(request => request.Token));
        Assert.True(auth.IsAuthenticated);
        Assert.Equal(1, _refreshCalls);
    }

    [Fact]
    public async Task FailedRenewalAfterUnauthorizedSurfacesTransientErrorWithoutLosingSession()
    {
        WriteConfig("rejected", _clock.GetUtcNow().AddHours(1));
        var auth = CreateAuth();
        using var backend = new MockCloudflareBackend(_clock);
        using var client = backend.CreateClient();
        var api = new CloudflareApiService(auth, client);

        await Assert.ThrowsAsync<InvalidOperationException>(() => api.GetAccountsAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => api.GetAccountsAsync());

        Assert.True(auth.IsAuthenticated);
        Assert.Equal(1, _refreshCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedSessionReturnsUnauthorizedNotDisposedResponse(bool loginRequired)
    {
        WriteConfig("rejected", _clock.GetUtcNow().AddHours(1));
        var auth = CreateAuth(() => Task.FromResult(
            loginRequired ? WranglerRefreshResult.LoginRequired : WranglerRefreshResult.Success));
        using var backend = new MockCloudflareBackend(_clock);
        using var client = backend.CreateClient();
        var api = new CloudflareApiService(auth, client);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => api.GetAccountsAsync());

        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
        Assert.False(auth.IsAuthenticated);
        Assert.Equal(1, _refreshCalls);
    }

    [Fact]
    public async Task PermissionDeniedDoesNotRefreshOrLogOut()
    {
        WriteConfig("current", _clock.GetUtcNow().AddHours(1));
        var auth = CreateAuth();
        using var backend = new MockCloudflareBackend(_clock);
        backend.AcceptToken("current");
        backend.FailNext("accounts", HttpStatusCode.Forbidden);
        using var client = backend.CreateClient();
        var api = new CloudflareApiService(auth, client);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => api.GetAccountsAsync());

        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        Assert.True(auth.IsAuthenticated);
        Assert.Equal(0, _refreshCalls);
    }

    private CloudflareAuthService CreateAuth(Func<Task<WranglerRefreshResult>>? refresh = null)
    {
        _wrangler.RefreshResult = WranglerRefreshResult.Failed;
        _wrangler.OnRefresh = refresh;
        return _wrangler.CreateAuthService();
    }

    private void WriteConfig(string token, DateTimeOffset? expiry, bool hasRefresh = true)
        => _wrangler.WriteCredentials(token, expiry, hasRefresh);

    public void Dispose() => _wrangler.Dispose();
}
