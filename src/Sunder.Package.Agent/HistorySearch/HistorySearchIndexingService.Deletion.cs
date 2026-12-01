namespace Sunder.Package.Agent.HistorySearch;

internal sealed partial class HistorySearchIndexingService
{
    public void DeleteSessionData(Guid sessionId)
        => DeleteSessionDataAsync(sessionId).GetAwaiter().GetResult();

    private async Task DeleteSessionDataAsync(Guid sessionId)
    {
        await WaitForPreparationAsync(CancellationToken.None).ConfigureAwait(false);
        await _semanticChangeGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await SemanticFence.SuspendAndDrainAsync().ConfigureAwait(false);
            await _operationGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                var projectionChanged = false;
                try
                {
                    projectionChanged = Projection.DeleteSessionDocuments(sessionId);
                    if (projectionChanged && Projection.GetSnapshot().ActiveTextGenerationId is null)
                    {
                        lock (_pendingLock)
                        {
                            _rebuildRequested = true;
                            _startupReconciliationRequired = false;
                            _manuallyCleared = false;
                        }
                    }
                }
                catch (Exception exception)
                {
                    if (!Projection.TryRecover(exception))
                    {
                        throw;
                    }
                    lock (_pendingLock)
                    {
                        _rebuildRequested = true;
                        _startupReconciliationRequired = false;
                        _manuallyCleared = false;
                    }
                    projectionChanged = true;
                }
                var configuration = Projection.GetConfiguration();
                SemanticFence.Activate(configuration.Revision);
                if (projectionChanged)
                {
                    State.RefreshProjection();
                }
            }
            catch
            {
                SemanticFence.Activate(Projection.GetConfiguration().Revision);
                throw;
            }
            finally
            {
                _operationGate.Release();
            }
        }
        finally
        {
            _semanticChangeGate.Release();
        }
        Signal();
    }
}
