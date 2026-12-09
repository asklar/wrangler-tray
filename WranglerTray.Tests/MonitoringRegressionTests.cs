using System.Net;
using System.Text.Json.Nodes;
using WranglerTray.Models;
using WranglerTray.Tests.Mocks;
using WranglerTray.ViewModels;
using Xunit;

namespace WranglerTray.Tests;

[Trait("Category", "MonitoringRegression")]
public sealed class MonitoringRegressionTests
{
    private const string Workers = "accounts/account-a/workers/scripts";
    private const string WorkerDeployments = Workers + "/worker-a/deployments";
    private const string Projects = "accounts/account-a/pages/projects";
    private const string PagesDeployments = Projects + "/site-a/deployments";

    [Theory]
    [InlineData(Projects)]
    [InlineData(PagesDeployments)]
    public async Task TemporaryPagesFailureRetainsLastGoodRowsWhileWorkersUpdate(string failedEndpoint)
    {
        using var app = new AppTestHarness();
        await app.Monitor.PollAsync();
        AddWorkerDeployment(app, "worker-deployment-b");
        app.Cloudflare.FailNext(failedEndpoint, HttpStatusCode.ServiceUnavailable);

        await app.Monitor.PollAsync();

        AssertTemporaryPagesError(app);
        Assert.Contains(app.Monitor.CurrentDeployments, d => d.Id == "worker-worker-a-worker-deployment-b");
        var retained = Assert.Single(app.Monitor.CurrentDeployments, d => d.Type == DeploymentType.Pages);
        Assert.Equal("pages-site-a-pages-deployment-a", retained.Id);
        Assert.Equal(DeploymentStatus.Active, retained.Status);
    }

    [Fact]
    public async Task FailedPagesProjectDoesNotPreventHealthyPagesProjectFromUpdating()
    {
        using var app = new AppTestHarness();
        AddSecondPagesProject(app);
        await app.Monitor.PollAsync();
        app.Cloudflare.SetPagesDeploymentStatus("account-a", "site-b", "pages-deployment-b", "success");
        app.Cloudflare.FailNext(PagesDeployments, HttpStatusCode.ServiceUnavailable);

        await app.Monitor.PollAsync();

        AssertTemporaryPagesError(app);
        var healthy = Assert.Single(app.Monitor.CurrentDeployments, d => d.ProjectName == "site-b");
        Assert.Equal(DeploymentStatus.Success, healthy.Status);
        Assert.Contains(app.Notifications, toast => toast.Contains("site-b") && toast.Contains("Success"));
    }

    [Fact]
    public async Task PagesRecoveryPublishesLatestDeploymentStatus()
    {
        using var app = new AppTestHarness();
        await PollThroughPagesOutageAndRecovery(app);

        var recovered = Assert.Single(app.Monitor.CurrentDeployments, d => d.Type == DeploymentType.Pages);
        Assert.Equal("pages-site-a-pages-deployment-a", recovered.Id);
        Assert.Equal(DeploymentStatus.Success, recovered.Status);
        Assert.Single(app.Errors);
    }

    [Fact]
    public async Task PagesRecoveryNotifiesCompletionExactlyOnceWhenNewDeploymentToastsAreOff()
    {
        using var app = new AppTestHarness();
        await PollThroughPagesOutageAndRecovery(app);
        int notificationsAfterRecovery = app.Notifications.Count;
        await app.Monitor.PollAsync();

        Assert.Equal(1, notificationsAfterRecovery);
        string toast = Assert.Single(app.Notifications);
        Assert.Contains("site-a", toast);
        Assert.Contains("Success", toast);
    }

    [Theory]
    [InlineData("logout")]
    [InlineData("stop")]
    [InlineData("account-switch")]
    public async Task InvalidatedInFlightPollCannotPublishOrNotify(string invalidation)
    {
        using var app = new AppTestHarness();
        await app.Monitor.PollAsync();
        app.Cloudflare.SetPagesDeploymentStatus("account-a", "site-a", "pages-deployment-a", "success");
        int publications = 0;
        app.Monitor.DeploymentsUpdated += (_, _) => publications++;
        using var pause = app.Cloudflare.PauseNextRequest(PagesDeployments);
        var pending = app.Monitor.PollAsync();
        await pause.WaitForStartAsync();
        Assert.False(pending.IsCompleted);

        // These are the auth/monitor/settings operations used by SettingsViewModel.
        switch (invalidation)
        {
            case "logout":
                app.Auth.Logout();
                app.Monitor.Stop();
                app.Settings.AuthMode = AuthMode.None;
                app.Settings.SelectedAccountId = null;
                break;
            case "stop":
                app.Monitor.Stop();
                break;
            case "account-switch":
                app.Settings.SelectedAccountId = "account-b";
                app.Cloudflare.SetResult("accounts/account-b/workers/scripts", new JsonArray());
                app.Cloudflare.SetResult("accounts/account-b/pages/projects", new JsonArray());
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(invalidation));
        }

        pause.Release();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(app.Errors);
        Assert.Multiple(
            () => Assert.Equal(0, publications),
            () => Assert.Empty(app.Notifications),
            () => Assert.DoesNotContain(app.Monitor.CurrentDeployments,
                d => d.Id == "pages-site-a-pages-deployment-a" && d.Status == DeploymentStatus.Success));

        if (invalidation == "account-switch")
        {
            await app.Monitor.PollAsync();
            Assert.Empty(app.Monitor.CurrentDeployments);
            Assert.Empty(app.Notifications);
        }
    }

    [Theory]
    [InlineData("worker", "success", true, false)]
    [InlineData("worker", "success", false, false)]
    [InlineData("pages", "success", true, false)]
    [InlineData("pages", "success", false, false)]
    [InlineData("pages", "failure", true, false)]
    [InlineData("pages", "failure", false, false)]
    [InlineData("worker", "success", true, true)]
    [InlineData("worker", "success", false, true)]
    [InlineData("pages", "success", true, true)]
    [InlineData("pages", "success", false, true)]
    [InlineData("pages", "failure", true, true)]
    [InlineData("pages", "failure", false, true)]
    public async Task NewlyDiscoveredTerminalDeploymentHonorsOutcomePreference(
        string kind, string status, bool notifyOutcome, bool initiallyEmpty)
    {
        using var app = new AppTestHarness();
        app.Settings.NotifyOnNewDeployment = false;
        app.Settings.NotifyOnSuccess = status == "success" ? notifyOutcome : !notifyOutcome;
        app.Settings.NotifyOnFailure = status == "failure" ? notifyOutcome : !notifyOutcome;
        var workers = app.Cloudflare.GetResult(Workers);
        var projects = app.Cloudflare.GetResult(Projects);
        if (initiallyEmpty)
        {
            app.Cloudflare.SetResult(Workers, new JsonArray());
            app.Cloudflare.SetResult(Projects, new JsonArray());
        }
        await app.Monitor.PollAsync();
        Assert.Empty(app.Notifications);
        Assert.Equal(initiallyEmpty ? 0 : 2, app.Monitor.CurrentDeployments.Count);

        if (kind == "worker")
        {
            app.Cloudflare.SetResult(Workers, workers);
            AddWorkerDeployment(app, "worker-deployment-b", replace: initiallyEmpty);
        }
        else
        {
            app.Cloudflare.SetResult(Projects, projects);
            var pages = app.Cloudflare.GetResult(PagesDeployments).AsArray();
            var deployment = pages[0]!.DeepClone();
            deployment["id"] = "pages-deployment-b";
            deployment["latest_stage"]!["status"] = status;
            if (initiallyEmpty) pages.Clear();
            pages.Add(deployment);
            app.Cloudflare.SetResult(PagesDeployments, pages);
        }

        await app.Monitor.PollAsync();

        var expectedStatus = status == "success" ? DeploymentStatus.Success : DeploymentStatus.Failure;
        string expectedId = kind == "worker" ? "worker-worker-a-worker-deployment-b" : "pages-site-a-pages-deployment-b";
        Assert.Equal(expectedStatus, Assert.Single(app.Monitor.CurrentDeployments, d => d.Id == expectedId).Status);
        Assert.Empty(app.Errors);
        int notificationsAfterDiscovery = app.Notifications.Count;
        await app.Monitor.PollAsync();
        Assert.Empty(app.Errors);
        Assert.Multiple(
            () => Assert.Equal(notifyOutcome ? 1 : 0, notificationsAfterDiscovery),
            () => Assert.Equal(notifyOutcome ? 1 : 0, app.Notifications.Count));
        if (notifyOutcome)
        {
            Assert.Contains(kind == "worker" ? "worker-a" : "site-a", Assert.Single(app.Notifications));
            Assert.Contains(expectedStatus.ToString(), Assert.Single(app.Notifications));
        }
    }

    [Fact]
    public Task PartialFailureRemainsVisibleAfterDeploymentPublication()
        => StaDispatcher.RunAsync(async dispatch =>
        {
            using var app = new AppTestHarness();
            var vm = CreateViewModel(app, dispatch);
            await app.Monitor.PollAsync();
            AddWorkerDeployment(app, "worker-deployment-b");
            string? errorAtEvent = null;
            app.Monitor.ErrorOccurred += (_, _) => errorAtEvent = vm.ErrorMessage;
            app.Cloudflare.FailNext(PagesDeployments, HttpStatusCode.ServiceUnavailable);

            await vm.RefreshCommand.ExecuteAsync(null);

            Assert.False(vm.IsLoading);
            Assert.Contains(vm.Deployments, d => d.Id == "worker-worker-a-worker-deployment-b");
            Assert.NotNull(errorAtEvent);
            Assert.Contains("Pages API error", errorAtEvent);
            AssertTemporaryPagesError(app);
            Assert.Equal(errorAtEvent, vm.ErrorMessage);
        });

    [Fact]
    public Task SuccessfulRecoveryClearsVisibleError()
        => StaDispatcher.RunAsync(async dispatch =>
        {
            using var app = new AppTestHarness();
            var vm = CreateViewModel(app, dispatch);
            await app.Monitor.PollAsync();
            string? errorAtEvent = null;
            app.Monitor.ErrorOccurred += (_, _) => errorAtEvent = vm.ErrorMessage;
            app.Cloudflare.FailNext(PagesDeployments, HttpStatusCode.ServiceUnavailable);
            await vm.RefreshCommand.ExecuteAsync(null);
            Assert.NotNull(errorAtEvent);
            Assert.Contains("Pages API error", errorAtEvent);
            AssertTemporaryPagesError(app);
            Assert.False(vm.IsLoading);
            app.Cloudflare.SetPagesDeploymentStatus("account-a", "site-a", "pages-deployment-a", "success");

            await vm.RefreshCommand.ExecuteAsync(null);

            Assert.Null(vm.ErrorMessage);
            Assert.Equal(2, vm.Deployments.Count);
            Assert.Equal(DeploymentStatus.Success,
                Assert.Single(vm.Deployments, d => d.Type == DeploymentType.Pages).Status);
            Assert.NotEqual("Never", vm.LastCheckedText);
            Assert.False(vm.IsLoading);
        });

    private static DeploymentListViewModel CreateViewModel(AppTestHarness app, Action<Action> dispatch)
        => new(app.Monitor, app.Auth, app.Settings, dispatch,
            _ => throw new InvalidOperationException("This scenario must not save settings."));

    private static async Task PollThroughPagesOutageAndRecovery(AppTestHarness app)
    {
        await app.Monitor.PollAsync();
        Assert.Empty(app.Notifications);
        app.Cloudflare.FailNext(PagesDeployments, HttpStatusCode.ServiceUnavailable);
        await app.Monitor.PollAsync();
        AssertTemporaryPagesError(app);
        app.Cloudflare.SetPagesDeploymentStatus("account-a", "site-a", "pages-deployment-a", "success");
        await app.Monitor.PollAsync();
    }

    private static void AssertTemporaryPagesError(AppTestHarness app)
    {
        string error = Assert.Single(app.Errors);
        Assert.Contains("Pages API error", error);
        Assert.Contains("503", error);
    }

    private static void AddWorkerDeployment(AppTestHarness app, string id, bool replace = false)
    {
        var result = app.Cloudflare.GetResult(WorkerDeployments);
        var items = result["items"]!.AsArray();
        var deployment = items[0]!.DeepClone();
        deployment["id"] = id;
        if (replace) items.Clear();
        items.Add(deployment);
        app.Cloudflare.SetResult(WorkerDeployments, result);
    }

    private static void AddSecondPagesProject(AppTestHarness app)
    {
        var projects = app.Cloudflare.GetResult(Projects).AsArray();
        projects.Add(new JsonObject { ["name"] = "site-b" });
        app.Cloudflare.SetResult(Projects, projects);
        var pages = app.Cloudflare.GetResult(PagesDeployments).AsArray();
        pages[0]!["id"] = "pages-deployment-b";
        pages[0]!["project_name"] = "site-b";
        app.Cloudflare.SetResult(Projects + "/site-b/deployments", pages);
    }
}
