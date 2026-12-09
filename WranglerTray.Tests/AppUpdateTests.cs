using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WranglerTray.Services;
using WranglerTray.ViewModels;
using Xunit;

namespace WranglerTray.Tests;

public sealed class AppUpdateTests
{
    [Fact]
    public void StartupSignalIdentifiesThisProcessAndIsOnlyWrittenWhenRequested()
    {
        string marker = Path.Combine(Path.GetTempPath(), "WranglerTray-ready-" + Guid.NewGuid().ToString("N"));
        try
        {
            AppUpdateService.SignalStartupReady([]);
            AppUpdateService.SignalStartupReady(["--other", marker]);
            Assert.False(File.Exists(marker));
            AppUpdateService.SignalStartupReady(["--update-ready", marker]);
            Assert.Equal(Environment.ProcessId.ToString(), File.ReadAllText(marker));
        }
        finally { File.Delete(marker); }
    }

    [Theory]
    [InlineData("v0.3.1", true)]
    [InlineData("v0.10.0", true)]
    [InlineData("v0.3.0", false)]
    [InlineData("v0.2.9", false)]
    public async Task ChecksStableReleaseUsingNumericVersionOrdering(string tag, bool expected)
    {
        using var service = Service(_ => Release(tag));
        Assert.Equal(expected, await service.CheckAsync(default) != null);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task DoesNotOfferDraftsOrPrereleases(bool draft, bool prerelease)
    {
        using var service = Service(_ => Release("v0.4.0", draft: draft, prerelease: prerelease));
        Assert.Null(await service.CheckAsync(default));
    }

    [Theory]
    [InlineData("url")]
    [InlineData("digest")]
    [InlineData("size")]
    [InlineData("missing")]
    [InlineData("version")]
    public async Task RejectsUnusableReleaseMetadata(string invalid)
    {
        using var service = Service(_ => Release(invalid == "version" ? "vbad" : "v0.4.0",
            url: invalid == "url" ? "https://example.com/update.zip" : null,
            digest: invalid == "digest" ? "sha256:bad" : null,
            size: invalid == "size" ? 300L * 1024 * 1024 : 42,
            missing: invalid == "missing"));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.CheckAsync(default));
    }

    [Fact]
    public async Task ReportsNetworkFailureRatherThanSayingUpToDate()
    {
        using var service = Service(_ => throw new HttpRequestException("offline"));
        using var vm = new AppUpdateViewModel(service, _ => false, () => throw new Exception("Must not exit."), (_, _) => { });
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.Contains("Could not check for updates", vm.Status);
        Assert.False(vm.UpdateAvailable);
        Assert.True(vm.CheckCommand.CanExecute(null));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task FailedApiResponseIsNotReportedAsUpToDate(HttpStatusCode status)
    {
        using var service = Service(_ => new HttpResponseMessage(status));
        using var vm = new AppUpdateViewModel(service, _ => false, () => throw new Exception("Must not exit."), (_, _) => { });
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.Contains("Could not check for updates", vm.Status);
        Assert.False(vm.UpdateAvailable);
    }

    [Fact]
    public async Task ConfirmationIsRequiredBeforeAnyDownloadOrExit()
    {
        int requests = 0;
        using var service = Service(_ =>
        {
            requests++;
            return Release("v0.4.0");
        });
        using var vm = new AppUpdateViewModel(service, _ => false, () => throw new Exception("Must not exit."), (_, _) => { });
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.True(vm.UpdateAvailable);
        await vm.InstallCommand.ExecuteAsync(null);
        Assert.Equal(1, requests);
        Assert.True(vm.InstallCommand.CanExecute(null));
    }

    [Fact]
    public async Task FailedDownloadIsVisibleAndDoesNotExit()
    {
        using var service = Service(request => request.RequestUri!.Host == "api.github.com"
            ? Release("v0.4.0") : Download([1, 2, 3]));
        using var vm = new AppUpdateViewModel(service, _ => true, () => throw new Exception("Must not exit."), (_, _) => { });
        await vm.CheckCommand.ExecuteAsync(null);
        await vm.InstallCommand.ExecuteAsync(null);
        Assert.Contains("Could not install", vm.Status);
        Assert.Contains("incomplete", vm.Status);
        Assert.True(vm.InstallCommand.CanExecute(null));
    }

    [Fact]
    public async Task StagesVerifiedArchiveWithoutChangingInstallation()
    {
        byte[] zip = Zip(("WranglerTray.exe", "new-app"), ("Assets/tray-icon.ico", "icon"));
        using var service = Service(_ => Download(zip));
        string directory = await service.StageAsync(Asset(zip), default);
        try
        {
            Assert.Equal("new-app", await File.ReadAllTextAsync(Path.Combine(directory, "payload", "WranglerTray.exe")));
            Assert.Equal("icon", await File.ReadAllTextAsync(Path.Combine(directory, "payload", "Assets", "tray-icon.ico")));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData("checksum")]
    [InlineData("short")]
    [InlineData("long")]
    [InlineData("missing-exe")]
    [InlineData("traversal")]
    public async Task RefusesDamagedOrUnsafeDownloads(string failure)
    {
        byte[] zip = failure switch
        {
            "missing-exe" => Zip(("other.txt", "not an app")),
            "traversal" => Zip(("WranglerTray.exe", "app"), ("../escaped.txt", "bad")),
            _ => Zip(("WranglerTray.exe", "app"))
        };
        var asset = Asset(zip);
        asset = failure switch
        {
            "checksum" => asset with { Sha256 = new string('0', 64) },
            "short" => asset with { Size = zip.Length + 1 },
            "long" => asset with { Size = zip.Length - 1 },
            _ => asset
        };
        using var service = Service(_ => Download(zip));
        // Extraction rejects traversal with IOException; all other cases use InvalidDataException.
        var error = await Record.ExceptionAsync(() => service.StageAsync(asset, default));
        Assert.NotNull(error);
        Assert.True(error is IOException or InvalidDataException, error.ToString());
    }

    [Fact]
    public async Task CancelledCheckDoesNotOfferAnUpdate()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        using var service = Service(_ => Release("v0.4.0"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.CheckAsync(cancellation.Token));
    }

    private static AppUpdateService Service(Func<HttpRequestMessage, HttpResponseMessage> respond)
        => new(new HttpClient(new Handler(respond)), new Version(0, 3, 0, 0));

    private static HttpResponseMessage Release(string tag, string? url = null, string? digest = null,
        long size = 42, bool missing = false, bool draft = false, bool prerelease = false)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                tag_name = tag, draft, prerelease,
                assets = missing ? [] : new[]
                {
                    new
                    {
                        name = $"WranglerTray-{tag}-win-x64.zip",
                        browser_download_url = url ??
                            $"https://github.com/asklar/wrangler-tray/releases/download/{tag}/WranglerTray-{tag}-win-x64.zip",
                        digest = digest ?? "sha256:" + new string('a', 64), size
                    }
                }
            }), Encoding.UTF8, "application/json")
        };

    private static byte[] Zip(params (string Path, string Content)[] files)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var file in files)
            {
                using var writer = new StreamWriter(archive.CreateEntry(file.Path).Open());
                writer.Write(file.Content);
            }
        return stream.ToArray();
    }

    private static AppRelease Asset(byte[] zip) => new(new Version(0, 4, 0),
        new Uri("https://github.com/asklar/wrangler-tray/releases/download/v0.4.0/WranglerTray-v0.4.0-win-x64.zip"),
        Convert.ToHexString(SHA256.HashData(zip)), zip.Length);

    private static HttpResponseMessage Download(byte[] content)
        => new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Contains("WranglerTray", request.Headers.UserAgent.ToString());
            Assert.Null(request.Headers.Authorization);
            return Task.FromResult(respond(request));
        }
    }
}
