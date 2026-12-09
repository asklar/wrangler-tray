using Microsoft.Toolkit.Uwp.Notifications;
using WranglerTray.Models;

namespace WranglerTray.Services;

public class NotificationService
{
    private readonly AppSettings _settings;
    private readonly Action<ToastContentBuilder> _showToast;

    public NotificationService(AppSettings settings)
        : this(settings, builder => builder.Show())
    {
    }

    internal NotificationService(AppSettings settings, Action<ToastContentBuilder> showToast)
    {
        _settings = settings;
        _showToast = showToast;
    }

    public void NotifyDeploymentChanged(Deployment deployment, DeploymentStatus previousStatus)
    {
        // Check if we should notify based on settings
        if (deployment.Status == DeploymentStatus.Success && !_settings.NotifyOnSuccess) return;
        if (deployment.Status == DeploymentStatus.Failure && !_settings.NotifyOnFailure) return;

        var typeBadge = deployment.Type == DeploymentType.Worker ? "⚡ Worker" : "📄 Pages";
        var statusEmoji = deployment.Status switch
        {
            DeploymentStatus.Success => "✅",
            DeploymentStatus.Failure => "❌",
            DeploymentStatus.Active => "🔄",
            DeploymentStatus.Queued => "⏳",
            DeploymentStatus.Canceled => "🚫",
            _ => "❓"
        };

        var title = $"{statusEmoji} {deployment.ProjectName}";
        var body = $"{typeBadge} — {deployment.Status}";

        if (!string.IsNullOrEmpty(deployment.CommitMessage))
            body += $"\n{deployment.ShortCommitHash}: {Truncate(deployment.CommitMessage, 80)}";

        var builder = new ToastContentBuilder()
            .AddText(title)
            .AddText(body);

        if (!string.IsNullOrEmpty(deployment.DashboardUrl))
            builder.AddArgument("url", deployment.DashboardUrl);

        _showToast(builder);
    }

    public void NotifyNewDeployment(Deployment deployment)
    {
        if (deployment.Status is DeploymentStatus.Success or DeploymentStatus.Failure)
        {
            NotifyDeploymentChanged(deployment, DeploymentStatus.Unknown);
            return;
        }
        if (!_settings.NotifyOnNewDeployment) return;

        var typeBadge = deployment.Type == DeploymentType.Worker ? "⚡ Worker" : "📄 Pages";
        var title = $"🆕 New deployment: {deployment.ProjectName}";
        var body = $"{typeBadge} — {deployment.Status}";

        if (!string.IsNullOrEmpty(deployment.CommitMessage))
            body += $"\n{deployment.ShortCommitHash}: {Truncate(deployment.CommitMessage, 80)}";

        _showToast(new ToastContentBuilder()
            .AddText(title)
            .AddText(body));
    }

    public void NotifyError(string message)
    {
        _showToast(new ToastContentBuilder()
            .AddText("⚠️ Wrangler Tray")
            .AddText(message));
    }

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value)) return value;
        return value.Length <= maxLength ? value : value[..(maxLength - 1)] + "…";
    }
}
