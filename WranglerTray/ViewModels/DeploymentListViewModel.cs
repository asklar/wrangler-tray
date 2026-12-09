using System.Collections.ObjectModel;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WranglerTray.Models;
using WranglerTray.Services;

namespace WranglerTray.ViewModels;

public partial class DeploymentListViewModel : ObservableObject, IDisposable
{
    private readonly DeploymentMonitorService _monitorService;
    private readonly CloudflareAuthService _authService;
    private readonly Action<Action> _dispatch;
    private readonly Action<AppSettings> _saveSettings;
    private readonly AppSettings _settings;
    private List<Deployment> _allDeployments = [];
    private bool _disposed;

    [ObservableProperty]
    private ObservableCollection<Deployment> _deployments = [];

    [ObservableProperty]
    private ObservableCollection<string> _projectNames = [];

    [ObservableProperty]
    private bool _isPinned;

    [ObservableProperty]
    private string _selectedProject = "All";

    [ObservableProperty]
    private string _lastCheckedText = "Never";

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignInCommand))]
    private bool _isAuthenticated;

    [ObservableProperty]
    private string? _signInError;

    public DeploymentListViewModel(
        DeploymentMonitorService monitorService,
        CloudflareAuthService authService,
        SettingsService settingsService,
        AppSettings settings)
        : this(monitorService, authService, settings,
            action => System.Windows.Application.Current?.Dispatcher.Invoke(action),
            settingsService.Save)
    {
    }

    internal DeploymentListViewModel(
        DeploymentMonitorService monitorService,
        CloudflareAuthService authService,
        AppSettings settings,
        Action<Action> dispatch,
        Action<AppSettings> saveSettings)
    {
        _monitorService = monitorService;
        _authService = authService;
        _dispatch = dispatch;
        _saveSettings = saveSettings;
        _settings = settings;
        IsAuthenticated = authService.IsAuthenticated;
        IsLoading = monitorService.IsPolling;

        monitorService.DeploymentsUpdated += OnDeploymentsUpdated;
        monitorService.PollingStateChanged += OnPollingStateChanged;
        monitorService.ErrorOccurred += OnErrorOccurred;
        monitorService.MonitoringReset += OnMonitoringReset;
        authService.AuthStateChanged += OnAuthStateChanged;

        // Load existing data
        if (monitorService.CurrentDeployments.Count > 0)
        {
            UpdateDeployments(monitorService.CurrentDeployments);
            LastCheckedText = monitorService.LastChecked?.ToLocalTime().ToString("HH:mm:ss") ?? "Never";
        }
        ErrorMessage = monitorService.LastError;
    }

    private void OnDeploymentsUpdated(object? sender, List<Deployment> deployments)
        => _dispatch(() =>
        {
            if (_disposed || !ReferenceEquals(deployments, _monitorService.CurrentDeployments)) return;
            UpdateDeployments(deployments);
            LastCheckedText = _monitorService.LastChecked?.ToLocalTime().ToString("HH:mm:ss") ?? "Never";
            ErrorMessage = _monitorService.LastError;
        });

    private void OnPollingStateChanged(object? sender, bool isPolling)
        => _dispatch(() => { if (!_disposed) IsLoading = _monitorService.IsPolling; });

    private void OnErrorOccurred(object? sender, string error)
        => _dispatch(() => { if (!_disposed) ErrorMessage = _monitorService.LastError; });

    private void OnMonitoringReset(object? sender, EventArgs e)
        => _dispatch(() =>
        {
            if (_disposed) return;
            UpdateDeployments(_monitorService.CurrentDeployments);
            LastCheckedText = _monitorService.LastChecked?.ToLocalTime().ToString("HH:mm:ss") ?? "Never";
            ErrorMessage = _monitorService.LastError;
            IsLoading = _monitorService.IsPolling;
        });

    private void OnAuthStateChanged(object? sender, EventArgs e)
        => _dispatch(() =>
        {
            if (_disposed) return;
            IsAuthenticated = _authService.IsAuthenticated;
            SignInError = null;
        });

    private bool CanSignIn() => !IsAuthenticated && !_disposed;

    [RelayCommand(IncludeCancelCommand = true, CanExecute = nameof(CanSignIn))]
    private async Task SignInAsync(CancellationToken cancellationToken)
    {
        SignInError = null;
        try
        {
            if (!await _authService.LoginAsync(cancellationToken)) return;
            _settings.AuthMode = AuthMode.CloudflareOAuth;
            _saveSettings(_settings);
            _monitorService.Start();
            if (!_disposed)
                SignInCompleted?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException)
        {
            // Return to the sign-in action when the user cancels or closes the window.
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or System.IO.IOException or
            UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or TimeoutException)
        {
            if (!_disposed)
            {
                SignInError = $"Could not sign in: {ex.Message}";
                if (IsAuthenticated) ErrorMessage = SignInError;
            }
        }
    }

    private void UpdateDeployments(List<Deployment> deployments)
    {
        _allDeployments = deployments;

        var visible = VisibleDeployments();

        // Build project list from the visible (post-skip-filter) set so that
        // projects with only skipped deployments don't show empty tabs.
        var projects = visible
            .Select(d => d.ProjectName)
            .Distinct()
            .OrderBy(n => n)
            .ToList();

        var newNames = new List<string> { "All" };
        newNames.AddRange(projects);
        ProjectNames = new ObservableCollection<string>(newNames);

        // Restore last selected project, or stay on current
        if (!string.IsNullOrEmpty(_settings.LastSelectedProject) &&
            newNames.Contains(_settings.LastSelectedProject) &&
            SelectedProject == "All")
        {
            SelectedProject = _settings.LastSelectedProject;
        }
        else if (!newNames.Contains(SelectedProject))
        {
            SelectedProject = "All";
        }

        ApplyFilter();
    }

    private IEnumerable<Deployment> VisibleDeployments()
        => _settings.HideSkippedDeployments
            ? _allDeployments.Where(d => d.Status != DeploymentStatus.Skipped)
            : _allDeployments;

    partial void OnSelectedProjectChanged(string value)
    {
        _settings.LastSelectedProject = value;
        _saveSettings(_settings);
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var visible = VisibleDeployments();
        var filtered = SelectedProject == "All"
            ? visible.ToList()
            : visible.Where(d => d.ProjectName == SelectedProject).ToList();

        Deployments = new ObservableCollection<Deployment>(filtered);
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        await _monitorService.PollAsync();
    }

    [RelayCommand]
    private static void OpenDeployment(Deployment? deployment)
    {
        var url = deployment?.DashboardUrl;
        if (string.IsNullOrEmpty(url)) return;
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url)
        {
            UseShellExecute = true
        });
    }

    [RelayCommand]
    private static void Exit()
    {
        System.Windows.Application.Current?.Shutdown();
    }

    public event EventHandler? OpenSettingsRequested;
    public event EventHandler? SignInCompleted;

    [RelayCommand]
    private void OpenSettings()
    {
        OpenSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        _disposed = true;
        SignInCommand.Cancel();
        _monitorService.DeploymentsUpdated -= OnDeploymentsUpdated;
        _monitorService.PollingStateChanged -= OnPollingStateChanged;
        _monitorService.ErrorOccurred -= OnErrorOccurred;
        _monitorService.MonitoringReset -= OnMonitoringReset;
        _authService.AuthStateChanged -= OnAuthStateChanged;
    }
}
