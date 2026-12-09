using System.Collections.Concurrent;
using WranglerTray.Models;
using WranglerTray.Services;

namespace WranglerTray.Tests.Mocks;

internal sealed class AppTestHarness : IDisposable
{
    private readonly HttpClient _client;

    public ManualTimeProvider Clock { get; } = new();
    public MockWranglerAuth Wrangler { get; }
    public MockCloudflareBackend Cloudflare { get; }
    public AppSettings Settings { get; }
    public CloudflareAuthService Auth { get; }
    public CloudflareApiService Api { get; }
    public DeploymentMonitorService Monitor { get; }
    public ConcurrentQueue<string> Notifications { get; } = new();
    public ConcurrentQueue<string> Errors { get; } = new();

    public AppTestHarness(bool loggedIn = true)
    {
        Wrangler = new MockWranglerAuth(Clock);
        Cloudflare = new MockCloudflareBackend(Clock);
        Settings = new AppSettings { AuthMode = loggedIn ? AuthMode.WranglerLogin : AuthMode.None };
        if (loggedIn)
        {
            Wrangler.WriteCredentials("initial-token", Clock.GetUtcNow().AddHours(1));
            Cloudflare.AcceptToken("initial-token", Clock.GetUtcNow().AddHours(1));
        }
        Auth = Wrangler.CreateAuthService(Settings.AuthMode);
        _client = Cloudflare.CreateClient();
        Api = new CloudflareApiService(Auth, _client);
        var notifications = new NotificationService(Settings,
            builder => Notifications.Enqueue(builder.GetToastContent().GetContent()));
        Monitor = new DeploymentMonitorService(Api, Auth, notifications, Settings);
        Monitor.ErrorOccurred += (_, error) => Errors.Enqueue(error);
    }

    public void Dispose()
    {
        Monitor.Dispose();
        _client.Dispose();
        Cloudflare.Dispose();
        Wrangler.Dispose();
    }
}
