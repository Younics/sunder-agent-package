namespace Sunder.Package.Agent.HistorySearch;

internal sealed partial class HistorySearchIndexingService
{
    private Guid? _runtimeEpoch;

    internal Guid? RuntimeEpoch => _runtimeEpoch;

    private void BindRuntimeGeneration(Guid epoch)
    {
        _authoritative.EnsureRuntimeGenerationCurrent();
        Projection.BindRuntimeEpoch(epoch, _authoritative.EnsureRuntimeGenerationCurrent);
        _runtimeEpoch = epoch;
    }

    internal void SignalStop() => _ = Volatile.Read(ref _lifetime).CancelAsync();
}
