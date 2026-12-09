namespace WranglerTray.Tests.Mocks;

internal sealed class PausedOperation : IDisposable
{
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task WaitForStartAsync() => _started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    public void Release() => _release.TrySetResult();

    internal async Task WaitAsync(CancellationToken cancellationToken)
    {
        _started.TrySetResult();
        await _release.Task.WaitAsync(cancellationToken);
    }

    public void Dispose() => Release();
}
