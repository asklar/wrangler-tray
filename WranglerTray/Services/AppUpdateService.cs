using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace WranglerTray.Services;

public sealed record AppRelease(Version Version, Uri DownloadUrl, string Sha256, long Size);

public sealed class AppUpdateService : IDisposable
{
    private const string Repository = "https://github.com/asklar/wrangler-tray";
    private const long MaximumArchiveSize = 250 * 1024 * 1024;
    private readonly HttpClient _http;

    public Version CurrentVersion { get; }

    public AppUpdateService() : this(new HttpClient { Timeout = TimeSpan.FromMinutes(5) },
        typeof(AppUpdateService).Assembly.GetName().Version!)
    {
    }

    internal AppUpdateService(HttpClient http, Version currentVersion)
    {
        _http = http;
        CurrentVersion = Normalize(currentVersion);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("WranglerTray");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    public async Task<AppRelease?> CheckAsync(CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(
            "https://api.github.com/repos/asklar/wrangler-tray/releases/latest", cancellationToken);
        response.EnsureSuccessStatusCode();
        var release = await response.Content.ReadFromJsonAsync<ReleaseResponse>(cancellationToken);
        if (release == null)
            throw new InvalidDataException("The update response was empty.");
        if (release.Draft || release.Prerelease) return null;
        if (release.TagName == null || !Version.TryParse(release.TagName.TrimStart('v'), out var version) ||
            version.Build < 0 || version.Revision > 0)
            throw new InvalidDataException("The release has an unsupported version.");
        version = Normalize(version);
        if (version <= CurrentVersion) return null;

        string fileName = $"WranglerTray-{release.TagName}-win-x64.zip";
        var asset = release.Assets?.SingleOrDefault(a => a?.Name == fileName)
            ?? throw new InvalidDataException("The release does not contain a Windows update.");
        string expectedUrl = $"{Repository}/releases/download/{release.TagName}/{fileName}";
        if (asset.DownloadUrl != expectedUrl || asset.Size <= 0 || asset.Size > MaximumArchiveSize ||
            asset.Digest is not { Length: 71 } digest || !digest.StartsWith("sha256:", StringComparison.Ordinal) ||
            !digest[7..].All(char.IsAsciiHexDigit))
            throw new InvalidDataException("The release has invalid download or checksum information.");
        return new(version, new Uri(expectedUrl), digest[7..], asset.Size);
    }

    public async Task<string> StageAsync(AppRelease release, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        cancellationToken = timeout.Token;
        string directory = Path.Combine(Path.GetTempPath(), "WranglerTray-Update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string archivePath = Path.Combine(directory, "update.zip");
            using (var response = await _http.GetAsync(release.DownloadUrl,
                HttpCompletionOption.ResponseHeadersRead, cancellationToken))
            {
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using var destination = File.Create(archivePath);
                var buffer = new byte[81920];
                long total = 0;
                int count;
                while ((count = await source.ReadAsync(buffer, cancellationToken)) != 0)
                {
                    total += count;
                    if (total > release.Size)
                        throw new InvalidDataException("The update download is larger than expected.");
                    await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                }
                if (total != release.Size)
                    throw new InvalidDataException("The update download is incomplete.");
            }
            await using (var archive = File.OpenRead(archivePath))
            {
                string actual = Convert.ToHexString(await SHA256.HashDataAsync(archive, cancellationToken));
                if (!actual.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The update checksum did not match. Nothing was installed.");
            }
            string payload = Path.Combine(directory, "payload");
            using (var archive = ZipFile.OpenRead(archivePath))
            {
                long expandedSize = 0;
                foreach (var entry in archive.Entries)
                {
                    if (entry.Length > 500L * 1024 * 1024 - expandedSize)
                        throw new InvalidDataException("The extracted update is too large.");
                    expandedSize += entry.Length;
                }
                archive.ExtractToDirectory(payload);
            }
            if (!File.Exists(Path.Combine(payload, "WranglerTray.exe")))
                throw new InvalidDataException("The update does not contain Wrangler Tray.");
            cancellationToken.ThrowIfCancellationRequested();
            return directory;
        }
        catch
        {
            Directory.Delete(directory, recursive: true);
            throw;
        }
    }

    public async Task StartInstallAsync(string directory, CancellationToken cancellationToken)
    {
        string installDirectory = AppContext.BaseDirectory;
        // Check permissions before asking the running app to exit.
        string probe = Path.Combine(installDirectory, ".update-" + Guid.NewGuid().ToString("N"));
        using (File.Create(probe)) { }
        File.Delete(probe);
        string scriptPath = Path.Combine(directory, "InstallUpdate.ps1");
        using (var resource = typeof(AppUpdateService).Assembly.GetManifestResourceStream(
            "WranglerTray.Services.InstallUpdate.ps1")!)
        using (var script = File.Create(scriptPath))
            resource.CopyTo(script);

        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                @"WindowsPowerShell\v1.0\powershell.exe"),
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
            "-File", scriptPath, "-AppProcessId", Environment.ProcessId.ToString(),
            "-InstallDirectory", Path.TrimEndingDirectorySeparator(installDirectory), "-StagingDirectory", directory })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Could not start the update installer.");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            string ready = Path.Combine(directory, "ready");
            while (!File.Exists(ready))
            {
                if (process.HasExited)
                    throw new IOException("The update installer could not start. Check whether Windows PowerShell is allowed on this device.");
                await Task.Delay(100, timeout.Token);
            }
        }
        catch
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
            throw;
        }
    }

    private static Version Normalize(Version version)
        => new(version.Major, version.Minor, Math.Max(0, version.Build));

    internal static void SignalStartupReady(string[] arguments)
    {
        if (arguments is ["--update-ready", var path])
        {
            string temporary = path + ".tmp";
            File.WriteAllText(temporary, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            File.Move(temporary, path, overwrite: true);
        }
    }

    public void Dispose() => _http.Dispose();

    private sealed class ReleaseResponse
    {
        [JsonPropertyName("tag_name")]
        public string TagName { get; set; } = "";
        public bool Draft { get; set; }
        public bool Prerelease { get; set; }
        public List<AssetResponse> Assets { get; set; } = [];
    }

    private sealed class AssetResponse
    {
        public string Name { get; set; } = "";
        [JsonPropertyName("browser_download_url")]
        public string DownloadUrl { get; set; } = "";
        public string? Digest { get; set; }
        public long Size { get; set; }
    }
}
