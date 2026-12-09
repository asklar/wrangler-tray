using WranglerTray.Models;
using WranglerTray.Tests.Mocks;
using WranglerTray.ViewModels;
using Xunit;

namespace WranglerTray.Tests;

public sealed class SettingsAuthenticationTests
{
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
        using var vm = new SettingsViewModel(app.Auth, app.Api, app.Monitor, app.Settings, dispatch, _ => saves++);
        await vm.LoginCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("Callback port is in use", vm.AuthStatusText);
        Assert.False(vm.IsBusy);
        Assert.False(vm.IsAuthenticated);
        Assert.Equal(0, saves);
        Assert.Empty(app.Cloudflare.Requests);
        Assert.False(File.Exists(app.OAuth.OAuthPath));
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
        using var vm = new SettingsViewModel(app.Auth, app.Api, app.Monitor, app.Settings, dispatch, _ => saves++);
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
    });
}
