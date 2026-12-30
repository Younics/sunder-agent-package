namespace Sunder.Package.Agent.HistorySearch;

internal sealed partial class HistorySearchIndexingService
{
    private Task _preparation = Task.CompletedTask;
    private Task? _drain;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await StartInBackgroundAsync(cancellationToken).ConfigureAwait(false);
        await WaitForPreparationAsync(cancellationToken).ConfigureAwait(false);
    }

    internal Task WaitForPreparationAsync(CancellationToken token)
        => Volatile.Read(ref _preparation).WaitAsync(token);

    internal async Task StartInBackgroundAsync(CancellationToken cancellationToken, Guid? runtimeEpoch = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
            {
                return;
            }

            await DrainCurrentWorkerAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (_lifetime.IsCancellationRequested)
            {
                _lifetime.Dispose();
                _lifetime = new();
                _signal = CreateSignalChannel();
            }

            _started = true;
            var signal = _signal;
            var lifetime = _lifetime;
            var preparation = Shared.Execution.AgentServiceOwnedTask.Run(async () =>
            {
                lifetime.Token.ThrowIfCancellationRequested();
                if (runtimeEpoch is { } epoch) BindRuntimeGeneration(epoch);
                await PrepareStartupAsync().ConfigureAwait(false);
            });
            Volatile.Write(ref _preparation, preparation);
            _worker = Shared.Execution.AgentServiceOwnedTask.Run(async () =>
            {
                try
                {
                    await preparation.ConfigureAwait(false);
                    await RunAsync(signal, lifetime.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
                catch (Exception error) { PublishIndexingFailure(error); }
            });
            signal.Writer.TryWrite(true);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (!_started && _worker is null)
            {
                return;
            }
            _started = false;
            await DrainCurrentWorkerAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycleGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _sessions.TurnMutated -= OnTurnMutated;
            _sessions.TranscriptReset -= OnTranscriptReset;
            _sessions.SessionChanged -= OnSessionChanged;
            _workspaces.WorkspacesChanged -= OnWorkspacesChanged;
            _started = false;
            try { await DrainCurrentWorkerAsync(CancellationToken.None).ConfigureAwait(false); }
            finally
            {
                _operationGate.Dispose();
                _semanticChangeGate.Dispose();
                _lifetime.Dispose();
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task<bool> EnforceLocalOnlyAtStartupAsync()
    {
        var suspended = false;
        try
        {
            await SemanticFence.SuspendAndDrainAsync().ConfigureAwait(false);
            suspended = true;
            var maintenance = Projection.EnforceLocalOnlyAutomaticMaintenance();
            SemanticFence.Activate(maintenance.Configuration.Revision);
            suspended = false;
            return maintenance.StaleTextGenerationInvalidated;
        }
        finally
        {
            if (suspended)
            {
                SemanticFence.Activate(Projection.GetConfiguration().Revision);
            }
        }
    }

    private async Task PrepareStartupAsync()
    {
        if (!Projection.IsAvailable)
        {
            return;
        }

        var staleGenerationInvalidated = await EnforceLocalOnlyAtStartupAsync().ConfigureAwait(false);
        var activeText = Projection.GetActiveTextGeneration();
        if (staleGenerationInvalidated)
        {
            State.Publish(status => status with
            {
                Availability = HistorySearchAvailability.Rebuilding,
                ProgressCompleted = 0,
                ProgressTotal = null,
                FailureCode = null,
                FailureMessage = null,
            });
            activeText = null;
        }
        _manuallyCleared = false;
        _rebuildRequested = activeText is null
                            || activeText.ExtractorVersion != HistorySearchVersions.Extractor
                            || activeText.RedactionVersion != HistorySearchVersions.Redaction
                            || Projection.WasRecovered;
        _startupReconciliationRequired = !_rebuildRequested && activeText is not null;
        if (_rebuildRequested)
        {
            State.Publish(status => status with
            {
                Availability = HistorySearchAvailability.Rebuilding,
                ProgressCompleted = 0,
                ProgressTotal = null,
                FailureCode = null,
                FailureMessage = null,
            });
        }
        else
        {
            State.Publish(status => status with
            {
                Availability = HistorySearchAvailability.Rebuilding,
                LexicalEnabled = true,
                ProgressCompleted = 0,
                ProgressTotal = null,
                FailureCode = null,
                FailureMessage = null,
            });
        }
    }

    private async Task DrainCurrentWorkerAsync(CancellationToken cancellationToken)
    {
        var worker = _worker;
        if (worker is null)
        {
            return;
        }

        var drain = _drain ??= Task.WhenAll(_lifetime.CancelAsync(), worker);
        _signal.Writer.TryComplete();
        try
        {
            await drain.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (drain.IsCanceled && !cancellationToken.IsCancellationRequested)
        {
        }
        // A cancelled waiter leaves the drain joinable. A failed shutdown
        // must also remain visible to later stop, restart and disposal calls.
        _drain = _worker = null;
    }
}
