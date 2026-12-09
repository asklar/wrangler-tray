using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WranglerTray.Models;
using WranglerTray.Services;

namespace WranglerTray.ViewModels;

public partial class DeploymentListViewModel : ObservableObject
{
    private readonly DeploymentMonitorService _monitorService;
    private readonly Action<AppSettings> _saveSettings;
    private readonly AppSettings _settings;
    private List<Deployment> _allDeployments = [];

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
    private bool _isAuthenticated;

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
        _saveSettings = saveSettings;
        _settings = settings;
        IsAuthenticated = authService.IsAuthenticated;
        IsLoading = monitorService.IsPolling;

        monitorService.DeploymentsUpdated += (_, deployments) =>
        {
            dispatch(() =>
            {
                if (!ReferenceEquals(deployments, monitorService.CurrentDeployments)) return;
                UpdateDeployments(deployments);
                LastCheckedText = monitorService.LastChecked?.ToLocalTime().ToString("HH:mm:ss") ?? "Never";
                ErrorMessage = monitorService.LastError;
            });
        };

        monitorService.PollingStateChanged += (_, _) =>
        {
            dispatch(() => IsLoading = monitorService.IsPolling);
        };

        monitorService.ErrorOccurred += (_, _) =>
        {
            dispatch(() => ErrorMessage = monitorService.LastError);
        };

        monitorService.MonitoringReset += (_, _) => dispatch(() =>
        {
            UpdateDeployments(monitorService.CurrentDeployments);
            LastCheckedText = monitorService.LastChecked?.ToLocalTime().ToString("HH:mm:ss") ?? "Never";
            ErrorMessage = monitorService.LastError;
            IsLoading = monitorService.IsPolling;
        });

        authService.AuthStateChanged += (_, _) =>
        {
            dispatch(() =>
                IsAuthenticated = authService.IsAuthenticated);
        };

        // Load existing data
        if (monitorService.CurrentDeployments.Count > 0)
        {
            UpdateDeployments(monitorService.CurrentDeployments);
            LastCheckedText = monitorService.LastChecked?.ToLocalTime().ToString("HH:mm:ss") ?? "Never";
        }
        ErrorMessage = monitorService.LastError;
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

    [RelayCommand]
    private void OpenSettings()
    {
        OpenSettingsRequested?.Invoke(this, EventArgs.Empty);
    }
}
