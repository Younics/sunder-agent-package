using System.Threading.Channels;
using Sunder.Package.Agent.HistorySearch;

namespace Sunder.Package.Agent.Tests;

internal static class HistorySearchTestReadiness
{
    internal static async Task WaitAsync(
        HistorySearchStore projection,
        HistorySearchRuntimeState runtimeState,
        HistorySearchService search,
        string queryForOneResult,
        int expectedDocumentCount,
        TimeSpan? timeout = null)
    {
        var deadline = timeout ?? TimeSpan.FromSeconds(30);
        using var deadlineCancellation = new CancellationTokenSource(deadline);
        var changes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
        void OnStatusChanged(HistorySearchStatus _) => changes.Writer.TryWrite(true);

        var lastResultCount = -1;
        runtimeState.Changed += OnStatusChanged;
        try
        {
            while (true)
            {
                var snapshot = projection.GetSnapshot();
                var pin = projection.TryPinActiveProjection();
                var status = runtimeState.Current;
                if (snapshot.ActiveTextGenerationId is { } activeGeneration
                    && pin?.TextGenerationId == activeGeneration
                    && snapshot.DocumentCount == expectedDocumentCount
                    && snapshot.LastReconciledAtUtc is not null
                    && status.Availability == HistorySearchAvailability.Ready
                    && status.TextGeneration == activeGeneration
                    && status.IndexedDocuments == expectedDocumentCount
                    && status.PendingChanges == 0
                    && status.LastReconciledAtUtc == snapshot.LastReconciledAtUtc)
                {
                    var response = await search.SearchAsync(
                        new HistorySearchRequest(queryForOneResult),
                        deadlineCancellation.Token);
                    lastResultCount = response.Results.Count;
                    if (!response.IsPartial
                        && response.Status.Availability == HistorySearchAvailability.Ready
                        && response.Status.TextGeneration == activeGeneration
                        && response.Results.Count == 1)
                    {
                        return;
                    }
                }

                await changes.Reader.ReadAsync(deadlineCancellation.Token);
            }
        }
        catch (OperationCanceledException) when (deadlineCancellation.IsCancellationRequested)
        {
            var snapshot = projection.GetSnapshot();
            var status = runtimeState.Current;
            throw new TimeoutException(
                $"History Search did not become ready within {deadline}. "
                + $"Projection generation={snapshot.ActiveTextGenerationId?.ToString() ?? "none"}, "
                + $"status generation={status.TextGeneration?.ToString() ?? "none"}, "
                + $"availability={status.Availability}, projection documents={snapshot.DocumentCount}, "
                + $"status documents={status.IndexedDocuments}, pending={status.PendingChanges}, "
                + $"projection reconciled={snapshot.LastReconciledAtUtc?.ToString("O") ?? "never"}, "
                + $"status reconciled={status.LastReconciledAtUtc?.ToString("O") ?? "never"}, "
                + $"last search results={lastResultCount}, indexing failure={status.FailureCode ?? "none"}.");
        }
        finally
        {
            runtimeState.Changed -= OnStatusChanged;
            changes.Writer.TryComplete();
        }
    }
}
