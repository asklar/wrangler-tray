using System.Collections.ObjectModel;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WranglerTray.Models;
using WranglerTray.Services;

namespace WranglerTray.ViewModels;

public partial class SettingsViewModel : ObservableObject, IDisposable
{
    public AppUpdateViewModel? Updates { get; init; }

    public event EventHandler? SignInCompleted;

    private readonly CloudflareAuthService _authService;
    private readonly CloudflareApiService _apiService;
    private readonly DeploymentMonitorService _monitorService;
    private readonly AppSettings _settings;
    private readonly Action<Action> _dispatch;
    private readonly Action<AppSettings> _saveSettings;
    private bool _disposed;

    [ObservableProperty]
    private bool _isAuthenticated;

    [ObservableProperty]
    private string _authStatusText = "Not logged in";

    [ObservableProperty]
    private AuthMode _authMode;

    [ObservableProperty]
    private string _apiTokenInput = string.Empty;

    [ObservableProperty]
    private int _pollIntervalSeconds;

    [ObservableProperty]
    private bool _startWithWindows;

    [ObservableProperty]
    private bool _notifyOnSuccess;

    [ObservableProperty]
    private bool _notifyOnFailure;

    [ObservableProperty]
    private bool _notifyOnNewDeployment;

    [ObservableProperty]
    private bool _hideSkippedDeployments;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoginCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveApiTokenCommand))]
    [NotifyCanExecuteChangedFor(nameof(LogoutCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private ObservableCollection<CfAccount> _accounts = [];

    [ObservableProperty]
    private CfAccount? _selectedAccount;

    public SettingsViewModel(CloudflareAuthService authService, CloudflareApiService apiService,
        DeploymentMonitorService monitorService, SettingsService settingsService, AppSettings settings)
        : this(authService, apiService, monitorService, settings,
            action => System.Windows.Application.Current?.Dispatcher.Invoke(action), settingsService.Save)
    {
    }

    internal SettingsViewModel(CloudflareAuthService authService, CloudflareApiService apiService,
        DeploymentMonitorService monitorService, AppSettings settings, Action<Action> dispatch,
        Action<AppSettings> saveSettings)
    {
        _authService = authService;
        _apiService = apiService;
        _monitorService = monitorService;
        _settings = settings;
        _dispatch = dispatch;
        _saveSettings = saveSettings;
        _isAuthenticated = authService.IsAuthenticated;
        _authMode = authService.AuthMode;
        _authStatusText = _isAuthenticated ? "Signed in with Cloudflare" : "Not logged in";
        _pollIntervalSeconds = settings.PollIntervalSeconds;
        _startWithWindows = settings.StartWithWindows;
        _notifyOnSuccess = settings.NotifyOnSuccess;
        _notifyOnFailure = settings.NotifyOnFailure;
        _notifyOnNewDeployment = settings.NotifyOnNewDeployment;
        _hideSkippedDeployments = settings.HideSkippedDeployments;
        authService.AuthStateChanged += OnAuthStateChanged;
        if (authService.IsAuthenticated)
            _ = InitializeAuthenticatedAsync();
    }

    private bool CanAuthenticate() => !IsBusy && !_disposed;

    private void OnAuthStateChanged(object? sender, EventArgs e)
    {
        _dispatch(() =>
        {
            if (_disposed) return;
            IsAuthenticated = _authService.IsAuthenticated;
            AuthMode = _authService.AuthMode;
            AuthStatusText = IsAuthenticated ? "Signed in with Cloudflare" : "Not logged in";
            if (!IsAuthenticated)
            {
                Accounts.Clear();
                SelectedAccount = null;
            }
            else if (!IsBusy)
            {
                _ = InitializeAuthenticatedAsync();
            }
        });
    }

    private async Task InitializeAuthenticatedAsync()
    {
        int revision = _authService.SessionRevision;
        try
        {
            var email = await _apiService.GetUserEmailAsync();
            if (!IsCurrentSession(revision)) return;
            AuthStatusText = !string.IsNullOrEmpty(email) ? $"Logged in as {email}" :
                _authService.AuthMode == AuthMode.ApiToken ? "Signed in with an API token" : "Signed in with Cloudflare";
            var accounts = await _apiService.GetAccountsAsync();
            if (!IsCurrentSession(revision)) return;
            Accounts = new(accounts);
            SelectedAccount = accounts.FirstOrDefault(a => a.Id == _settings.SelectedAccountId) ?? accounts.FirstOrDefault();
            if (accounts.Count == 0)
                AuthStatusText = "Signed in, but no accessible Cloudflare accounts were found.";
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.IO.IOException or
            UnauthorizedAccessException or OperationCanceledException)
        {
            if (IsCurrentSession(revision))
                AuthStatusText = $"Could not load Cloudflare accounts: {ex.Message}";
        }
    }

    private bool IsCurrentSession(int revision)
        => !_disposed && _authService.IsAuthenticated && revision == _authService.SessionRevision;

    [RelayCommand(IncludeCancelCommand = true, CanExecute = nameof(CanAuthenticate))]
    private async Task LoginAsync(CancellationToken cancellationToken)
    {
        IsBusy = true;
        AuthStatusText = "Complete Cloudflare sign-in in your browser...";
        try
        {
            if (!await _authService.LoginAsync(cancellationToken))
            {
                if (!_disposed) AuthStatusText = "Sign-in was discarded because the session changed.";
                return;
            }
            _settings.AuthMode = AuthMode.CloudflareOAuth;
            _saveSettings(_settings);
            _monitorService.Start();
            if (!_disposed)
                SignInCompleted?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException)
        {
            if (!_disposed) AuthStatusText = "Sign-in cancelled.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or System.IO.IOException or
            UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or TimeoutException)
        {
            if (!_disposed) AuthStatusText = $"Sign-in failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
        if (!_disposed && _authService.IsAuthenticated)
            await InitializeAuthenticatedAsync();
    }

    [RelayCommand(CanExecute = nameof(CanAuthenticate))]
    private async Task SaveApiTokenAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(ApiTokenInput)) return;
        IsBusy = true;
        AuthStatusText = "Verifying API token...";
        string token = ApiTokenInput.Trim();
        int revision = _authService.SessionRevision;
        try
        {
            var accounts = await _apiService.GetAccountsForTokenAsync(token, cancellationToken);
            if (_disposed || revision != _authService.SessionRevision) return;
            cancellationToken.ThrowIfCancellationRequested();
            if (accounts.Count == 0)
                throw new InvalidOperationException("The token does not provide access to any Cloudflare accounts.");
            if (ApiTokenInput.Trim() != token)
            {
                AuthStatusText = "The token changed. Save it again to verify.";
                return;
            }
            _authService.SetApiToken(token);
            revision = _authService.SessionRevision;
            _settings.AuthMode = AuthMode.ApiToken;
            _settings.SelectedAccountId = accounts.FirstOrDefault(account => account.Id == _settings.SelectedAccountId)?.Id ?? accounts[0].Id;
            _saveSettings(_settings);
            ApiTokenInput = string.Empty;
            _monitorService.Start();
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or System.IO.IOException or
            UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or OperationCanceledException)
        {
            if (!_disposed && revision == _authService.SessionRevision)
                AuthStatusText = $"Could not verify the API token: {ex.Message}";
            return;
        }
        finally
        {
            IsBusy = false;
        }
        await InitializeAuthenticatedAsync();
    }

    [RelayCommand(CanExecute = nameof(CanAuthenticate))]
    private async Task LogoutAsync()
    {
        IsBusy = true;
        var logout = _authService.LogoutAsync();
        int revision = _authService.SessionRevision;
        string? cleanupError = null;
        try
        {
            try
            {
                _monitorService.Stop();
                _settings.AuthMode = AuthMode.None;
                _settings.SelectedAccountId = null;
                Accounts.Clear();
                SelectedAccount = null;
                _saveSettings(_settings);
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            {
                cleanupError = $"Could not save signed-out settings: {ex.Message}";
            }
            try
            {
                await logout;
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or System.IO.IOException or
                UnauthorizedAccessException or OperationCanceledException)
            {
                cleanupError = $"{cleanupError} Cloudflare access may need revoking under Connected Applications: {ex.Message}".Trim();
            }
            if (!_disposed && revision == _authService.SessionRevision)
                AuthStatusText = cleanupError == null ? "Not logged in" : $"Signed out. {cleanupError}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    partial void OnSelectedAccountChanged(CfAccount? value)
    {
        if (value == null) return;
        _settings.SelectedAccountId = value.Id;
        _saveSettings(_settings);
    }

    partial void OnPollIntervalSecondsChanged(int value)
    {
        _settings.PollIntervalSeconds = value;
        _monitorService.UpdateInterval(value);
        _saveSettings(_settings);
    }

    partial void OnNotifyOnSuccessChanged(bool value)
    {
        _settings.NotifyOnSuccess = value;
        _saveSettings(_settings);
    }

    partial void OnNotifyOnFailureChanged(bool value)
    {
        _settings.NotifyOnFailure = value;
        _saveSettings(_settings);
    }

    partial void OnNotifyOnNewDeploymentChanged(bool value)
    {
        _settings.NotifyOnNewDeployment = value;
        _saveSettings(_settings);
    }

    partial void OnHideSkippedDeploymentsChanged(bool value)
    {
        _settings.HideSkippedDeployments = value;
        _saveSettings(_settings);
        _monitorService.RefreshView();
    }

    partial void OnStartWithWindowsChanged(bool value)
    {
        _settings.StartWithWindows = value;
        _saveSettings(_settings);
        SetStartupRegistry(value);
    }

    private static void SetStartupRegistry(bool enable)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true);
            if (key == null) return;
            if (enable)
            {
                if (Environment.ProcessPath is { } exePath)
                    key.SetValue("WranglerTray", $"\"{exePath}\"");
            }
            else
            {
                key.DeleteValue("WranglerTray", false);
            }
        }
        catch { }
    }

    public void Dispose()
    {
        _disposed = true;
        LoginCommand.Cancel();
        SaveApiTokenCommand.Cancel();
        _authService.AuthStateChanged -= OnAuthStateChanged;
    }
}
