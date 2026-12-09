using System.Diagnostics;
using WranglerTray.Services;
using Xunit;

namespace WranglerTray.Tests;

public sealed class UpdateInstallerTests
{
    [Theory]
    [InlineData("success", 0)]
    [InlineData("crash", 1)]
    [InlineData("hang", 1)]
    [InlineData("wrong-signal", 1)]
    [InlineData("launch-failure", 1)]
    [InlineData("parent-timeout", 1)]
    public async Task InstallerWaitsReplacesRestartsAndRecovers(string mode, int expectedExit)
    {
        string root = Path.Combine(Path.GetTempPath(), "WranglerTray installer's [tests] " + Guid.NewGuid().ToString("N"));
        string install = Path.Combine(root, "installed");
        string stage = Path.Combine(root, "stage");
        string payload = Path.Combine(stage, "payload");
        Directory.CreateDirectory(install);
        Directory.CreateDirectory(payload);
        Directory.CreateDirectory(Path.Combine(install, "Assets"));
        Directory.CreateDirectory(Path.Combine(payload, "Assets"));
        await File.WriteAllTextAsync(Path.Combine(install, "mode.txt"), "old");
        await File.WriteAllTextAsync(Path.Combine(install, "user.txt"), "preserve");
        await File.WriteAllTextAsync(Path.Combine(payload, "mode.txt"), mode);
        await File.WriteAllTextAsync(Path.Combine(payload, "added.dll"), "added");
        await File.WriteAllTextAsync(Path.Combine(install, "Assets", "icon.ico"), "old-icon");
        await File.WriteAllTextAsync(Path.Combine(payload, "Assets", "icon.ico"), "new-icon");
        await File.WriteAllTextAsync(Path.Combine(root, "Probe.cs"), """
            using System;
            using System.Diagnostics;
            using System.IO;
            using System.Threading;
            public class UpdateProbe {
                public static int Main(string[] args) {
                    string directory = AppDomain.CurrentDomain.BaseDirectory;
                    string mode = File.ReadAllText(Path.Combine(directory, "mode.txt"));
                    string id = Process.GetCurrentProcess().Id.ToString();
                    File.WriteAllText(Path.Combine(directory, mode == "old" ? "old-started.pid" : "new-started.pid"), id);
                    if (mode == "old") return 0;
                    if (mode == "crash") return 42;
                    if ((mode == "success" || mode == "wrong-signal") && args.Length == 2 && args[0] == "--update-ready") {
                        if (!Directory.Exists(Path.Combine(Path.GetDirectoryName(args[1]), "backup"))) return 43;
                        File.WriteAllText(args[1] + ".tmp", mode == "success" ? id : "0");
                        File.Move(args[1] + ".tmp", args[1]);
                    }
                    while (!File.Exists(Path.Combine(directory, "stop"))) Thread.Sleep(20);
                    return 0;
                }
            }
            """);
        string installer = Path.Combine(root, "InstallUpdate.ps1");
        using (var source = typeof(AppUpdateService).Assembly.GetManifestResourceStream(
            "WranglerTray.Services.InstallUpdate.ps1")!)
        await using (var output = File.Create(installer))
            await source.CopyToAsync(output);
        string wrapper = Path.Combine(root, "Harness.ps1");
        await File.WriteAllTextAsync(wrapper, """
            param($Installer, $InstallDirectory, $StagingDirectory, $Mode, $TestRoot)
            $ErrorActionPreference = 'Stop'
            $probe = Join-Path $TestRoot 'Probe.exe'
            $compiler = New-Object Microsoft.CSharp.CSharpCodeProvider
            $options = New-Object System.CodeDom.Compiler.CompilerParameters
            $options.GenerateExecutable = $true
            $options.OutputAssembly = $probe
            $options.CompilerOptions = '/target:winexe'
            $options.ReferencedAssemblies.Add('System.dll') | Out-Null
            try {
                $compiled = $compiler.CompileAssemblyFromSource($options, [IO.File]::ReadAllText((Join-Path $TestRoot 'Probe.cs')))
                if ($compiled.Errors.HasErrors) { throw ($compiled.Errors | Out-String) }
            }
            finally { $compiler.Dispose() }
            [IO.File]::Copy($probe, (Join-Path $InstallDirectory 'WranglerTray.exe'))
            [IO.File]::Copy($probe, (Join-Path $StagingDirectory 'payload\WranglerTray.exe'))
            if ($Mode -eq 'launch-failure') {
                [IO.File]::WriteAllText((Join-Path $StagingDirectory 'payload\WranglerTray.exe'), 'invalid exe')
            }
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
                    return $Mode -ne 'parent-timeout'
                }
                return $fake
            }
            try {
                & $Installer -AppProcessId 123 -InstallDirectory $InstallDirectory -StagingDirectory $StagingDirectory
                $result = $LASTEXITCODE
                $newPid = Join-Path $InstallDirectory 'new-started.pid'
                $running = $false
                if (Test-Path -LiteralPath $newPid) {
                    $child = Microsoft.PowerShell.Management\Get-Process -Id ([int][IO.File]::ReadAllText($newPid)) -ErrorAction SilentlyContinue
                    $running = $null -ne $child
                }
                [IO.File]::WriteAllText((Join-Path $TestRoot 'new-running'), $running.ToString())
                if ($Mode -ne 'success' -and $Mode -ne 'parent-timeout') {
                    for ($i = 0; $i -lt 100 -and !(Test-Path -LiteralPath (Join-Path $InstallDirectory 'old-started.pid')); $i++) {
                        Start-Sleep -Milliseconds 50
                    }
                }
            }
            finally {
                foreach ($name in @('new-started.pid', 'old-started.pid')) {
                    $pidFile = Join-Path $InstallDirectory $name
                    if (!(Test-Path -LiteralPath $pidFile)) { continue }
                    $child = Microsoft.PowerShell.Management\Get-Process -Id ([int][IO.File]::ReadAllText($pidFile)) -ErrorAction SilentlyContinue
                    if ($child -and $child.Path -eq (Join-Path $InstallDirectory 'WranglerTray.exe')) {
                        Stop-Process -Id $child.Id -Force -ErrorAction Stop
                        $child.WaitForExit()
                    }
                }
            }
            exit $result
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
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(90)); }
            catch
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                throw;
            }
            string error = File.Exists(Path.Combine(root, "errors.log"))
                ? await File.ReadAllTextAsync(Path.Combine(root, "errors.log")) : "";
            string diagnostics = await stderr + await stdout + error;
            Assert.True(process.ExitCode == expectedExit, diagnostics);
            Assert.Equal("preserve", await File.ReadAllTextAsync(Path.Combine(install, "user.txt")));
            Assert.Equal(mode == "success" ? mode : "old",
                await File.ReadAllTextAsync(Path.Combine(install, "mode.txt")));
            Assert.Equal(mode == "success" ? "new-icon" : "old-icon",
                await File.ReadAllTextAsync(Path.Combine(install, "Assets", "icon.ico")));
            Assert.True(File.Exists(Path.Combine(root, "waited")), diagnostics);
            Assert.Equal(mode == "success" ? "True" : "False",
                await File.ReadAllTextAsync(Path.Combine(root, "new-running")));
            if (mode == "parent-timeout")
            {
                Assert.False(File.Exists(Path.Combine(install, "old-started.pid")));
                Assert.False(File.Exists(Path.Combine(install, "new-started.pid")));
                Assert.False(Directory.Exists(Path.Combine(stage, "backup")));
            }
            else if (mode != "success")
            {
                Assert.True(File.Exists(Path.Combine(install, "old-started.pid")), diagnostics);
                Assert.Equal("old", await File.ReadAllTextAsync(Path.Combine(stage, "backup", "mode.txt")));
            }
            Assert.Equal(mode == "success", File.Exists(Path.Combine(install, "added.dll")));
            Assert.Equal(mode != "success", Directory.Exists(stage));
            if (mode != "success")
            {
                Assert.NotEmpty(error);
                if (mode == "parent-timeout") Assert.Contains("did not exit", error);
                if (mode == "crash") Assert.Contains("exited before confirming startup", error);
                if (mode is "hang" or "wrong-signal") Assert.Contains("did not confirm startup", error);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
