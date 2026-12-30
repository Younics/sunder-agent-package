using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Protocol;
using Sunder.Sdk.Logging;

namespace Sunder.Package.Agent.Services;

// The durable ledger contains claims only. Keep each process-local capability
// with its original invocation until the batch, suspension or approval ends.
internal sealed class AgentPreparedTools
{
    private sealed class Entry(AgentToolInvocationReference invocation, IPackageEventLogger? events)
    {
        internal AgentToolInvocationReference Invocation { get; } = invocation;
        internal IReadOnlyList<string>? Capabilities { get; set; }
        internal (AgentDurableRunKey Run, Guid UserTurnId)? Suspension { get; set; }

        internal ValueTask ReleaseAsync()
            => ReleaseAuthorityAsync(Invocation, Capabilities ?? [], events);
    }

    private readonly Dictionary<Guid, Entry> _entries = [];

    internal void Bind(Guid id, AgentToolInvocationReference invocation, IPackageEventLogger? events)
    {
        lock (_entries) _entries.Add(id, new Entry(invocation, events));
    }

    internal AgentToolInvocationReference? Invocation(Guid id)
    {
        lock (_entries) return _entries.GetValueOrDefault(id)?.Invocation;
    }

    internal IReadOnlyList<string>? Capabilities(Guid id)
    {
        lock (_entries) return _entries.GetValueOrDefault(id)?.Capabilities;
    }

    internal void Retain(Guid id, AgentToolInvocationReference invocation, IReadOnlyList<string> capabilities)
    {
        lock (_entries)
        {
            if (!_entries.TryGetValue(id, out var entry) || !ReferenceEquals(entry.Invocation, invocation)
                || entry.Capabilities is not null)
                throw new InvalidOperationException("Temporary access requires the original prepared tool invocation.");
            entry.Capabilities = capabilities;
        }
    }

    // Mark before committing the suspension so a concurrent stop or decision
    // cannot miss the handoff. A failed commit is still drained by the batch.
    internal void Suspend(Guid id, AgentDurableRunKey run, Guid userTurnId)
    {
        lock (_entries) _entries[id].Suspension = (run, userTurnId);
    }

    internal void Claim(Guid id)
    {
        lock (_entries)
            if (_entries.TryGetValue(id, out var entry)) entry.Suspension = null;
    }

    internal ValueTask ReleaseAsync(Guid id)
    {
        Entry? entry;
        lock (_entries) _entries.Remove(id, out entry);
        return entry?.ReleaseAsync() ?? ValueTask.CompletedTask;
    }

    internal async ValueTask ReleaseSuspensionsAsync(Func<(AgentDurableRunKey Run, Guid UserTurnId), bool> ended)
    {
        KeyValuePair<Guid, Entry>[] removed;
        lock (_entries)
        {
            removed = _entries.Where(pair => pair.Value.Suspension is { } key && ended(key)).ToArray();
            foreach (var pair in removed) _entries.Remove(pair.Key);
        }
        foreach (var pair in removed)
            await pair.Value.ReleaseAsync().ConfigureAwait(false);
    }

    // Record committed transitions under the session gates, then release after
    // leaving them, including when a stop callback or command journal fails.
    internal sealed class StoppedRuns(AgentPreparedTools owner, AgentActiveRunRegistry.CancellationBatch cancellations)
        : IAsyncDisposable
    {
        private readonly HashSet<AgentDurableRunKey> _keys = [];

        internal void Record(AgentRunTransitionResult transition)
        {
            Record(transition.Run.Key);
            foreach (var child in transition.EndedChildren) Record(child.Run.Key);
        }

        private void Record(AgentDurableRunKey key)
        {
            if (_keys.Add(key)) cancellations.Retire(key);
        }

        public async ValueTask DisposeAsync()
        {
            await cancellations.SignalAsync().ConfigureAwait(false);
            if (_keys.Count != 0)
                await owner.ReleaseSuspensionsAsync(item => _keys.Contains(item.Run)).ConfigureAwait(false);
        }
    }

    internal static ValueTask ReleaseAuthorityAsync(
        AgentToolInvocationReference invocation, IReadOnlyList<string> capabilities, IPackageEventLogger? events)
        => invocation.ExecutionTarget?.SupportsFacet(AgentExecutionFacetIds.ResourceAuthority) == true
           && invocation.ExecutionTargetProvider is { } target
            ? AgentResourceAuthority.ReleaseAsync(target.Reference, capabilities, events, target.PackageId)
            : ValueTask.CompletedTask;
}
