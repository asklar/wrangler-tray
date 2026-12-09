using System.Net;
using System.Text.Json.Nodes;
using WranglerTray.Models;
using WranglerTray.Tests.Mocks;
using WranglerTray.ViewModels;
using Xunit;

namespace WranglerTray.Tests;

[Trait("Category", "MonitoringRegression")]
public sealed class MonitoringRecoveryTests
{
    [Fact]
    public async Task ExplicitlySelectingAnInaccessibleAccountDoesNotSilentlyPollADifferentAccount()
    {
        using var app = new AppTestHarness();
        await app.Monitor.PollAsync();
        app.Settings.SelectedAccountId = "inaccessible-account";
        int requestsBefore = app.Cloudflare.Requests.Count;

        await app.Monitor.PollAsync();

        Assert.Empty(app.Monitor.CurrentDeployments);
        Assert.Contains("no longer accessible", Assert.Single(app.Errors));
        Assert.All(app.Cloudflare.Requests.Skip(requestsBefore), request => Assert.Equal("accounts", request.Path));
        Assert.Empty(app.Notifications);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavedAccountOnALaterPageIsValidatedAndCachedForSubsequentPolls(bool missingTotalPages)
    {
        using var app = new AppTestHarness();
        app.Settings.SelectedAccountId = "account-a";
        var accounts = new JsonArray();
        for (int i = 0; i < 50; i++)
            accounts.Add(new JsonObject { ["id"] = $"other-{i}", ["name"] = $"Other {i}" });
        accounts.Add(app.Cloudflare.GetResult("accounts")[0]!.DeepClone());
        app.Cloudflare.SetResult("accounts", accounts);
        if (missingTotalPages)
            app.Cloudflare.RespondNext("accounts", new JsonObject
            {
                ["success"] = true,
                ["result"] = new JsonArray(accounts.Take(50).Select(account => account!.DeepClone()).ToArray()),
                ["result_info"] = new JsonObject { ["page"] = 1, ["per_page"] = 50, ["total_count"] = 51 }
            }.ToJsonString());

        await app.Monitor.PollAsync();
        await app.Monitor.PollAsync();

        Assert.Equal(2, app.Monitor.CurrentDeployments.Count);
        Assert.All(app.Monitor.CurrentDeployments, deployment => Assert.Contains("/account-a/", deployment.DashboardUrl));
        Assert.Equal(2, app.Cloudflare.Requests.Count(request => request.Path == "accounts"));
        Assert.Contains(app.Cloudflare.Requests, request => request.Path == "accounts" && request.Query.Contains("page=2"));
        Assert.Empty(app.Errors);
    }

    private const string Workers = "accounts/account-a/workers/scripts";
    private const string WorkerDeployments = Workers + "/worker-a/deployments";
    private const string Projects = "accounts/account-a/pages/projects";
    private const string PagesDeployments = Projects + "/site-a/deployments";

    [Theory]
    [InlineData(Projects)]
    [InlineData(PagesDeployments)]
    public async Task FirstLoadRecoveryDoesNotReplayHistoricalCompletion(string failedEndpoint)
    {
        using var app = new AppTestHarness();
        app.Settings.NotifyOnNewDeployment = true;
        app.Cloudflare.SetPagesDeploymentStatus("account-a", "site-a", "pages-deployment-a", "success");
        app.Cloudflare.FailNext(failedEndpoint, HttpStatusCode.ServiceUnavailable);
        await app.Monitor.PollAsync();
        Assert.Contains("503", Assert.Single(app.Errors));
        Assert.NotNull(app.Monitor.LastError);
        Assert.Empty(app.Notifications);

        await app.Monitor.PollAsync();
        await app.Monitor.PollAsync();

        Assert.Equal(DeploymentStatus.Success,
            Assert.Single(app.Monitor.CurrentDeployments, d => d.Type == DeploymentType.Pages).Status);
        Assert.Null(app.Monitor.LastError);
        Assert.Empty(app.Notifications);
    }

    [Fact]
    public async Task AccountSwitchDoesNotCompareCollidingIdsOrReplayEitherAccountsHistory()
    {
        using var app = new AppTestHarness();
        CopyAccount(app, "account-b");
        app.Cloudflare.SetPagesDeploymentStatus("account-b", "site-a", "pages-deployment-a", "success");
        app.Settings.NotifyOnNewDeployment = true;
        await app.Monitor.PollAsync();

        app.Settings.SelectedAccountId = "account-b";
        Assert.Empty(app.Monitor.CurrentDeployments);
        await app.Monitor.PollAsync();
        Assert.All(app.Monitor.CurrentDeployments, d => Assert.Contains("/account-b/", d.DashboardUrl));
        Assert.Empty(app.Notifications);

        app.Cloudflare.SetPagesDeploymentStatus("account-b", "site-a", "pages-deployment-a", "failure");
        await app.Monitor.PollAsync();
        await app.Monitor.PollAsync();
        Assert.Contains("Failure", Assert.Single(app.Notifications));

        app.Settings.SelectedAccountId = "account-a";
        await app.Monitor.PollAsync();
        Assert.All(app.Monitor.CurrentDeployments, d => Assert.Contains("/account-a/", d.DashboardUrl));
        Assert.Equal(DeploymentStatus.Active,
            Assert.Single(app.Monitor.CurrentDeployments, d => d.Type == DeploymentType.Pages).Status);
        Assert.Single(app.Notifications);
        Assert.Empty(app.Errors);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OldPollFinishingCannotClearNewSessionsLoadingStateOrPublish(bool loginAgain)
        => StaDispatcher.RunAsync(async dispatch =>
        {
            using var app = new AppTestHarness();
            var vm = CreateViewModel(app, dispatch);
            await app.Monitor.PollAsync();
            CopyAccount(app, "account-b");
            app.Cloudflare.SetPagesDeploymentStatus("account-a", "site-a", "pages-deployment-a", "success");
            using var oldPause = app.Cloudflare.PauseNextRequest(PagesDeployments);
            var oldPoll = app.Monitor.PollAsync();
            await oldPause.WaitForStartAsync();

            if (loginAgain)
            {
                app.Auth.Logout();
                app.Monitor.Stop();
                app.Settings.SelectedAccountId = null;
                Assert.False(vm.IsAuthenticated);
                app.Cloudflare.AcceptToken("replacement-session");
                app.Auth.SetApiToken("replacement-session");
                Assert.True(vm.IsAuthenticated);
            }
            app.Settings.SelectedAccountId = "account-b";
            Assert.Empty(vm.Deployments);
            using var newPause = app.Cloudflare.PauseNextRequest(
                "accounts/account-b/pages/projects/site-a/deployments");
            var newPoll = app.Monitor.PollAsync();
            await newPause.WaitForStartAsync();
            Assert.True(vm.IsLoading);
            int publications = 0;
            app.Monitor.DeploymentsUpdated += (_, _) => publications++;

            oldPause.Release();
            await oldPoll.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(vm.IsLoading);
            Assert.True(app.Monitor.IsPolling);
            Assert.Empty(vm.Deployments);
            Assert.Empty(app.Notifications);
            Assert.Equal(0, publications);
            newPause.Release();
            await newPoll.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(vm.IsLoading);
            Assert.Equal(2, vm.Deployments.Count);
            Assert.All(vm.Deployments, d => Assert.Contains("/account-b/", d.DashboardUrl));
            Assert.Empty(app.Notifications);
            Assert.Empty(app.Errors);
            Assert.Equal(1, publications);
        });

    [Fact]
    public async Task AccountSelectedDuringDiscoveryCannotBeOverwrittenByItsOldResponse()
    {
        using var app = new AppTestHarness();
        CopyAccount(app, "account-b");
        using var pause = app.Cloudflare.PauseNextRequest("accounts");
        var oldPoll = app.Monitor.PollAsync();
        await pause.WaitForStartAsync();

        app.Settings.SelectedAccountId = "account-b";
        await app.Monitor.PollAsync();
        var selectedDeployments = app.Monitor.CurrentDeployments;
        Assert.Equal(2, selectedDeployments.Count);
        pause.Release();
        await oldPoll.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("account-b", app.Settings.SelectedAccountId);
        Assert.Same(selectedDeployments, app.Monitor.CurrentDeployments);
        Assert.All(selectedDeployments, d => Assert.Contains("/account-b/", d.DashboardUrl));
        Assert.Empty(app.Notifications);
        Assert.Empty(app.Errors);
    }

    [Fact]
    public async Task WorkerProjectFailureRetainsItsRowsWithoutBlockingOtherWorkers()
    {
        using var app = new AppTestHarness();
        var workers = app.Cloudflare.GetResult(Workers).AsArray();
        var worker = workers[0]!.DeepClone();
        worker["id"] = "worker-b";
        workers.Add(worker);
        app.Cloudflare.SetResult(Workers, workers);
        const string otherDeployments = Workers + "/worker-b/deployments";
        app.Cloudflare.SetResult(otherDeployments, app.Cloudflare.GetResult(WorkerDeployments));
        await app.Monitor.PollAsync();
        var deployments = app.Cloudflare.GetResult(otherDeployments);
        deployments["items"]![0]!["id"] = "new-worker-deployment";
        app.Cloudflare.SetResult(otherDeployments, deployments);
        app.Cloudflare.FailNext(WorkerDeployments, HttpStatusCode.ServiceUnavailable);

        await app.Monitor.PollAsync();

        Assert.Contains(app.Monitor.CurrentDeployments, d => d.Id == "worker-worker-a-worker-deployment-a");
        Assert.Contains(app.Monitor.CurrentDeployments, d => d.Id == "worker-worker-b-new-worker-deployment");
        Assert.Contains(app.Monitor.CurrentDeployments, d => d.Type == DeploymentType.Pages);
        Assert.Contains("worker-b", Assert.Single(app.Notifications));
        Assert.Contains("503", Assert.Single(app.Errors));
    }

    [Fact]
    public Task ErrorsSurviveOpeningAndFilteringUntilEveryFailedCategoryRecovers()
        => StaDispatcher.RunAsync(async dispatch =>
        {
            using var app = new AppTestHarness();
            await app.Monitor.PollAsync();
            app.Cloudflare.FailNext(Workers, HttpStatusCode.ServiceUnavailable);
            app.Cloudflare.FailNext(PagesDeployments, HttpStatusCode.ServiceUnavailable);
            await app.Monitor.PollAsync();
            var vm = CreateViewModel(app, dispatch);
            Assert.Contains("Workers API error", vm.ErrorMessage);
            Assert.Contains("Pages API error", vm.ErrorMessage);
            Assert.Equal(2, vm.Deployments.Count);
            app.Monitor.RefreshView();
            Assert.Equal(app.Monitor.LastError, vm.ErrorMessage);

            app.Cloudflare.FailNext(PagesDeployments, HttpStatusCode.ServiceUnavailable);
            await vm.RefreshCommand.ExecuteAsync(null);

            Assert.Contains("Pages API error", vm.ErrorMessage);
            Assert.DoesNotContain("Workers API error", vm.ErrorMessage);
            Assert.Equal(2, vm.Deployments.Count);
            await vm.RefreshCommand.ExecuteAsync(null);
            Assert.Null(vm.ErrorMessage);
            Assert.Null(app.Monitor.LastError);
            Assert.False(vm.IsLoading);
            Assert.Empty(app.Notifications);
        });

    [Theory]
    [InlineData("success", true)]
    [InlineData("success", false)]
    [InlineData("failure", true)]
    [InlineData("failure", false)]
    public async Task NewDeploymentPreferenceCannotOverrideTerminalOutcomePreference(string status, bool notifyOutcome)
    {
        using var app = new AppTestHarness();
        app.Settings.NotifyOnNewDeployment = true;
        app.Settings.NotifyOnSuccess = status == "success" ? notifyOutcome : !notifyOutcome;
        app.Settings.NotifyOnFailure = status == "failure" ? notifyOutcome : !notifyOutcome;
        await app.Monitor.PollAsync();
        AddPagesDeployment(app, status);

        await app.Monitor.PollAsync();
        await app.Monitor.PollAsync();

        Assert.Equal(notifyOutcome ? 1 : 0, app.Notifications.Count);
        Assert.Empty(app.Errors);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewActiveDeploymentStillUsesNewDeploymentPreference(bool notifyNew)
    {
        using var app = new AppTestHarness();
        app.Settings.NotifyOnNewDeployment = notifyNew;
        await app.Monitor.PollAsync();
        AddPagesDeployment(app, "active");

        await app.Monitor.PollAsync();
        await app.Monitor.PollAsync();

        Assert.Equal(notifyNew ? 1 : 0, app.Notifications.Count);
        if (notifyNew) Assert.Contains("New deployment: site-a", Assert.Single(app.Notifications));
        Assert.Empty(app.Errors);
    }

    private static void CopyAccount(AppTestHarness app, string accountId)
    {
        var accounts = app.Cloudflare.GetResult("accounts").AsArray();
        var account = accounts[0]!.DeepClone();
        account["id"] = accountId;
        accounts.Add(account);
        app.Cloudflare.SetResult("accounts", accounts);
        foreach (var path in new[] { Workers, WorkerDeployments, Projects, PagesDeployments })
            app.Cloudflare.SetResult(path.Replace("account-a", accountId), app.Cloudflare.GetResult(path));
    }

    private static void AddPagesDeployment(AppTestHarness app, string status)
    {
        var pages = app.Cloudflare.GetResult(PagesDeployments).AsArray();
        var deployment = pages[0]!.DeepClone();
        deployment["id"] = "pages-deployment-b";
        deployment["latest_stage"]!["status"] = status;
        pages.Add(deployment);
        app.Cloudflare.SetResult(PagesDeployments, pages);
    }

    private static DeploymentListViewModel CreateViewModel(AppTestHarness app, Action<Action> dispatch)
        => new(app.Monitor, app.Auth, app.Settings, dispatch,
            _ => throw new InvalidOperationException("This scenario must not save settings."));
}
