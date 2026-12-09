using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Net;
using WranglerTray.Models;
using WranglerTray.Tests.Mocks;
using WranglerTray.ViewModels;
using WranglerTray.Views;
using Xunit;

namespace WranglerTray.Tests;

public sealed class DeploymentSignInTests
{
    [Theory]
    [InlineData("account-a")]
    [InlineData("previous-account")]
    public Task SignInUsesAnAccessibleAccountEvenWhenTheSavedSelectionBelongsToAnOldIdentity(string savedAccount)
        => StaDispatcher.RunAsync(async dispatch =>
        {
            using var app = new AppTestHarness(loggedIn: false);
            app.Settings.SelectedAccountId = savedAccount;
            app.Cloudflare.AcceptToken(app.OAuth.LoginAccessToken);
            app.Cloudflare.FailNext("accounts/previous-account/workers/scripts", HttpStatusCode.Forbidden);
            app.Cloudflare.FailNext("accounts/previous-account/pages/projects", HttpStatusCode.Forbidden);
            using var vm = new DeploymentListViewModel(app.Monitor, app.Auth, app.Settings, dispatch, _ => { });
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool started = false;
            app.Monitor.PollingStateChanged += (_, _) =>
            {
                if (app.Monitor.IsPolling) started = true;
                else if (started) finished.TrySetResult();
            };

            await vm.SignInCommand.ExecuteAsync(null);
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(vm.IsAuthenticated);
            Assert.Equal(2, vm.Deployments.Count);
            Assert.All(vm.Deployments, deployment => Assert.Contains("/account-a/", deployment.DashboardUrl));
            Assert.Contains(app.Cloudflare.Requests, request => request.Path == "accounts");
            Assert.DoesNotContain(app.Cloudflare.Requests, request => request.Path.StartsWith("accounts/previous-account/"));
            Assert.Empty(app.Errors);
        });

    [Fact]
    public Task SignedOutWindowSignsInDirectlyAndSwitchesToDeploymentsWithoutOpeningSettings()
        => StaDispatcher.RunAsync(async dispatch =>
        {
            using var app = new AppTestHarness(loggedIn: false);
            app.Cloudflare.AcceptToken(app.OAuth.LoginAccessToken);
            int saves = 0;
            int settingsRequests = 0;
            int signInCompletions = 0;
            using var vm = new DeploymentListViewModel(app.Monitor, app.Auth, app.Settings, dispatch, _ => saves++);
            vm.OpenSettingsRequested += (_, _) => settingsRequests++;
            vm.SignInCompleted += (_, _) => signInCompletions++;
            var window = new DeploymentListWindow(vm);
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var panel = Assert.IsType<StackPanel>(window.FindName("SignedOutPanel"));
                var button = Assert.IsType<Button>(window.FindName("SignInButton"));
                var list = Assert.IsType<ListBox>(window.FindName("DeploymentList"));
                Assert.Equal(Visibility.Visible, panel.Visibility);
                Assert.Equal(Visibility.Collapsed, list.Visibility);
                Assert.Same(vm.SignInCommand, button.Command);
                Assert.True(button.Command.CanExecute(null));

                var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                bool startedPolling = false;
                app.Monitor.PollingStateChanged += (_, _) =>
                {
                    if (app.Monitor.IsPolling) startedPolling = true;
                    else if (startedPolling) finished.TrySetResult();
                };
                await vm.SignInCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5));
                await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

                Assert.True(vm.IsAuthenticated);
                Assert.Equal(AuthMode.CloudflareOAuth, app.Settings.AuthMode);
                Assert.Equal(1, saves);
                Assert.Equal(0, settingsRequests);
                Assert.Equal(1, app.OAuth.LoginCalls);
                Assert.Equal(1, signInCompletions);
                Assert.Equal(2, vm.Deployments.Count);
                Assert.Equal(Visibility.Collapsed, panel.Visibility);
                Assert.Equal(Visibility.Visible, list.Visibility);
                Assert.False(button.Command.CanExecute(null));

                app.Auth.Logout();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Equal(Visibility.Visible, panel.Visibility);
                Assert.Equal(Visibility.Collapsed, list.Visibility);
                Assert.True(button.Command.CanExecute(null));
                Assert.Equal(1, signInCompletions);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task SignInFailureIsVisibleInTheDeploymentWindowAndCanBeRetried()
        => StaDispatcher.RunAsync(async dispatch =>
        {
            using var app = new AppTestHarness(loggedIn: false);
            app.OAuth.OnAuthorize = (_, _, _) => throw new InvalidOperationException("The sign-in connection is unavailable.");
            int saves = 0;
            int signInCompletions = 0;
            using var vm = new DeploymentListViewModel(app.Monitor, app.Auth, app.Settings, dispatch, _ => saves++);
            vm.SignInCompleted += (_, _) => signInCompletions++;
            await vm.SignInCommand.ExecuteAsync(null);
            Assert.Contains("The sign-in connection is unavailable", vm.SignInError);
            Assert.False(vm.IsAuthenticated);
            Assert.False(vm.SignInCommand.IsRunning);
            Assert.True(vm.SignInCommand.CanExecute(null));
            Assert.Equal(0, saves);
            Assert.Empty(app.Cloudflare.Requests);
            Assert.Equal(0, signInCompletions);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CancellingOrClosingTheDeploymentWindowCancelsPendingSignIn(bool closeWindow)
        => StaDispatcher.RunAsync(async dispatch =>
        {
            using var app = new AppTestHarness(loggedIn: false);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var callback = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
            app.OAuth.OnAuthorize = (_, _, cancellation) =>
            {
                started.SetResult();
                return callback.Task.WaitAsync(cancellation);
            };
            using var vm = new DeploymentListViewModel(app.Monitor, app.Auth, app.Settings, dispatch,
                _ => throw new InvalidOperationException("Cancelled sign-in must not save settings."));
            int signInCompletions = 0;
            vm.SignInCompleted += (_, _) => signInCompletions++;
            var login = vm.SignInCommand.ExecuteAsync(null);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(vm.SignInCommand.IsRunning);
            if (closeWindow) vm.Dispose();
            else vm.SignInCancelCommand.Execute(null);
            await login.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(vm.SignInCommand.IsRunning);
            Assert.False(app.Auth.IsAuthenticated);
            Assert.Null(vm.SignInError);
            Assert.Empty(app.OAuth.Requests);
            Assert.False(File.Exists(app.OAuth.OAuthPath));
            Assert.Equal(0, signInCompletions);
        });

    [Fact]
    public Task BackgroundAuthenticationChangesDoNotRequestReopeningTheFlyout()
        => StaDispatcher.RunAsync(async dispatch =>
        {
            using var app = new AppTestHarness();
            using var vm = new DeploymentListViewModel(app.Monitor, app.Auth, app.Settings, dispatch, _ => { });
            int signInCompletions = 0;
            vm.SignInCompleted += (_, _) => signInCompletions++;

            await app.Auth.GetAccessTokenAsync("initial-token");
            app.Auth.TryRestoreAuth(app.Settings);
            app.Auth.SetApiToken("replacement-api-token");
            app.Auth.Logout();

            Assert.Equal(1, app.OAuth.RefreshCalls);
            Assert.Equal(0, signInCompletions);
        });
}
