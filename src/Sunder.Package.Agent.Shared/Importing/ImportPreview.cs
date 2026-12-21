using Sunder.Sdk.Packaging;

namespace Sunder.Package.Agent.Shared.Importing;

// Only display metadata crosses the package boundary. The position in this
// particular preview identifies the exact staged item, even for duplicate names.
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record ImportCandidate(string Key, string Name, string Source, bool ReplacesExisting);

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record ImportPreview(Guid Id, IReadOnlyList<ImportCandidate> Items, int Skipped = 0, bool MissingCredentials = false);

// A Worker keeps at most one completed scan. A disconnected settings view
// cannot leave credentials or staging directories behind indefinitely.
[SunderPackageCodeRole(SunderPackageCodeRole.Worker)]
internal sealed class PendingImport<T>(Func<string, Exception> error, Action<T>? cleanup = null,
    TimeProvider? timeProvider = null) : IDisposable
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly object _gate = new();
    private Guid _latestScan;
    private Batch? _pending;
    private bool _disposed;

    // A slow scan from a previous view must never displace a newer review.
    internal Guid BeginScan(CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _latestScan = Guid.NewGuid();
        }
    }

    internal ImportPreview Publish(Guid id, IReadOnlyList<(ImportCandidate Item, T Value)> entries,
        int skipped = 0, bool missingCredentials = false)
    {
        var preview = new ImportPreview(id, entries.Select(e => e.Item).ToArray(), skipped, missingCredentials);
        Batch? previous;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (id == Guid.Empty || id != _latestScan)
                throw error("A newer scan has replaced this one.");
            _latestScan = Guid.Empty;
            previous = _pending;
            _pending = entries.Count == 0 ? null : new Batch(preview, entries.Select(e => e.Value).ToArray(),
                cleanup, _clock.GetTimestamp(), _clock.CreateTimer(_ => Discard(id), null, Lifetime, Timeout.InfiniteTimeSpan));
        }
        previous?.Dispose();
        return preview;
    }

    internal async Task<TResult> ApplyAsync<TResult>(Guid id, IReadOnlyList<int> indexes,
        Func<IReadOnlyList<T>, ImportPreview, Task<TResult>> apply, CancellationToken token)
    {
        using var batch = Take(id) ?? throw error("This import review is no longer available. Scan again.");
        token.ThrowIfCancellationRequested();
        if (_clock.GetElapsedTime(batch.Created) >= Lifetime)
            throw error("This import review has expired. Scan again.");
        if (indexes is not { Count: > 0 } || indexes.Count > batch.Values.Length)
            throw error("Select at least one item from this review.");
        var selected = new T[indexes.Count];
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < selected.Length; i++)
        {
            var index = indexes[i];
            if ((uint)index >= (uint)batch.Values.Length || !keys.Add(batch.Preview.Items[index].Key))
                throw error("Select at most one source for each item in this review.");
            selected[i] = batch.Values[index];
        }
        return await apply(selected, batch.Preview).ConfigureAwait(false);
    }

    internal void Discard(Guid id) => Take(id)?.Dispose();

    private Batch? Take(Guid id)
    {
        lock (_gate)
        {
            if (_pending is not { } batch || batch.Preview.Id != id) return null;
            _pending = null;
            return batch;
        }
    }

    public void Dispose()
    {
        Batch? batch;
        lock (_gate)
        {
            _disposed = true;
            batch = _pending;
            _pending = null;
        }
        batch?.Dispose();
    }

    private sealed class Batch(ImportPreview preview, T[] values, Action<T>? cleanup, long created, ITimer timer) : IDisposable
    {
        internal ImportPreview Preview { get; } = preview;
        internal T[] Values { get; } = values;
        internal long Created { get; } = created;

        public void Dispose()
        {
            timer.Dispose();
            if (cleanup is not null)
                foreach (var value in Values) cleanup(value);
        }
    }
}
