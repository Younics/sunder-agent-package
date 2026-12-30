namespace Sunder.Package.Agent.Services;

// Only the first CancelAsync owns the callbacks. Keep its task so execution,
// Stop and shutdown can drain independently before the source is disposed.
internal sealed class AgentRuntimeWorkerCancellation(CancellationTokenSource? source = null) : IDisposable
{
    private readonly CancellationTokenSource _source = source ?? new();
    private Task? _callbacks;

    internal CancellationToken Token => _source.Token;
    internal bool IsCancellationRequested => _source.IsCancellationRequested;

    internal CancellationTokenRegistration Link(CancellationToken parent)
        => parent.Register(static state => _ = ((AgentRuntimeWorkerCancellation)state!).CancelAsync(), this);

    internal Task CancelAsync()
    {
        lock (_source)
            return _callbacks ??= _source.CancelAsync();
    }

    // Once execution is complete, a late Stop must not start new callbacks.
    internal Task Close()
    {
        lock (_source)
            return _callbacks ??= Task.CompletedTask;
    }

    public void Dispose()
    {
        Close();
        _source.Dispose();
    }
}
