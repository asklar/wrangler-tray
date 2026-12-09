using System.Diagnostics;
using WranglerTray.Services;
using Xunit;

namespace WranglerTray.Tests;

public sealed class UpdateInstallerTests
{
    [Theory]
    [InlineData("success", 0)]
    [InlineData("rollback", 1)]
    [InlineData("timeout", 1)]
    public async Task InstallerWaitsReplacesRestartsAndRecovers(string mode, int expectedExit)
    {
        string root = Path.Combine(Path.GetTempPath(), "WranglerTray installer's tests " + Guid.NewGuid().ToString("N"));
        string install = Path.Combine(root, "installed");
        string stage = Path.Combine(root, "stage");
        string payload = Path.Combine(stage, "payload");
        Directory.CreateDirectory(install);
        Directory.CreateDirectory(payload);
        Directory.CreateDirectory(Path.Combine(install, "Assets"));
        Directory.CreateDirectory(Path.Combine(payload, "Assets"));
        await File.WriteAllTextAsync(Path.Combine(install, "WranglerTray.exe"), "old");
        await File.WriteAllTextAsync(Path.Combine(install, "user.txt"), "preserve");
        await File.WriteAllTextAsync(Path.Combine(payload, "WranglerTray.exe"), "new");
        await File.WriteAllTextAsync(Path.Combine(payload, "added.dll"), "added");
        await File.WriteAllTextAsync(Path.Combine(install, "Assets", "icon.ico"), "old-icon");
        await File.WriteAllTextAsync(Path.Combine(payload, "Assets", "icon.ico"), "new-icon");
        string installer = Path.Combine(root, "InstallUpdate.ps1");
        using (var source = typeof(AppUpdateService).Assembly.GetManifestResourceStream(
            "WranglerTray.Services.InstallUpdate.ps1")!)
        await using (var output = File.Create(installer))
            await source.CopyToAsync(output);
        string wrapper = Path.Combine(root, "Harness.ps1");
        await File.WriteAllTextAsync(wrapper, """
            param($Installer, $InstallDirectory, $StagingDirectory, $Mode, $TestRoot)
            $ErrorActionPreference = 'Stop'
            Add-Type 'namespace System.Windows { public static class MessageBox { public static void Show(string message, string title) {} } }'
            function Add-Type {}
            function Add-Content {
                param($LiteralPath, $Value)
                [IO.File]::AppendAllText((Join-Path $TestRoot 'errors.log'), $Value)
            }
            function New-Item {
                param($ItemType, [switch]$Force, $Path)
                if ($Path -eq (Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'WranglerTray')) {
                    return
                }
                Microsoft.PowerShell.Management\New-Item -ItemType $ItemType -Force:$Force -Path $Path
            }
            function Get-Process {
                param($Id, $ErrorAction)
                $fake = [PSCustomObject]@{}
                $fake | Add-Member ScriptMethod WaitForExit {
                    param($Milliseconds)
                    [IO.File]::WriteAllText((Join-Path $TestRoot 'waited'), 'yes')
                    return $Mode -ne 'timeout'
                }
                return $fake
            }
            $script:Launches = 0
            function Start-Process {
                param($FilePath, $WorkingDirectory, $ErrorAction)
                $script:Launches++
                if (!(Test-Path -LiteralPath (Join-Path $TestRoot 'waited'))) { throw 'Did not wait for app exit' }
                if ($Mode -eq 'rollback' -and $script:Launches -eq 1) { throw 'Simulated restart failure' }
                [IO.File]::WriteAllText((Join-Path $TestRoot 'launched'), [IO.File]::ReadAllText($FilePath))
            }
            & $Installer -AppProcessId 123 -InstallDirectory $InstallDirectory -StagingDirectory $StagingDirectory
            exit $LASTEXITCODE
            """);
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                    @"WindowsPowerShell\v1.0\powershell.exe"),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                "-File", wrapper, installer, install, stage, mode, root })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var stderr = process.StandardError.ReadToEndAsync();
            var stdout = process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(process.ExitCode == expectedExit, await stderr + await stdout);
            Assert.Equal("preserve", await File.ReadAllTextAsync(Path.Combine(install, "user.txt")));
            Assert.Equal(mode == "success" ? "new" : "old",
                await File.ReadAllTextAsync(Path.Combine(install, "WranglerTray.exe")));
            Assert.Equal(mode == "success" ? "new-icon" : "old-icon",
                await File.ReadAllTextAsync(Path.Combine(install, "Assets", "icon.ico")));
            if (mode == "timeout")
            {
                Assert.False(File.Exists(Path.Combine(root, "launched")));
                Assert.False(Directory.Exists(Path.Combine(stage, "backup")));
            }
            else
                Assert.Equal(mode == "success" ? "new" : "old",
                    await File.ReadAllTextAsync(Path.Combine(root, "launched")));
            Assert.Equal(mode == "success", File.Exists(Path.Combine(install, "added.dll")));
            Assert.Equal(mode != "success", Directory.Exists(stage));
            if (mode != "success")
                Assert.Contains(mode == "timeout" ? "did not exit" : "Simulated restart failure",
                    await File.ReadAllTextAsync(Path.Combine(root, "errors.log")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
