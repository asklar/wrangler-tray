using WranglerTray.Models;
using WranglerTray.Tests.Mocks;
using WranglerTray.ViewModels;
using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace WranglerTray.Tests;

public sealed class SettingsAuthenticationTests
{
    [Fact]
    public Task BrowserSignInRequestsReopeningTheFlyoutOnceButBackgroundAuthDoesNot()
        => StaDispatcher.RunAsync(async dispatch =>
        {
            using var app = new AppTestHarness(loggedIn: false);
            app.Cloudflare.AcceptToken(app.OAuth.LoginAccessToken);
            using var vm = new SettingsViewModel(app.Auth, app.Api, app.Monitor, app.Settings, dispatch, _ => { });
            int signInCompletions = 0;
            vm.SignInCompleted += (_, _) =>
            {
                Assert.True(vm.IsAuthenticated);
                Assert.Equal(AuthMode.CloudflareOAuth, app.Settings.AuthMode);
                signInCompletions++;
            };

            await vm.LoginCommand.ExecuteAsync(null);
            Assert.Equal(1, signInCompletions);

            await app.Auth.GetAccessTokenAsync(app.OAuth.LoginAccessToken);
            app.Auth.TryRestoreAuth(app.Settings);
            app.Auth.SetApiToken("replacement-api-token");
            await vm.LogoutCommand.ExecuteAsync(null);

            Assert.Equal(1, app.OAuth.RefreshCalls);
            Assert.Equal(1, signInCompletions);
        });

    [Fact]
    public Task ApiTokenWithNoAccessibleAccountsIsNotCommitted()
        => StaDispatcher.RunAsync(async dispatch =>
        {
            using var app = new AppTestHarness(loggedIn: false);
            app.Cloudflare.AcceptToken("candidate-token");
            app.Cloudflare.SetResult("accounts", new JsonArray());
            using var vm = new SettingsViewModel(app.Auth, app.Api, app.Monitor, app.Settings, dispatch,
                _ => throw new InvalidOperationException("An unusable token must not save settings."));
            vm.ApiTokenInput = "candidate-token";
            await vm.SaveApiTokenCommand.ExecuteAsync(null);
            Assert.False(app.Auth.IsAuthenticated);
            Assert.False(File.Exists(app.OAuth.CredentialPath));
            Assert.Contains("does not provide access", vm.AuthStatusText);
            Assert.True(vm.SaveApiTokenCommand.CanExecute(null));
        });

    [Fact]
    public Task LateApiTokenVerificationCannotReplaceANewerSession()
        => StaDispatcher.RunAsync(async dispatch =>
        {
            using var app = new AppTestHarness(loggedIn: false);
            app.Cloudflare.AcceptToken("candidate-token");
            using var pause = app.Cloudflare.PauseNextRequest("accounts");
            int saves = 0;
            using var vm = new SettingsViewModel(app.Auth, app.Api, app.Monitor, app.Settings, dispatch, _ => saves++);
            vm.ApiTokenInput = "candidate-token";
            var submission = vm.SaveApiTokenCommand.ExecuteAsync(null);
            await pause.WaitForStartAsync();
            app.Auth.SetApiToken("replacement-token");
            app.Settings.AuthMode = AuthMode.ApiToken;
            app.Settings.SelectedAccountId = "replacement-account";
            pause.Release();
            await submission.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("replacement-token", await app.Auth.GetAccessTokenAsync());
            Assert.Equal("replacement-account", app.Settings.SelectedAccountId);
            Assert.Equal(0, saves);
            Assert.Equal("candidate-token", vm.ApiTokenInput);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FailedApiTokenVerificationRemainsSignedOutAndRetryable(bool networkFailure)
        => StaDispatcher.RunAsync(async dispatch =>
        {
            using var app = new AppTestHarness(loggedIn: false);
            app.Cloudflare.AcceptToken("candidate-token");
            if (networkFailure) app.Cloudflare.ThrowNext("accounts", new HttpRequestException("Simulated network outage."));
            else app.Cloudflare.FailNext("accounts", HttpStatusCode.ServiceUnavailable);
            int saves = 0;
            using var vm = new SettingsViewModel(app.Auth, app.Api, app.Monitor, app.Settings, dispatch, _ => saves++);
            vm.ApiTokenInput = "candidate-token";

            await vm.SaveApiTokenCommand.ExecuteAsync(null);

            Assert.False(vm.IsAuthenticated);
            Assert.False(app.Auth.IsAuthenticated);
            Assert.Equal(AuthMode.None, app.Settings.AuthMode);
            Assert.False(File.Exists(app.OAuth.CredentialPath));
            Assert.Equal(0, saves);
            Assert.Equal("candidate-token", vm.ApiTokenInput);
            Assert.Contains("Could not verify", vm.AuthStatusText);
            Assert.True(vm.SaveApiTokenCommand.CanExecute(null));
            Assert.Empty(app.OAuth.Requests);
        });

    [Fact]
    public Task ApiTokenIsNotCommittedUntilVerificationCompletes()
        => StaDispatcher.RunAsync(async dispatch =>
        {
            using var app = new AppTestHarness(loggedIn: false);
            app.Cloudflare.AcceptToken("candidate-token");
            using var pause = app.Cloudflare.PauseNextRequest("accounts");
            using var vm = new SettingsViewModel(app.Auth, app.Api, app.Monitor, app.Settings, dispatch, _ => { });
            vm.ApiTokenInput = "candidate-token";
            var submission = vm.SaveApiTokenCommand.ExecuteAsync(null);
            await pause.WaitForStartAsync();
            Assert.False(app.Auth.IsAuthenticated);
            Assert.False(File.Exists(app.OAuth.CredentialPath));

            pause.Release();
            await submission.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(app.Auth.IsAuthenticated);
            Assert.Equal(AuthMode.ApiToken, app.Settings.AuthMode);
            Assert.True(File.Exists(app.OAuth.CredentialPath));
            Assert.Empty(vm.ApiTokenInput);
        });

    [Fact]
    public Task ClosingSettingsDuringApiTokenVerificationDoesNotCreateASession()
        => StaDispatcher.RunAsync(async dispatch =>
        {
            using var app = new AppTestHarness(loggedIn: false);
            app.Cloudflare.AcceptToken("candidate-token");
            using var pause = app.Cloudflare.PauseNextRequest("accounts");
            int saves = 0;
            using var vm = new SettingsViewModel(app.Auth, app.Api, app.Monitor, app.Settings, dispatch, _ => saves++);
            vm.ApiTokenInput = "candidate-token";
            var submission = vm.SaveApiTokenCommand.ExecuteAsync(null);
            await pause.WaitForStartAsync();
            vm.Dispose();
            pause.Release();
            await submission.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(app.Auth.IsAuthenticated);
            Assert.Equal(AuthMode.None, app.Settings.AuthMode);
            Assert.False(File.Exists(app.OAuth.CredentialPath));
            Assert.Equal(0, saves);
        });

    [Fact]
    public Task LateLogoutRevocationCannotClearANewerSessionsSettings()
        => StaDispatcher.RunAsync(async dispatch =>
        {
            using var app = new AppTestHarness();
            using var vm = new SettingsViewModel(app.Auth, app.Api, app.Monitor, app.Settings, dispatch, _ => { });
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            app.OAuth.OnRevoke = () => { started.SetResult(); return complete.Task; };
            var logout = vm.LogoutCommand.ExecuteAsync(null);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(app.Auth.IsAuthenticated);
            Assert.Equal(AuthMode.None, app.Settings.AuthMode);
            app.Auth.SetApiToken("replacement-api-token");
            app.Settings.AuthMode = AuthMode.ApiToken;
            app.Settings.SelectedAccountId = "account-b";
            complete.SetResult();
            await logout.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(AuthMode.ApiToken, app.Auth.AuthMode);
            Assert.Equal(AuthMode.ApiToken, app.Settings.AuthMode);
            Assert.Equal("account-b", app.Settings.SelectedAccountId);
            Assert.True(vm.IsAuthenticated);
        });

    [Fact]
    public Task BrowserLoginFailureIsVisibleAndDoesNotSaveSettingsOrAuthenticate()
        => StaDispatcher.RunAsync(async dispatch =>
    {
        using var app = new AppTestHarness(loggedIn: false);
        app.OAuth.OnAuthorize = (_, _, _) => throw new InvalidOperationException("Callback port is in use.");
        int saves = 0;
        int signInCompletions = 0;
        using var vm = new SettingsViewModel(app.Auth, app.Api, app.Monitor, app.Settings, dispatch, _ => saves++);
        vm.SignInCompleted += (_, _) => signInCompletions++;
        await vm.LoginCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("Callback port is in use", vm.AuthStatusText);
        Assert.False(vm.IsBusy);
        Assert.False(vm.IsAuthenticated);
        Assert.Equal(0, saves);
        Assert.Empty(app.Cloudflare.Requests);
        Assert.False(File.Exists(app.OAuth.OAuthPath));
        Assert.Equal(0, signInCompletions);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CancellingSignInOrClosingSettingsDoesNotPersistAUserSession(bool closeWindow)
        => StaDispatcher.RunAsync(async dispatch =>
    {
        using var app = new AppTestHarness(loggedIn: false);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        app.OAuth.OnAuthorize = (_, _, cancellation) =>
        {
            started.SetResult();
            return never.Task.WaitAsync(cancellation);
        };
        int saves = 0;
        int signInCompletions = 0;
        using var vm = new SettingsViewModel(app.Auth, app.Api, app.Monitor, app.Settings, dispatch, _ => saves++);
        vm.SignInCompleted += (_, _) => signInCompletions++;
        var login = vm.LoginCommand.ExecuteAsync(null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (closeWindow) vm.Dispose();
        else vm.LoginCancelCommand.Execute(null);
        await login.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(vm.IsBusy);
        if (!closeWindow) Assert.Contains("cancelled", vm.AuthStatusText);
        Assert.False(app.Auth.IsAuthenticated);
        Assert.Equal(0, saves);
        Assert.Empty(app.OAuth.Requests);
        Assert.False(File.Exists(app.OAuth.OAuthPath));
        Assert.Equal(0, signInCompletions);
    });
}
