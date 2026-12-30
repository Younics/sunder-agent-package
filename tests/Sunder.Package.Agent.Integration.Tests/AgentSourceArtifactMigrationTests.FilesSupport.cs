using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sunder.Sdk.Rpc;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed partial class AgentSourceArtifactMigrationTests
{
    private sealed class FilesTargetProbe(ISunderRpcServiceHandler inner) : ISunderRpcServiceHandler, ISunderRpcDeclaredErrorMetadata
    {
        internal bool EmptyFacets;
        internal string? OmittedFacet;
        internal bool DisableShell;
        internal Action<JsonElement>? BeforeWrite;
        internal Action? AfterReserve;
        internal FilesCallGate? BlockRead;
        internal FilesCallGate? BlockResolutionReply;
        internal FilesCallGate? BlockCommandStart;
        internal FilesCallGate? BlockNextCancel;
        internal bool LoseCommandStartReply;
        internal Guid? UnretainedCommand;
        internal ConcurrentQueue<(string Method, JsonElement Request, JsonElement Response)> Calls { get; } = new();
        public IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>> DeclaredErrors => ((ISunderRpcDeclaredErrorMetadata)inner).DeclaredErrors;
        public async ValueTask<JsonElement> InvokeUnaryAsync(SunderRpcInvocationContext context, string serviceId, string methodId, JsonElement request, CancellationToken token = default)
        {
            var gate = methodId switch
            {
                "read-file" => BlockRead,
                "start-command" => BlockCommandStart,
                "cancel-command" => Interlocked.Exchange(ref BlockNextCancel, null),
                _ => null,
            };
            if (gate is not null)
            {
                gate.Started.TrySetResult();
                try { await gate.Release.Task.WaitAsync(token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { gate.Cancelled.TrySetResult(); throw; }
            }
            if (methodId == "write-file") BeforeWrite?.Invoke(request);
            if (methodId == "read-command" && UnretainedCommand is { } missing
                && request.GetProperty("ticket").GetProperty("ticketId").GetGuid() == missing)
                throw new SunderRpcException(new(SunderRpcErrorKind.Domain, "agent.execution.command-unavailable", "Ticket no longer retained."));
            var value = await inner.InvokeUnaryAsync(context, serviceId, methodId, request, token);
            if (methodId == "reserve-command") AfterReserve?.Invoke();
            if (methodId == "describe" && (EmptyFacets || OmittedFacet is not null || DisableShell))
            {
                var rewritten = JsonNode.Parse(value.GetRawText())!;
                if (EmptyFacets) rewritten["facets"] = new JsonArray();
                else if (OmittedFacet is { } omitted)
                    rewritten["facets"] = JsonSerializer.SerializeToNode(value.GetProperty("facets").EnumerateArray()
                        .Where(facet => facet.GetString() != omitted));
                if (DisableShell) rewritten["supportsShell"] = false;
                value = JsonSerializer.SerializeToElement(rewritten);
            }
            Calls.Enqueue((methodId, request.Clone(), value.Clone()));
            if (methodId == "resolve-file" && BlockResolutionReply is { } reply)
            {
                reply.Started.TrySetResult();
                await reply.Release.Task.WaitAsync(token);
            }
            if (methodId == "start-command" && LoseCommandStartReply)
                throw new IOException("The target accepted Start but its reply was lost.");
            return value;
        }
        public IAsyncEnumerable<JsonElement> InvokeServerStreamAsync(SunderRpcInvocationContext context, string serviceId, string methodId, JsonElement request, CancellationToken token = default)
            => inner.InvokeServerStreamAsync(context, serviceId, methodId, request, token);
    }

    private sealed class FilesCallGate
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class FilesRpcObserver(ISunderRpcClient inner, string methodToInvalidate = "read-file") : ISunderRpcClient
    {
        internal ConcurrentBag<Scope> Scopes { get; } = [];
        internal Func<SunderRpcProviderSnapshot, SunderRpcProviderSnapshot>? Transform;
        internal SunderRpcErrorKind? LookupFailure;
        internal bool InvalidateAfterInvoke;
        private string MethodToInvalidate => methodToInvalidate;
        internal int UnscopedLookups;
        private int _unscopedInvocations;
        internal int ActiveWatches;
        internal void AssertScopedOperations()
        {
            // Shared DI metadata observation may query outside an invocation.
            // Actual invocation/stream dispatch must always use an owned scope.
            Assert.Equal(0, Volatile.Read(ref _unscopedInvocations));
        }
        public async ValueTask<ISunderRpcCallScope> CreateCallScopeAsync(SunderRpcCallOptions? options = null, CancellationToken cancellationToken = default)
        {
            var scope = new Scope(this, await inner.CreateCallScopeAsync(options, cancellationToken)); Scopes.Add(scope); return scope;
        }
        public async ValueTask<SunderRpcProviderSnapshot?> GetProviderAsync(SunderRpcEndpointReference endpoint, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref UnscopedLookups);
            var value = await inner.GetProviderAsync(endpoint, cancellationToken);
            if (value is not null) Assert.Equal(endpoint, value.Endpoint);
            return value;
        }
        public ValueTask<bool> TryReportInvariantViolationAsync(SunderRpcEndpointReference endpoint, Exception exception, CancellationToken cancellationToken = default)
            => inner.TryReportInvariantViolationAsync(endpoint, exception, cancellationToken);
        public ValueTask<SunderRpcCatalogSnapshot> DiscoverAsync(string contractId, CancellationToken cancellationToken = default) => inner.DiscoverAsync(contractId, cancellationToken);
        public async IAsyncEnumerable<SunderRpcCatalogEvent> WatchAsync(long afterRevision, long afterSequence, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref ActiveWatches);
            try { await foreach (var item in inner.WatchAsync(afterRevision, afterSequence, cancellationToken)) yield return item; }
            finally { Interlocked.Decrement(ref ActiveWatches); }
        }
        public ValueTask<JsonElement> InvokeAsync(SunderRpcEndpointReference endpoint, string serviceId, string methodId, JsonElement request, SunderRpcCallOptions? options = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _unscopedInvocations);
            throw new InvalidOperationException("Service invocations must use an owned scope.");
        }
        public IAsyncEnumerable<JsonElement> SubscribeAsync(SunderRpcEndpointReference endpoint, string serviceId, string methodId, JsonElement request, SunderRpcCallOptions? options = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _unscopedInvocations);
            throw new InvalidOperationException("Service streams must use an owned scope.");
        }

        internal sealed class Scope(FilesRpcObserver owner, ISunderRpcCallScope innerScope) : ISunderRpcCallScope
        {
            internal DateTimeOffset CreatedAtUtc { get; } = DateTimeOffset.UtcNow;
            internal bool Disposed;
            public DateTimeOffset DeadlineUtc => innerScope.DeadlineUtc;
            public async ValueTask DisposeAsync() { await innerScope.DisposeAsync(); Disposed = true; }
            public ValueTask<ISunderRpcCallScope> CreateCallScopeAsync(SunderRpcCallOptions? options = null, CancellationToken cancellationToken = default)
                => owner.CreateCallScopeAsync(options, cancellationToken);
            public async ValueTask<SunderRpcProviderSnapshot?> GetProviderAsync(SunderRpcEndpointReference endpoint, CancellationToken cancellationToken = default)
            {
                if (owner.LookupFailure is { } kind) throw new SunderRpcException(new(kind, "files.test.lookup", "Controlled lookup failure."));
                var value = await innerScope.GetProviderAsync(endpoint, cancellationToken);
                return value is not null && owner.Transform is { } transform ? transform(value) : value;
            }
            public ValueTask<bool> TryReportInvariantViolationAsync(SunderRpcEndpointReference endpoint, Exception exception, CancellationToken cancellationToken = default)
                => innerScope.TryReportInvariantViolationAsync(endpoint, exception, cancellationToken);
            public ValueTask<SunderRpcCatalogSnapshot> DiscoverAsync(string contractId, CancellationToken cancellationToken = default) => innerScope.DiscoverAsync(contractId, cancellationToken);
            public IAsyncEnumerable<SunderRpcCatalogEvent> WatchAsync(long afterRevision, long afterSequence, CancellationToken cancellationToken = default) => innerScope.WatchAsync(afterRevision, afterSequence, cancellationToken);
            public async ValueTask<JsonElement> InvokeAsync(SunderRpcEndpointReference endpoint, string serviceId, string methodId, JsonElement request, SunderRpcCallOptions? options = null, CancellationToken cancellationToken = default)
            {
                ObjectDisposedException.ThrowIf(Disposed, this);
                var value = await innerScope.InvokeAsync(endpoint, serviceId, methodId, request, options, cancellationToken);
                if (methodId == owner.MethodToInvalidate && owner.InvalidateAfterInvoke) owner.Transform = provider => provider with { SessionGeneration = provider.SessionGeneration + 1 };
                return value;
            }
            public IAsyncEnumerable<JsonElement> SubscribeAsync(SunderRpcEndpointReference endpoint, string serviceId, string methodId, JsonElement request, SunderRpcCallOptions? options = null, CancellationToken cancellationToken = default)
            {
                ObjectDisposedException.ThrowIf(Disposed, this);
                return innerScope.SubscribeAsync(endpoint, serviceId, methodId, request, options, cancellationToken);
            }
            public ValueTask<SunderRpcContentReference> RegisterContentAsync(SunderRpcEndpointReference endpoint, Stream source, SunderRpcContentRegistrationOptions options, CancellationToken cancellationToken = default)
            {
                ObjectDisposedException.ThrowIf(Disposed, this);
                return innerScope.RegisterContentAsync(endpoint, source, options, cancellationToken);
            }
            public ValueTask<SunderRpcContentReference> RegisterContentFileAsync(SunderRpcEndpointReference endpoint, string path, SunderRpcContentRegistrationOptions options, CancellationToken cancellationToken = default)
            {
                ObjectDisposedException.ThrowIf(Disposed, this);
                return innerScope.RegisterContentFileAsync(endpoint, path, options, cancellationToken);
            }
            public ValueTask<Stream> OpenContentAsync(SunderRpcContentReference reference, CancellationToken cancellationToken = default)
            {
                ObjectDisposedException.ThrowIf(Disposed, this);
                return innerScope.OpenContentAsync(reference, cancellationToken);
            }
        }
    }
}
