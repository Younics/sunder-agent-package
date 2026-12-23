using Sunder.Package.Agent.Storage;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;
using AgentServices = Sunder.Generated.Packages.Younics_Ai_Agent_Services;

namespace Sunder.Package.Agent.Services;

internal sealed class AgentSessionCleanupDispatcher : IAsyncDisposable
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(30);

    private readonly AgentLocalStore _store;
    private readonly IServiceProviders<AgentServices.ISessionCleanerService> _cleaners;
    private readonly object _syncRoot = new();
    private readonly SemaphoreSlim _dispatchGate = new(1, 1);
    private readonly AgentDispatcherSignal _wakeSignal = new();

    private IReadOnlyDictionary<AgentSessionDataCleanerIdentity, ServiceProvider<AgentServices.ISessionCleanerService>>
        _activeCleaners = new Dictionary<AgentSessionDataCleanerIdentity, ServiceProvider<AgentServices.ISessionCleanerService>>();
    private CancellationTokenSource? _lifetime;
    private Task? _worker;
    private bool _startupRecoveryPending;
    private bool _disposed;

    public AgentSessionCleanupDispatcher(
        AgentLocalStore store,
        IServiceProviders<AgentServices.ISessionCleanerService> cleaners)
    {
        _store = store;
        _cleaners = cleaners;
        _store.SessionCleanupJobsChanged += Wake;
    }

    internal static async Task DispatchAvailableNowAsync(
        AgentLocalStore store,
        IServiceProviders<AgentServices.ISessionCleanerService> cleaners)
    {
        await using var dispatcher = new AgentSessionCleanupDispatcher(store, cleaners);
        await dispatcher.FlushAsync(CancellationToken.None).ConfigureAwait(false);
    }

    internal Task StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_syncRoot)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_worker is not null)
            {
                return Task.CompletedTask;
            }

            _lifetime = new CancellationTokenSource();
            _startupRecoveryPending = true;
            _worker = RunAsync(_lifetime.Token);
        }
        Wake();
        return Task.CompletedTask;
    }

    internal async Task StopAsync(CancellationToken cancellationToken = default)
    {
        Task? worker;
        CancellationTokenSource? lifetime;
        lock (_syncRoot)
        {
            worker = _worker;
            lifetime = _lifetime;
            if (lifetime is null)
            {
                return;
            }
            _worker = null;
            _lifetime = null;
        }

        await lifetime.CancelAsync().ConfigureAwait(false);
        Wake();
        try
        {
            if (worker is not null)
            {
                await worker.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested
                                                  && !cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            lifetime.Dispose();
        }
    }

    internal Task SignalStopAsync()
        => AgentRuntimeWorkerCancellation.SignalAsync(Volatile.Read(ref _lifetime));

    internal async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var recoveryPending = false;
        lock (_syncRoot)
        {
            if (_startupRecoveryPending)
            {
                var recovered = _store.RecoverSessionCleanupJobLeases(DateTimeOffset.UtcNow);
                _startupRecoveryPending = recovered == AgentLocalStore.MaxSessionCleanupJobsPerPass;
                recoveryPending = _startupRecoveryPending;
            }
        }

        var now = DateTimeOffset.UtcNow;
        var due = _store.HasDueSessionCleanupJobs(now);
        await ReconcileCleanersAsync(now, due, cancellationToken).ConfigureAwait(false);
        // New jobs signal the dispatcher after commit. Even a missed signal is
        // covered by the normal recovery scan, including retry and lease expiry.
        if (!due && !recoveryPending) return;

        await _dispatchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var dispatchPending = false;
        try
        {
            dispatchPending = await DispatchAvailableAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _dispatchGate.Release();
        }
        if (recoveryPending || dispatchPending)
        {
            Wake();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        lock (_syncRoot)
        {
            _disposed = true;
        }
        _store.SessionCleanupJobsChanged -= Wake;
        _dispatchGate.Dispose();
        _wakeSignal.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await _wakeSignal.WaitAsync(cancellationToken).ConfigureAwait(false);
                await FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                // Individual jobs remain durable; polling retries isolated dispatcher failures.
            }
        }
    }

    private async Task<bool> DispatchAvailableAsync(CancellationToken cancellationToken)
    {
        var dispatchCount = 0;
        var unavailable = new HashSet<AgentSessionDataCleanerIdentity>();
        while (dispatchCount < AgentLocalStore.MaxSessionCleanupJobsPerPass)
        {
            KeyValuePair<AgentSessionDataCleanerIdentity, ServiceProvider<AgentServices.ISessionCleanerService>>[] cleaners;
            lock (_syncRoot)
            {
                cleaners = _activeCleaners
                    .Where(item => !unavailable.Contains(item.Key))
                    .OrderBy(item => item.Key.PackageId, StringComparer.Ordinal)
                    .ThenBy(item => item.Key.CleanerId, StringComparer.Ordinal)
                    .ToArray();
            }

            var madeProgress = false;
            foreach (var (identity, reference) in cleaners)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (dispatchCount >= AgentLocalStore.MaxSessionCleanupJobsPerPass)
                {
                    return true;
                }

                var claim = _store.TryClaimSessionCleanupJob(
                    identity,
                    DateTimeOffset.UtcNow,
                    LeaseDuration);
                if (claim is null)
                {
                    continue;
                }
                madeProgress = true;
                _wakeSignal.RecordActivity();
                dispatchCount++;

                try
                {
                    await reference.Service.DeleteSessionAsync(claim.SessionId, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (reference.RetirementToken.IsCancellationRequested)
                    {
                        _store.ReleaseSessionCleanupJob(claim, DateTimeOffset.UtcNow);
                        unavailable.Add(identity);
                    }
                    else _store.CompleteSessionCleanupJob(claim, DateTimeOffset.UtcNow);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    _store.ReleaseSessionCleanupJob(claim, DateTimeOffset.UtcNow);
                    throw;
                }
                catch (Exception exception) when (reference.RetirementToken.IsCancellationRequested
                    || exception is SunderRpcException { Error.Kind: SunderRpcErrorKind.StaleEndpoint or SunderRpcErrorKind.Unavailable })
                {
                    _store.ReleaseSessionCleanupJob(claim, DateTimeOffset.UtcNow);
                    unavailable.Add(identity);
                }
                catch (Exception exception)
                {
                    _store.FailSessionCleanupJob(claim, exception, DateTimeOffset.UtcNow);
                }
            }

            if (!madeProgress)
            {
                return false;
            }
        }
        return true;
    }

    private async Task ReconcileCleanersAsync(DateTimeOffset now, bool due, CancellationToken cancellationToken)
    {
        var catalog = await _cleaners.ListAsync(cancellationToken).ConfigureAwait(false);
        // Even when idle, learn about new cleaners so deletion while a package
        // is offline still queues its job. Always rediscover before delivery.
        if (!due)
        {
            lock (_syncRoot)
            {
                if (catalog.Providers.Count == _activeCleaners.Count && catalog.Providers.All(provider =>
                    provider.State == ServiceProviderState.Active && _activeCleaners.Values.Any(previous =>
                        !previous.RetirementToken.IsCancellationRequested && previous.PackageId == provider.PackageId
                        && previous.ProviderId == provider.ProviderId && previous.ActivationId == provider.ActivationId
                        && previous.ActivationEpoch == provider.ActivationEpoch && previous.SessionGeneration == provider.SessionGeneration)))
                    return;
            }
        }
        var active = new Dictionary<
            AgentSessionDataCleanerIdentity,
            ServiceProvider<AgentServices.ISessionCleanerService>>();
        foreach (var provider in catalog.Providers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (provider.State != ServiceProviderState.Active) continue;
            try
            {
                var descriptor = await provider.Service.DescribeAsync(cancellationToken).ConfigureAwait(false);
                var packageId = provider.PackageId.Trim();
                var cleanerId = descriptor.Id?.Trim() ?? string.Empty;
                if (packageId.Length is < 1 or > 256 || cleanerId.Length is < 1 or > 512)
                {
                    continue;
                }
                active.TryAdd(new AgentSessionDataCleanerIdentity(packageId, cleanerId), provider);
            }
            catch (SunderRpcException exception) when (!cancellationToken.IsCancellationRequested
                && exception.Error.Kind is SunderRpcErrorKind.StaleEndpoint or SunderRpcErrorKind.Unavailable) { }
        }

        _store.RegisterSessionDataCleaners(active.Keys.ToArray(), now);
        lock (_syncRoot)
        {
            _activeCleaners = active;
        }
    }

    private void Wake() => _wakeSignal.Wake();
}
