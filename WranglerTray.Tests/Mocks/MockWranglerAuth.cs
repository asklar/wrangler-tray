using System.Text;
using System.Text.Json;
using WranglerTray.Models;
using WranglerTray.Services;

namespace WranglerTray.Tests.Mocks;

internal sealed class MockWranglerAuth : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"WranglerTray.Tests-{Guid.NewGuid():N}");
    private int _loginCalls;
    private int _refreshCalls;

    public ManualTimeProvider Clock { get; }
    public string ConfigPath => Path.Combine(_directory, "default.toml");
    public string CredentialPath => Path.Combine(_directory, "cred.dat");
    public int LoginCalls => Volatile.Read(ref _loginCalls);
    public int RefreshCalls => Volatile.Read(ref _refreshCalls);
    public bool LoginSucceeds { get; set; } = true;
    public string LoginAccessToken { get; set; } = "login-token";
    public string RefreshedAccessToken { get; set; } = "renewed-token";
    public WranglerRefreshResult RefreshResult { get; set; } = WranglerRefreshResult.Success;
    public Func<Task<bool>>? OnLogin { get; set; }
    public Func<Task<WranglerRefreshResult>>? OnRefresh { get; set; }

    public MockWranglerAuth(ManualTimeProvider? clock = null)
    {
        Clock = clock ?? new ManualTimeProvider();
        Directory.CreateDirectory(_directory);
    }

    public CloudflareAuthService CreateAuthService(AuthMode savedMode = AuthMode.WranglerLogin)
    {
        var auth = new CloudflareAuthService([ConfigPath], RefreshAsync, Clock, LoginAsync, CredentialPath);
        auth.TryRestoreAuth(new AppSettings { AuthMode = savedMode });
        return auth;
    }

    public void WriteCredentials(string? token, DateTimeOffset? expiry, bool hasRefresh = true)
    {
        var config = new StringBuilder();
        if (token != null)
            config.AppendLine($"oauth_token = {JsonSerializer.Serialize(token)}");
        if (expiry.HasValue)
            config.AppendLine($"expiration_time = \"{expiry.Value.UtcDateTime:O}\"");
        if (hasRefresh)
            config.AppendLine("refresh_token = \"mock-refresh-credential\"");
        File.WriteAllText(ConfigPath, config.ToString());
    }

    public void DeleteCredentials() => File.Delete(ConfigPath);

    private async Task<bool> LoginAsync()
    {
        Interlocked.Increment(ref _loginCalls);
        if (OnLogin != null) return await OnLogin();
        if (!LoginSucceeds) return false;
        WriteCredentials(LoginAccessToken, Clock.GetUtcNow().AddHours(1));
        return true;
    }

    private async Task<WranglerRefreshResult> RefreshAsync()
    {
        Interlocked.Increment(ref _refreshCalls);
        if (OnRefresh != null) return await OnRefresh();
        if (RefreshResult == WranglerRefreshResult.Success)
            WriteCredentials(RefreshedAccessToken, Clock.GetUtcNow().AddHours(1));
        return RefreshResult;
    }

    public void Dispose()
    {
        File.Delete(ConfigPath);
        File.Delete(CredentialPath);
        Directory.Delete(_directory);
    }
}
