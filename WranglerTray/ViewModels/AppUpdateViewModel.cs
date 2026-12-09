using System.IO;
using System.Net.Http;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WranglerTray.Services;

namespace WranglerTray.ViewModels;

public partial class AppUpdateViewModel : ObservableObject, IDisposable
{
    private readonly AppUpdateService _service;
    private readonly Func<Version, bool> _confirm;
    private readonly Action _exit;
    private readonly Action<string, Exception> _log;
    private readonly CancellationTokenSource _lifetime = new();
    private AppRelease? _release;

    public string CurrentVersion => _service.CurrentVersion.ToString(3);

    [ObservableProperty]
    private string _status = "Updates are checked automatically.";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InstallCommand))]
    private bool _updateAvailable;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallCommand))]
    private bool _isBusy;

    public AppUpdateViewModel(AppUpdateService service, Func<Version, bool> confirm, Action exit)
        : this(service, confirm, exit, App.LogError)
    {
    }

    internal AppUpdateViewModel(AppUpdateService service, Func<Version, bool> confirm, Action exit,
        Action<string, Exception> log)
        => (_service, _confirm, _exit, _log) = (service, confirm, exit, log);

    private bool CanCheck() => !IsBusy;
    private bool CanInstall() => !IsBusy && UpdateAvailable;

    [RelayCommand(CanExecute = nameof(CanCheck))]
    private async Task CheckAsync()
    {
        IsBusy = true;
        Status = "Checking for updates...";
        try
        {
            _release = await _service.CheckAsync(_lifetime.Token);
            UpdateAvailable = _release != null;
            Status = _release == null ? "You have the latest version."
                : $"Version {_release.Version.ToString(3)} is available.";
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (IsUpdateError(ex))
        {
            Status = $"Could not check for updates: {ex.Message}";
            _log("UpdateCheck", ex);
        }
        finally { IsBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(CanInstall))]
    private async Task InstallAsync()
    {
        if (_release is not { } release || !_confirm(release.Version)) return;
        IsBusy = true;
        string? staged = null;
        Status = "Downloading update...";
        try
        {
            staged = await _service.StageAsync(release, _lifetime.Token);
            _lifetime.Token.ThrowIfCancellationRequested();
            Status = "Preparing to restart...";
            await _service.StartInstallAsync(staged, _lifetime.Token);
            staged = null; // The installer owns cleanup after the app exits.
            _exit();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (IsUpdateError(ex))
        {
            Status = $"Could not install the update: {ex.Message}";
            _log("UpdateInstall", ex);
        }
        finally
        {
            if (staged != null)
            {
                try { Directory.Delete(staged, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log("UpdateCleanup", ex);
                }
            }
            IsBusy = false;
        }
    }

    private static bool IsUpdateError(Exception ex) => ex is HttpRequestException or IOException or InvalidDataException or
        UnauthorizedAccessException or JsonException or InvalidOperationException or
        System.ComponentModel.Win32Exception or OperationCanceledException;

    public void Dispose()
    {
        _lifetime.Cancel();
        _service.Dispose();
    }
}
