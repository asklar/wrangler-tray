using WranglerTray.Models;

namespace WranglerTray.Services;

public class DeploymentMonitorService : IDisposable
{
    private readonly CloudflareApiService _apiService;
    private readonly CloudflareAuthService _authService;
    private readonly NotificationService _notificationService;
    private readonly AppSettings _settings;
    private System.Timers.Timer? _timer;

    private readonly object _stateLock = new();
    private Dictionary<DeploymentType, Dictionary<string, DeploymentScope>> _categories = new();
    private PollContext? _activePoll;
    private string? _resolvedAccountId;
    private bool _allowAccountFallback = true;
    private bool _disposed;

    public event EventHandler<List<Deployment>>? DeploymentsUpdated;
    public event EventHandler<string>? ErrorOccurred;
    public event EventHandler<bool>? PollingStateChanged;
    public event EventHandler? MonitoringReset;

    public DateTime? LastChecked { get; private set; }
    public string? LastError { get; private set; }
    public bool IsPolling { get { lock (_stateLock) return _activePoll != null; } }
    public List<Deployment> CurrentDeployments { get; private set; } = [];

    public DeploymentMonitorService(
        CloudflareApiService apiService,
        CloudflareAuthService authService,
        NotificationService notificationService,
        AppSettings settings)
    {
        _apiService = apiService;
        _authService = authService;
        _notificationService = notificationService;
        _settings = settings;
        authService.AuthStateChanged += OnAuthStateChanged;
        settings.SelectedAccountChanged += OnSelectedAccountChanged;
    }

    public void Start()
    {
        if (_timer != null) return;
        _timer = new System.Timers.Timer(_settings.PollIntervalSeconds * 1000);
        _timer.Elapsed += async (_, _) => await PollAsync();
        _timer.Start();
        // Do an immediate poll
        _ = PollAsync();
    }

    public void Stop()
    {
        _timer?.Stop();
        _timer?.Dispose();
        _timer = null;
        Reset();
    }

    public void UpdateInterval(int seconds)
    {
        if (_timer != null)
            _timer.Interval = seconds * 1000;
    }

    /// <summary>
    /// Re-emit the current deployments so open views can re-apply their filters
    /// (e.g. after the "hide skipped" setting changes) without waiting for a poll.
    /// </summary>
    public void RefreshView() => DeploymentsUpdated?.Invoke(this, CurrentDeployments);

    public async Task PollAsync()
    {
        PollContext poll;
        string? accountId;
        bool allowAccountFallback;
        Dictionary<DeploymentType, Dictionary<string, DeploymentScope>> categories;
        lock (_stateLock)
        {
            if (_disposed || _activePoll != null || !_authService.IsAuthenticated) return;
            poll = new PollContext(_settings.SelectedAccountId);
            accountId = _resolvedAccountId;
            allowAccountFallback = _allowAccountFallback;
            _activePoll = poll;
            categories = new(_categories);
        }
        PollingStateChanged?.Invoke(this, true);

        try
        {
            var errors = new List<string>();
            var notifications = new List<PendingNotification>();
            if (string.IsNullOrEmpty(accountId))
            {
                var accounts = await _apiService.GetAccountsAsync();
                if (!IsCurrent(poll)) return;
                if (accounts.Count == 0)
                    throw new InvalidOperationException("No Cloudflare accounts found.");
                var preferred = accounts.FirstOrDefault(account => account.Id == poll.SelectedAccountId);
                if (preferred == null && poll.SelectedAccountId != null && !allowAccountFallback)
                    throw new InvalidOperationException("The selected Cloudflare account is no longer accessible. Choose another account in Settings.");
                accountId = preferred?.Id ?? accounts[0].Id;
                lock (_stateLock)
                {
                    if (!IsCurrent(poll)) return;
                    // Discovery must not overwrite an explicit account choice.
                    _resolvedAccountId = accountId;
                }
            }

            if (!await PollCategoryAsync(poll, DeploymentType.Worker, "Workers", categories, errors, notifications,
                async () => (await _apiService.GetWorkersAsync(accountId)).Select(w => w.Id).ToList(),
                project => GetWorkerDeploymentsAsync(accountId, project))) return;
            if (!await PollCategoryAsync(poll, DeploymentType.Pages, "Pages", categories, errors, notifications,
                async () => (await _apiService.GetPagesProjectsAsync(accountId)).Select(p => p.Name).ToList(),
                project => GetPagesDeploymentsAsync(accountId, project))) return;

            var allDeployments = categories.Values.SelectMany(projects => projects.Values)
                .SelectMany(scope => scope.Deployments)
                .OrderByDescending(d => d.CreatedOn)
                .Take(50)
                .ToList();
            lock (_stateLock)
            {
                if (!IsCurrent(poll)) return;
                _categories = categories;
                CurrentDeployments = allDeployments;
                LastChecked = DateTime.UtcNow;
                LastError = errors.Count == 0 ? null : string.Join(Environment.NewLine, errors);
            }

            foreach (var notification in notifications)
            {
                if (!IsCurrent(poll)) return;
                if (notification.PreviousStatus is { } previous)
                    _notificationService.NotifyDeploymentChanged(notification.Deployment, previous);
                else
                    _notificationService.NotifyNewDeployment(notification.Deployment);
            }

            if (!IsCurrent(poll)) return;
            if (LastError is { } error)
                ErrorOccurred?.Invoke(this, error);
            if (IsCurrent(poll))
                DeploymentsUpdated?.Invoke(this, allDeployments);
        }
        catch (Exception ex)
        {
            lock (_stateLock)
            {
                if (!IsCurrent(poll)) return;
                LastError = ex.Message;
            }
            if (IsCurrent(poll))
                ErrorOccurred?.Invoke(this, ex.Message);
        }
        finally
        {
            bool completed;
            lock (_stateLock)
            {
                completed = ReferenceEquals(_activePoll, poll);
                if (completed) _activePoll = null;
            }
            if (completed)
                PollingStateChanged?.Invoke(this, false);
        }
    }

    private async Task<bool> PollCategoryAsync(
        PollContext poll,
        DeploymentType type,
        string categoryName,
        Dictionary<DeploymentType, Dictionary<string, DeploymentScope>> categories,
        List<string> errors,
        List<PendingNotification> notifications,
        Func<Task<List<string>>> getProjects,
        Func<string, Task<List<Deployment>>> getDeployments)
    {
        if (!IsCurrent(poll)) return false;
        List<string> projects;
        try
        {
            projects = await getProjects();
        }
        catch (Exception ex)
        {
            errors.Add($"{categoryName} API error: {ex.Message}");
            return IsCurrent(poll);
        }
        if (!IsCurrent(poll)) return false;

        bool categoryInitialized = categories.TryGetValue(type, out var previous);
        var next = new Dictionary<string, DeploymentScope>();
        foreach (var project in projects)
        {
            // Remember failed first loads, so their eventual recovery is still a
            // baseline rather than a replay of historical completion toasts.
            var scope = previous?.GetValueOrDefault(project)
                ?? new DeploymentScope([], false, categoryInitialized);
            next[project] = scope;
            try
            {
                var fresh = await getDeployments(project);
                if (!IsCurrent(poll)) return false;
                CollectNotifications(scope, fresh, notifications);
                next[project] = new DeploymentScope(fresh, true, false);
            }
            catch (Exception ex)
            {
                errors.Add($"{categoryName} API error ({project}): {ex.Message}");
            }
            if (!IsCurrent(poll)) return false;
        }
        categories[type] = next;
        return true;
    }

    private static void CollectNotifications(
        DeploymentScope scope, List<Deployment> fresh, List<PendingNotification> notifications)
    {
        if (!scope.Initialized && !scope.NotifyOnFirstLoad) return;
        var knownDeployments = scope.Deployments.ToDictionary(d => d.Id);
        foreach (var d in fresh)
        {
            if (d.Status == DeploymentStatus.Skipped) continue;

            if (knownDeployments.TryGetValue(d.Id, out var known))
            {
                if (known.Status != d.Status)
                    notifications.Add(new PendingNotification(d, known.Status));
            }
            else
                notifications.Add(new PendingNotification(d, null));
        }
    }

    private async Task<List<Deployment>> GetWorkerDeploymentsAsync(string accountId, string project)
        => (await _apiService.GetWorkerDeploymentsAsync(accountId, project)).Select(d => new Deployment
        {
            Id = $"worker-{project}-{d.Id}",
            ProjectName = project,
            Type = DeploymentType.Worker,
            Status = DeploymentStatus.Success,
            CreatedOn = d.CreatedOn,
            DashboardUrl = $"https://dash.cloudflare.com/{accountId}/workers/services/view/{project}"
        }).ToList();

    private async Task<List<Deployment>> GetPagesDeploymentsAsync(string accountId, string project)
        => (await _apiService.GetPagesDeploymentsAsync(accountId, project)).Select(d => new Deployment
        {
            Id = $"pages-{project}-{d.Id}",
            ProjectName = project,
            Type = DeploymentType.Pages,
            Status = d.IsSkipped ? DeploymentStatus.Skipped : MapPagesStatus(d.LatestStage?.Status),
            CreatedOn = d.CreatedOn,
            ModifiedOn = d.ModifiedOn,
            CommitHash = d.DeploymentTrigger?.Metadata?.CommitHash,
            CommitMessage = d.DeploymentTrigger?.Metadata?.CommitMessage,
            Url = d.Url,
            Environment = d.Environment,
            DashboardUrl = $"https://dash.cloudflare.com/{accountId}/pages/view/{project}/{d.Id}"
        }).ToList();

    private bool IsCurrent(PollContext poll)
    {
        lock (_stateLock)
            return !_disposed && ReferenceEquals(_activePoll, poll) &&
                _authService.IsAuthenticated && poll.SelectedAccountId == _settings.SelectedAccountId;
    }

    private void Reset(bool allowAccountFallback = true)
    {
        lock (_stateLock)
        {
            _activePoll = null;
            _resolvedAccountId = null;
            _allowAccountFallback = allowAccountFallback;
            _categories = new();
            CurrentDeployments = [];
            LastChecked = null;
            LastError = null;
        }
        MonitoringReset?.Invoke(this, EventArgs.Empty);
        PollingStateChanged?.Invoke(this, false);
    }

    private void OnAuthStateChanged(object? sender, EventArgs args)
    {
        Reset();
        if (_timer != null && _authService.IsAuthenticated)
            _ = PollAsync();
    }

    private void OnSelectedAccountChanged(object? sender, EventArgs args)
    {
        Reset(allowAccountFallback: false);
        if (_timer != null)
            _ = PollAsync();
    }

    private static DeploymentStatus MapPagesStatus(string? status) => status?.ToLowerInvariant() switch
    {
        "idle" => DeploymentStatus.Queued,
        "active" => DeploymentStatus.Active,
        "success" => DeploymentStatus.Success,
        "failure" => DeploymentStatus.Failure,
        "canceled" => DeploymentStatus.Canceled,
        _ => DeploymentStatus.Unknown
    };

    public void Dispose()
    {
        lock (_stateLock) _disposed = true;
        _authService.AuthStateChanged -= OnAuthStateChanged;
        _settings.SelectedAccountChanged -= OnSelectedAccountChanged;
        Stop();
    }

    private sealed class PollContext(string? selectedAccountId)
    {
        public string? SelectedAccountId { get; } = selectedAccountId;
    }

    private sealed record DeploymentScope(List<Deployment> Deployments, bool Initialized, bool NotifyOnFirstLoad);
    private sealed record PendingNotification(Deployment Deployment, DeploymentStatus? PreviousStatus);
}
