using System.Text.Json.Serialization;

namespace WranglerTray.Models;

public enum AuthMode
{
    None,
    WranglerLogin,
    ApiToken,
    CloudflareOAuth
}

public class AppSettings
{
    private string? _selectedAccountId;

    internal event EventHandler? SelectedAccountChanged;

    [JsonPropertyName("authMode")]
    public AuthMode AuthMode { get; set; } = AuthMode.None;

    [JsonPropertyName("pollIntervalSeconds")]
    public int PollIntervalSeconds { get; set; } = 30;

    [JsonPropertyName("startWithWindows")]
    public bool StartWithWindows { get; set; } = false;

    [JsonPropertyName("notifyOnSuccess")]
    public bool NotifyOnSuccess { get; set; } = true;

    [JsonPropertyName("notifyOnFailure")]
    public bool NotifyOnFailure { get; set; } = true;

    [JsonPropertyName("notifyOnNewDeployment")]
    public bool NotifyOnNewDeployment { get; set; } = false;

    [JsonPropertyName("selectedAccountId")]
    public string? SelectedAccountId
    {
        get => _selectedAccountId;
        set
        {
            if (_selectedAccountId == value) return;
            _selectedAccountId = value;
            SelectedAccountChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    [JsonPropertyName("lastSelectedProject")]
    public string? LastSelectedProject { get; set; }

    [JsonPropertyName("hideSkippedDeployments")]
    public bool HideSkippedDeployments { get; set; } = true;
}
