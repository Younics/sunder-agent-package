using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Sunder.Package.Agent.Shared.Execution;

namespace Sunder.Package.Agent.Execution.Docker;

// One scheduler per Worker catalog. Only admission uses the caller's lifetime.
// Watchers share one invalidation signal and read the latest bounded snapshot.
internal sealed class DockerImagePullQueue
{
    internal const int Capacity = 32;
    private readonly object _gate = new();
    private readonly List<Job> _jobs = [];
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Guid _version = Guid.NewGuid();
    private Task _pump = Task.CompletedTask;
    private bool _draining;
    private bool _stopping;

    internal (Guid Version, DockerImagePull[] Pulls) Snapshot()
    {
        lock (_gate)
        {
            return (_version, _jobs.Select(job => new DockerImagePull(
                job.Id, job.Reference, job.Stop is null, job.Cancellation is not null)).ToArray());
        }
    }

    internal async IAsyncEnumerable<Guid> WatchAsync([EnumeratorCancellation] CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Guid version;
            Task next;
            lock (_gate)
            {
                if (_stopping) yield break;
                version = _version;
                next = _changed.Task;
            }
            yield return version;
            await next.WaitAsync(token).ConfigureAwait(false);
        }
    }

    internal void Changed()
    {
        lock (_gate)
        {
            _version = Guid.NewGuid();
            _changed.TrySetResult();
            _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    internal bool Active(string reference)
    {
        lock (_gate) return _jobs.Any(job => StringComparer.OrdinalIgnoreCase.Equals(job.Reference, reference));
    }

    // Called under the catalog mutation gate, after resolving the configured image.
    internal Guid Start(string reference, DockerImageCatalogService catalog, ILogger logger, CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_stopping)
                throw new DockerExecutionDomainException("docker.pull.stopping", "Docker execution is stopping.", true);
            var duplicate = _jobs.Find(job => StringComparer.OrdinalIgnoreCase.Equals(job.Reference, reference));
            if (duplicate is not null) return duplicate.Id;
            if (_jobs.Count >= Capacity)
                throw new DockerExecutionDomainException("docker.pull.busy", "The Docker image pull queue is full.", true);
            var job = new Job(reference, catalog, logger);
            _jobs.Add(job);
            if (!_draining)
            {
                _draining = true;
                _pump = AgentServiceOwnedTask.Run(DrainAsync);
            }
            Changed();
            return job.Id;
        }
    }

    internal bool Cancel(Guid id)
    {
        lock (_gate)
        {
            var job = _jobs.Find(candidate => candidate.Id == id);
            if (job is null) return false;
            if (job.Stop is null) _jobs.Remove(job);
            else job.Cancellation ??= job.Stop.CancelAsync();
            Changed();
            return true;
        }
    }

    internal Task StopAsync()
    {
        lock (_gate)
        {
            if (!_stopping)
            {
                _stopping = true;
                _jobs.RemoveAll(job => job.Stop is null);
                if (_jobs.Count > 0) Cancel(_jobs[0].Id);
                Changed();
            }
            return _pump;
        }
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            Job job;
            using var stop = new CancellationTokenSource();
            lock (_gate)
            {
                if (_jobs.Count == 0)
                {
                    _draining = false;
                    return;
                }
                job = _jobs[0];
                job.Stop = stop;
                Changed();
            }

            try
            {
                await job.Catalog.PullImageAsync(job.Reference, cancellationToken: stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception error)
            {
                job.Logger.LogError(error, "Docker image pull {PullId} failed.", job.Id);
            }

            lock (_gate)
            {
                _jobs.RemoveAt(0);
                Changed();
            }
            if (job.Cancellation is not null)
            {
                try { await job.Cancellation.ConfigureAwait(false); }
                catch (Exception error) { job.Logger.LogWarning(error, "Docker pull cancellation failed for {PullId}.", job.Id); }
            }
        }
    }

    private sealed class Job(string reference, DockerImageCatalogService catalog, ILogger logger)
    {
        internal Guid Id { get; } = Guid.NewGuid();
        internal string Reference { get; } = reference;
        internal DockerImageCatalogService Catalog { get; } = catalog;
        internal ILogger Logger { get; } = logger;
        internal CancellationTokenSource? Stop { get; set; }
        internal Task? Cancellation { get; set; }
    }
}
