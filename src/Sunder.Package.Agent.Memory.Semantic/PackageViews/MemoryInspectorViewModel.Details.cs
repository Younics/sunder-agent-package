using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Memory.Semantic.Services;

namespace Sunder.Package.Agent.Memory.Semantic.PackageViews;

public sealed partial class MemoryInspectorViewModel
{
    private void ClearSelectionRelations()
    {
        EvidenceItems.Clear();
        SupersededMemoryItems.Clear();
        SupersedingMemory = null;
        CorrectionLineageSummaryText = string.Empty;
        OnPropertyChanged(nameof(HasSupersedingMemory));
        OnPropertyChanged(nameof(HasSupersededMemories));
        OnPropertyChanged(nameof(HasCorrectionLineage));
    }

    private void StartMemoryDetailsLoad(MemoryListItemViewModel? selection)
    {
        var version = ++_memoryDetailsLoadVersion;
        if (selection is null)
        {
            ApplySelectionDetails(MemorySelectionDetails.Empty);
            return;
        }

        var semanticContext = _selectedSessionSemanticContext;
        _operations.Submit(
            MemoryRefreshOperation,
            cancellationToken => LoadSelectionDetailsAsync(
                selection,
                semanticContext,
                version,
                cancellationToken),
            ReconcileMemoryAsync);
    }

    private async Task LoadSelectionDetailsAsync(
        MemoryListItemViewModel selection,
        SemanticEmbeddingContext? semanticContext,
        int version,
        CancellationToken cancellationToken)
    {
        try
        {
            var details = await CaptureSelectionDetailsAsync(
                    selection,
                    semanticContext,
                    cancellationToken)
                .ConfigureAwait(false);
            await _uiDispatcher.InvokeAsync(() =>
            {
                if (!_disposed
                    && version == _memoryDetailsLoadVersion
                    && SelectedMemory?.MemoryId == selection.MemoryId)
                {
                    ApplySelectionDetails(details);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await _uiDispatcher.InvokeAsync(() =>
            {
                if (!_disposed && version == _memoryDetailsLoadVersion)
                {
                    StatusText = exception.Message;
                }
            }).ConfigureAwait(false);
        }
    }

    private async Task<MemorySelectionDetails> CaptureSelectionDetailsAsync(
        MemoryListItemViewModel? selection,
        SemanticEmbeddingContext? semanticContext,
        CancellationToken cancellationToken)
    {
        if (selection is null)
        {
            return MemorySelectionDetails.Empty;
        }

        // An expanded neighbor can be absent from the filtered page. Its lineage excludes the record itself.
        var details = await _memoryInspectorService.GetDetailsAsync(selection.MemoryId, cancellationToken).ConfigureAwait(false);
        var current = details.Memory is { } record && record.MemoryId == selection.MemoryId
            && record.SessionId == selection.Record.SessionId ? record : selection.Record;
        var indexTask = _memoryInspectorService.GetSemanticIndexStatusAsync(current, semanticContext, cancellationToken);
        var supersedingMemory = details.SupersedingMemory;
        var supersededMemories = details.SupersededMemories ?? [];
        var supersedingStatusTask = supersedingMemory is null
            ? Task.FromResult<MemorySemanticIndexStatusRecord?>(null)
            : GetSemanticIndexStatusAsync(supersedingMemory, semanticContext, cancellationToken);
        var supersededItemsTask = Task.WhenAll(supersededMemories.Select(async memory =>
            new MemoryListItemViewModel(
                memory,
                await _memoryInspectorService.GetSemanticIndexStatusAsync(
                        memory,
                        semanticContext,
                        cancellationToken)
                    .ConfigureAwait(false))));
        await Task.WhenAll(supersedingStatusTask, supersededItemsTask, indexTask).ConfigureAwait(false);
        return new MemorySelectionDetails(
            new MemoryListItemViewModel(current, await indexTask.ConfigureAwait(false)),
            (details.Evidence ?? [])
                .Select(item => new MemoryEvidenceItemViewModel(item))
                .ToArray(),
            supersedingMemory is null
                ? null
                : new MemoryListItemViewModel(
                    supersedingMemory,
                    (await supersedingStatusTask.ConfigureAwait(false))!),
            await supersededItemsTask.ConfigureAwait(false),
            details.CorrectionLineage?.Count ?? 0);
    }

    private async Task<MemorySemanticIndexStatusRecord?> GetSemanticIndexStatusAsync(
        StoredMemoryRecord memory,
        SemanticEmbeddingContext? semanticContext,
        CancellationToken cancellationToken)
        => await _memoryInspectorService.GetSemanticIndexStatusAsync(
                memory,
                semanticContext,
                cancellationToken)
            .ConfigureAwait(false);
}
