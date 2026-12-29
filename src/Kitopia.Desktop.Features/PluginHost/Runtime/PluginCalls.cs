namespace Kitopia.Desktop.Features.Services.Plugin;

// Count actual calls, not cached session lifetimes: an idle session may outlive plugin shutdown.
internal sealed class PluginCalls
{
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stop = new();
    private int _active;
    private volatile bool _stopping;

    internal bool IsStopping => _stopping;
    internal CancellationToken Stopping => _stop.Token;

    internal Lease Enter() => TryEnter() ?? throw new ObjectDisposedException(nameof(PluginCalls));

    internal Lease? TryEnter()
    {
        lock (_gate)
        {
            if (_stopping) return null;
            _active++;
            return new Lease(this);
        }
    }

    internal Task StopAsync()
    {
        lock (_gate)
        {
            if (_stopping) return _drained.Task;
            _stopping = true;
            if (_active == 0) _drained.SetResult();
        }
        // Cancellation callbacks can run plugin code. Never invoke them under the gate or block the dispatcher.
        return Task.WhenAll(_stop.CancelAsync(), _drained.Task);
    }

    internal readonly struct Lease(PluginCalls owner) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._gate)
                if (--owner._active == 0 && owner._stopping) owner._drained.SetResult();
        }
    }
}
