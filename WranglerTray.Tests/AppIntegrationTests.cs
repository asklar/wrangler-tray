using System.Net;
using System.Text.Json;
using WranglerTray.Models;
using WranglerTray.Services;
using WranglerTray.Tests.Mocks;
using Xunit;

namespace WranglerTray.Tests;

public sealed class AppIntegrationTests
{
    [Fact]
    public async Task LoginAndIdentityUseMockWranglerAndCloudflareWithRealAuthAndApiServices()
    {
        using var app = new AppTestHarness(loggedIn: false);
        app.Cloudflare.AcceptToken(app.Wrangler.LoginAccessToken);
        int authChanges = 0;
        app.Auth.AuthStateChanged += (_, _) => authChanges++;

        Assert.False(app.Auth.IsAuthenticated);
        Assert.True(await app.Auth.LoginWithWranglerAsync());
        Assert.Equal("developer@example.test", await app.Api.GetUserEmailAsync());
        Assert.Equal("account-a", Assert.Single(await app.Api.GetAccountsAsync()).Id);

        Assert.Equal(1, app.Wrangler.LoginCalls);
        Assert.Equal(0, app.Wrangler.RefreshCalls);
        Assert.Equal(1, authChanges);
        Assert.All(app.Cloudflare.Requests, request => Assert.Equal(app.Wrangler.LoginAccessToken, request.Token));
    }

    [Fact]
    public async Task CancelledLoginDoesNotAuthenticate()
    {
        using var app = new AppTestHarness(loggedIn: false);
        app.Wrangler.LoginSucceeds = false;

        Assert.False(await app.Auth.LoginWithWranglerAsync());
        Assert.False(app.Auth.IsAuthenticated);
        Assert.Equal(1, app.Wrangler.LoginCalls);
        Assert.Empty(app.Cloudflare.Requests);
    }

    [Fact]
    public async Task ApiTokenUsesIsolatedCredentialStoreWithoutInvokingWrangler()
    {
        using var app = new AppTestHarness(loggedIn: false);
        app.Cloudflare.AcceptToken("api-token");
        app.Auth.SetApiToken("api-token");
        var restored = app.Wrangler.CreateAuthService(AuthMode.ApiToken);

        using var client = app.Cloudflare.CreateClient();
        var restoredApi = new CloudflareApiService(restored, client);
        Assert.Single(await restoredApi.GetAccountsAsync());
        Assert.Equal("api-token", Assert.Single(app.Cloudflare.Requests).Token);
        Assert.True(File.Exists(app.Wrangler.CredentialPath));
        app.Auth.Logout();
        Assert.False(File.Exists(app.Wrangler.CredentialPath));
        Assert.Equal(0, app.Wrangler.LoginCalls);
        Assert.Equal(0, app.Wrangler.RefreshCalls);
    }

    [Fact]
    public async Task AllConsumedEndpointsDeserializeCloudflareShapedJson()
    {
        using var app = new AppTestHarness();

        var account = Assert.Single(await app.Api.GetAccountsAsync());
        Assert.Equal("Example account", account.Name);
        Assert.Equal("developer@example.test", await app.Api.GetUserEmailAsync());
        var worker = Assert.Single(await app.Api.GetWorkersAsync(account.Id));
        Assert.Equal("worker-a", worker.Id);
        var workerDeployment = Assert.Single(await app.Api.GetWorkerDeploymentsAsync(account.Id, worker.Id));
        Assert.Equal("worker-deployment-a", workerDeployment.Id);
        Assert.Equal(100, Assert.Single(workerDeployment.Versions!).Percentage);
        var project = Assert.Single(await app.Api.GetPagesProjectsAsync(account.Id));
        Assert.Equal("site-a", project.Name);
        var pagesDeployment = Assert.Single(await app.Api.GetPagesDeploymentsAsync(account.Id, project.Name));
        Assert.Equal("active", pagesDeployment.LatestStage?.Status);
        Assert.Equal("Example deployment", pagesDeployment.DeploymentTrigger?.Metadata?.CommitMessage);
        Assert.Equal("production", pagesDeployment.Environment);
        Assert.Equal("github", pagesDeployment.Source?.Type);
        Assert.Equal(new[]
        {
            "accounts", "user", "accounts/account-a/workers/scripts",
            "accounts/account-a/workers/scripts/worker-a/deployments",
            "accounts/account-a/pages/projects", "accounts/account-a/pages/projects/site-a/deployments"
        }, app.Cloudflare.Requests.Select(request => request.Path));
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task PollingTracksStatusChangesAndCapturesActualToastContent(bool notifyOnSuccess, int expectedToasts)
    {
        using var app = new AppTestHarness();
        app.Settings.NotifyOnSuccess = notifyOnSuccess;
        await app.Monitor.PollAsync();

        Assert.Equal(2, app.Monitor.CurrentDeployments.Count);
        var pages = Assert.Single(app.Monitor.CurrentDeployments, deployment => deployment.Type == DeploymentType.Pages);
        Assert.Equal(DeploymentStatus.Active, pages.Status);
        Assert.Equal("site-a", pages.ProjectName);
        Assert.Equal("Example deployment", pages.CommitMessage);
        Assert.Empty(app.Notifications);

        app.Cloudflare.SetPagesDeploymentStatus("account-a", "site-a", "pages-deployment-a", "success");
        await app.Monitor.PollAsync();
        await app.Monitor.PollAsync();

        Assert.Equal(DeploymentStatus.Success,
            Assert.Single(app.Monitor.CurrentDeployments, deployment => deployment.Type == DeploymentType.Pages).Status);
        Assert.Equal(expectedToasts, app.Notifications.Count);
        if (notifyOnSuccess)
        {
            string toast = Assert.Single(app.Notifications);
            Assert.Contains("site-a", toast);
            Assert.Contains("Success", toast);
            Assert.Contains("Example deployment", toast);
        }
        Assert.Empty(app.Errors);
        Assert.Equal(0, app.Wrangler.RefreshCalls);
    }

    [Fact]
    public async Task PollingRenewsExpiredCredentialsAndUsesNewTokenForTheWholeBatch()
    {
        using var app = new AppTestHarness();
        await app.Monitor.PollAsync();
        int initialRequests = app.Cloudflare.Requests.Count;
        app.Clock.Advance(TimeSpan.FromHours(1));
        app.Cloudflare.AcceptToken(app.Wrangler.RefreshedAccessToken, app.Clock.GetUtcNow().AddHours(1));

        await app.Monitor.PollAsync();

        Assert.Equal(1, app.Wrangler.RefreshCalls);
        Assert.Equal(0, app.Wrangler.LoginCalls);
        Assert.Equal(2, app.Monitor.CurrentDeployments.Count);
        Assert.NotEmpty(app.Cloudflare.Requests.Skip(initialRequests));
        Assert.All(app.Cloudflare.Requests.Skip(initialRequests),
            request => Assert.Equal(app.Wrangler.RefreshedAccessToken, request.Token));
        Assert.Empty(app.Errors);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task ScopedHttpFailureSurfacesAndTheNextRequestCanRecoverWithoutRenewal(HttpStatusCode status)
    {
        using var app = new AppTestHarness();
        app.Cloudflare.FailNext("accounts/account-a/pages/projects", status);

        Assert.Single(await app.Api.GetWorkersAsync("account-a"));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => app.Api.GetPagesProjectsAsync("account-a"));
        Assert.Equal(status, error.StatusCode);
        Assert.Single(await app.Api.GetPagesProjectsAsync("account-a"));
        Assert.True(app.Auth.IsAuthenticated);
        Assert.Equal(0, app.Wrangler.RefreshCalls);
    }

    [Fact]
    public async Task NetworkFailureDoesNotInvalidateCredentials()
    {
        using var app = new AppTestHarness();
        app.Cloudflare.ThrowNext("accounts", new HttpRequestException("Simulated offline connection."));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => app.Api.GetAccountsAsync());

        Assert.Equal("Simulated offline connection.", error.Message);
        Assert.True(app.Auth.IsAuthenticated);
        Assert.Single(await app.Api.GetAccountsAsync());
        Assert.Equal(0, app.Wrangler.RefreshCalls);
    }

    [Fact]
    public async Task MalformedPayloadIsParsedByTheRealApiClientNotHiddenByTheMock()
    {
        using var app = new AppTestHarness();
        app.Cloudflare.RespondNext("accounts", "<html>Gateway error</html>");

        await Assert.ThrowsAsync<JsonException>(() => app.Api.GetAccountsAsync());
        Assert.True(app.Auth.IsAuthenticated);
    }

    [Fact]
    public async Task DelayedHttpResponseCanBeCancelledWithoutSleepsOrNetwork()
    {
        using var app = new AppTestHarness();
        using var client = app.Cloudflare.CreateClient();
        var api = new CloudflareApiService(app.Auth, client);
        using var pause = app.Cloudflare.PauseNextRequest("accounts");
        var pending = api.GetAccountsAsync();
        await pause.WaitForStartAsync();
        Assert.False(pending.IsCompleted);

        client.CancelPendingRequests();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(app.Auth.IsAuthenticated);
    }
}
