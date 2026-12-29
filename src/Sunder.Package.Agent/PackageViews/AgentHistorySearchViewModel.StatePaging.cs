using Sunder.Package.Agent.HistorySearch;
using Sunder.Package.Agent.Shared.Presentation;

namespace Sunder.Package.Agent.PackageViews;

public sealed partial class AgentHistorySearchViewModel
{
    private enum StatusRefreshKind
    {
        None,
        Search,
    }

    private async Task<bool> TryRefreshPrimaryStateAsync(int generation, CancellationToken cancellationToken)
    {
        using var read = ReplacementCancellation.CreateLinked(cancellationToken);
        lock (_refreshLock)
        {
            _lifetimeToken.ThrowIfCancellationRequested();
            if (generation != _stateGeneration) return false;
            _stateCancellation = read;
        }
        string? workspace;
        HistorySearchState state;
        try
        {
            workspace = await _selectionState.GetSelectedWorkspaceIdAsync(read.Token).ConfigureAwait(false);
            read.Token.ThrowIfCancellationRequested();
            lock (_refreshLock)
            {
                if (generation != _stateGeneration) return false;
                _requestedWorkspaceId = workspace;
            }
            state = await _gateway.LoadHistoryStateAsync(
                new HistorySearchStateRequest(IncludeAdvancedFilters: false, WorkspaceId: workspace),
                read.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (generation != Volatile.Read(ref _stateGeneration)
                                   && !cancellationToken.IsCancellationRequested && !PresentationExceptionPolicy.IsFatal(ex))
        {
            // A replaced Runtime may fail its outstanding read instead of replying.
            return false;
        }
        finally
        {
            Interlocked.CompareExchange(ref _stateCancellation, null, read);
        }

        var applied = false;
        await RunOnUiThreadAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (generation != Volatile.Read(ref _stateGeneration)) return;
            ApplyWorkspace(workspace, state);
            ApplyStatus(state.Status, establishRefreshBaseline: true);
            // A change racing this handoff either invalidates the initial read
            // or schedules a live refresh. Never lose it between those steps.
            lock (_refreshLock)
            {
                if (generation != _stateGeneration) return;
                _isInitialized = true;
                _contextRefreshPending = false;
                applied = true;
            }
        }).ConfigureAwait(false);
        return applied;
    }

    private async Task<HistorySearchState> LoadAdvancedStatePagesAsync(CancellationToken cancellationToken)
    {
        var loaded = await _gateway.LoadHistoryStateAsync(
            new HistorySearchStateRequest(IncludeAdvancedFilters: true),
            cancellationToken).ConfigureAwait(false);
        if (loaded.Continuation is null)
        {
            return loaded;
        }

        var sessions = loaded.Sessions.ToList();
        var seenSessionIds = sessions.Select(static option => option.Id).ToHashSet(StringComparer.Ordinal);
        var seenContinuations = new HashSet<string>(StringComparer.Ordinal);
        var continuation = loaded.Continuation;
        var pageCount = 1;
        while (continuation is not null
               && pageCount < HistorySearchLimits.MaximumAdvancedFilterPages
               && sessions.Count < HistorySearchLimits.MaximumAdvancedSessionOptions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!seenContinuations.Add(continuation))
            {
                throw new InvalidDataException("History session pagination returned a repeated continuation.");
            }
            var page = await _gateway.LoadHistoryStateAsync(
                new HistorySearchStateRequest(
                    Continuation: continuation,
                    Limit: Math.Min(
                        HistorySearchLimits.MaximumStateOptions,
                        HistorySearchLimits.MaximumAdvancedSessionOptions - sessions.Count),
                    IncludeAdvancedFilters: true),
                cancellationToken).ConfigureAwait(false);
            foreach (var session in page.Sessions.Take(
                         HistorySearchLimits.MaximumAdvancedSessionOptions - sessions.Count))
            {
                if (seenSessionIds.Add(session.Id))
                {
                    sessions.Add(session);
                }
            }
            loaded = loaded with { Status = page.Status };
            continuation = page.Continuation;
            pageCount++;
        }
        return loaded with { Sessions = sessions, Continuation = null };
    }

    private async Task LoadAdvancedFiltersAsync()
    {
        var current = ReplacementCancellation.CreateLinked(_lifetimeToken);
        var previous = Interlocked.Exchange(ref _advancedStateCancellation, current);
        CancelSafely(previous);
        var generation = Interlocked.Increment(ref _advancedStateGeneration);
        try
        {
            await RunOnUiThreadAsync(() => IsAdvancedLoading = true).ConfigureAwait(false);
            var loaded = await LoadAdvancedStatePagesAsync(current.Token).ConfigureAwait(false);
            current.Token.ThrowIfCancellationRequested();
            await RunOnUiThreadAsync(() =>
            {
                if (IsAdvancedExpanded
                    && generation == Volatile.Read(ref _advancedStateGeneration))
                {
                    ApplyAdvancedState(loaded);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested)
        {
        }
        catch (Exception) when (!_lifetime.IsCancellationRequested)
        {
            await RunOnUiThreadAsync(() =>
            {
                if (IsAdvancedExpanded
                    && generation == Volatile.Read(ref _advancedStateGeneration))
                {
                    RuntimeNotice = "Advanced filters could not be loaded. Local search remains available.";
                    NotifyResultStateChanged();
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            await RunOnUiThreadAsync(() =>
            {
                if (generation == Volatile.Read(ref _advancedStateGeneration))
                {
                    IsAdvancedLoading = false;
                }
            }).ConfigureAwait(false);
            Interlocked.CompareExchange(ref _advancedStateCancellation, null, current);
            current.Dispose();
        }
    }

    private async Task ResnapshotCurrentContextAsync(int generation)
    {
        try
        {
            if (!await TryRefreshPrimaryStateAsync(generation, _lifetimeToken).ConfigureAwait(false)) return;
            await SearchAsync(append: false, TimeSpan.Zero, _lifetimeToken, generation).ConfigureAwait(false);
            if (IsAdvancedExpanded && generation == Volatile.Read(ref _stateGeneration))
            {
                _ = LoadAdvancedFiltersAsync();
            }
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (!_lifetime.IsCancellationRequested && !PresentationExceptionPolicy.IsFatal(ex))
        {
            await RunOnUiThreadAsync(() =>
            {
                string? workspace;
                lock (_refreshLock)
                {
                    if (_disposed || generation != _stateGeneration) return;
                    workspace = _requestedWorkspaceId;
                }
                ApplyWorkspace(workspace, null);
                lock (_refreshLock)
                {
                    if (_disposed || generation != _stateGeneration) return;
                    _contextRefreshPending = false;
                }
                RuntimeNotice = "History search could not refresh its current scope. Existing results are unchanged.";
                NotifyResultStateChanged();
            }).ConfigureAwait(false);
        }
    }

    private void ApplyWorkspace(string? workspace, HistorySearchState? loaded)
    {
        if (_currentWorkspaceId != workspace) _dateRangeSnapshot = null;
        _currentWorkspaceId = workspace;
        _currentWorkspaceName = loaded?.Workspaces.FirstOrDefault(option =>
            string.Equals(option.Id, workspace, StringComparison.OrdinalIgnoreCase))?.DisplayName;
        ReconcileCurrentWorkspaceSessionFilter();
        UpdateScopeContext();
    }

    private void ApplyAdvancedState(HistorySearchState loaded)
    {
        var selectedWorkspaceId = SelectedWorkspace?.Id;
        var selectedSessionId = SelectedSession?.Id;
        var selectedProfileId = SelectedProfile?.Id;
        var selectedSpecificWorkspaceWasRemoved = IsSpecificWorkspaceScope
                                                   && selectedWorkspaceId is not null
                                                   && !loaded.Workspaces.Any(option => string.Equals(
                                                       option.Id,
                                                       selectedWorkspaceId,
                                                       StringComparison.OrdinalIgnoreCase));
        _suppressSelectionChanges = true;
        try
        {
            ReplaceOptions(WorkspaceOptions, loaded.Workspaces.Select(static option =>
                new HistoryFilterOptionViewModel(option.Id, option.DisplayName, option.ParentId)));
            _allSessionOptions.Clear();
            _allSessionOptions.AddRange(loaded.Sessions.Select(static option =>
                new HistoryFilterOptionViewModel(option.Id, option.DisplayName, option.ParentId)));
            ReplaceOptions(ProfileOptions, new[] { new HistoryFilterOptionViewModel(string.Empty, "All profiles") }
                .Concat(loaded.Profiles.Select(static option =>
                    new HistoryFilterOptionViewModel(option.Id, option.DisplayName, option.ParentId))));
            var preferredWorkspaceId = SelectedScope?.Id == CurrentWorkspaceScopeId
                ? _currentWorkspaceId
                : selectedWorkspaceId;
            SelectedWorkspace = WorkspaceOptions.FirstOrDefault(option => string.Equals(
                                    option.Id,
                                    preferredWorkspaceId,
                                    StringComparison.OrdinalIgnoreCase))
                                ?? WorkspaceOptions.FirstOrDefault(option => string.Equals(
                                    option.Id,
                                    selectedWorkspaceId,
                                    StringComparison.OrdinalIgnoreCase))
                                ?? WorkspaceOptions.FirstOrDefault(option => string.Equals(
                                    option.Id,
                                    _currentWorkspaceId,
                                    StringComparison.OrdinalIgnoreCase))
                                ?? WorkspaceOptions.FirstOrDefault();
            SelectedProfile = ProfileOptions.FirstOrDefault(option => string.Equals(
                                  option.Id,
                                  selectedProfileId,
                                  StringComparison.OrdinalIgnoreCase))
                              ?? ProfileOptions.FirstOrDefault();
            RebuildSessionOptions(selectedSpecificWorkspaceWasRemoved ? null : selectedSessionId);
            if (selectedSpecificWorkspaceWasRemoved)
            {
                IncludeChildSessions = true;
            }
            _advancedFiltersLoaded = true;
        }
        finally
        {
            _suppressSelectionChanges = false;
        }
        UpdateScopeContext();
        UpdateDateValidation();
        UpdateActiveFilters();
        if (selectedSpecificWorkspaceWasRemoved)
        {
            ScheduleSearch(TimeSpan.Zero);
        }
    }

    private StatusRefreshKind ApplyStatus(HistorySearchStatus status, bool establishRefreshBaseline)
    {
        var runtimeChanged = !string.IsNullOrWhiteSpace(_appliedStatusRuntimeInstanceId)
                             && !string.Equals(
                                 _appliedStatusRuntimeInstanceId,
                                 status.RuntimeInstanceId,
                                 StringComparison.Ordinal);
        if (runtimeChanged)
        {
            _appliedStatusRevision = -1;
        }
        if (!runtimeChanged
            && string.Equals(_appliedStatusRuntimeInstanceId, status.RuntimeInstanceId, StringComparison.Ordinal)
            && status.Revision < _appliedStatusRevision)
        {
            return StatusRefreshKind.None;
        }

        var previous = _lastRefreshStatus;
        _appliedStatusRuntimeInstanceId = status.RuntimeInstanceId;
        _appliedStatusRevision = status.Revision;
        _lastRefreshStatus = status;
        IsUnavailable = status.Availability == HistorySearchAvailability.Unavailable;
        IndexStatusText = status.Availability is HistorySearchAvailability.Starting
                          || status.Availability == HistorySearchAvailability.Rebuilding
                          && status.TextGeneration is null
            ? "Preparing local history"
            : $"{status.IndexedDocuments:N0} local {(status.IndexedDocuments == 1 ? "item" : "items")}";
        RuntimeNotice = status switch
        {
            { Availability: HistorySearchAvailability.Unavailable } =>
                status.FailureMessage ?? "Local history search is temporarily unavailable.",
            { FailureCode: not null, TextGeneration: not null } =>
                "Using the last safe index. History maintenance will retry automatically.",
            { Availability: HistorySearchAvailability.Rebuilding, TextGeneration: not null } =>
                "Updating history...",
            { PendingChanges: > 0 } => "Updating history...",
            _ => string.Empty,
        };
        NotifyResultStateChanged();

        if (establishRefreshBaseline || previous is null || !_isInitialized)
        {
            return StatusRefreshKind.None;
        }
        if (!string.Equals(previous.RuntimeInstanceId, status.RuntimeInstanceId, StringComparison.Ordinal))
        {
            // AgentAppRuntimeGateway follows this status with one authoritative Runtime-change event.
            return StatusRefreshKind.None;
        }
        var noIndexBecameReady = previous.Availability == HistorySearchAvailability.Rebuilding
                                 && previous.TextGeneration is null
                                 && status.Availability == HistorySearchAvailability.Ready
                                 && status.TextGeneration is not null;
        var generationChanged = status.TextGeneration is not null
                                && previous.TextGeneration != status.TextGeneration;
        var projectionChanged = previous.ProjectionRevision != status.ProjectionRevision;
        var pendingChangesDrained = previous.PendingChanges > 0 && status.PendingChanges == 0;
        return noIndexBecameReady || generationChanged || projectionChanged || pendingChangesDrained
            ? StatusRefreshKind.Search
            : StatusRefreshKind.None;
    }

    private void OnHistoryStatusChanged(HistorySearchStatus status)
        => _ = RunOnUiThreadAsync(() =>
        {
            var refresh = ApplyStatus(status, establishRefreshBaseline: false);
            if (refresh != StatusRefreshKind.None)
            {
                QueueCurrentQueryRefresh();
            }
        });

    private void OnHistoryRuntimeChanged() => InvalidatePrimaryState(null);

    private void OnSelectedWorkspaceChanged(string? workspaceId)
        => InvalidatePrimaryState(workspaceId);

    private void InvalidatePrimaryState(string? workspaceId)
    {
        int generation;
        bool refresh;
        ReplacementCancellation? read;
        ReplacementCancellation? search;
        lock (_refreshLock)
        {
            // The first selection snapshot can confirm the in-flight request.
            if (_disposed || workspaceId is not null
                && string.Equals(_requestedWorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase)) return;
            _requestedWorkspaceId = workspaceId;
            generation = Interlocked.Increment(ref _stateGeneration);
            read = Interlocked.Exchange(ref _stateCancellation, null);
            refresh = _isInitialized;
            _contextRefreshPending = refresh;
            Interlocked.Increment(ref _searchGeneration);
            search = Interlocked.Exchange(ref _searchCancellation, null);
        }
        CancelSafely(read);
        CancelSafely(search);
        if (!refresh) return;
        _ = RunOnUiThreadAsync(() =>
        {
            if (_disposed || generation != Volatile.Read(ref _stateGeneration)) return;
            CancelAdvancedFilterLoad();
            IsAdvancedLoading = false;
            _advancedFiltersLoaded = false;
            _continuation = null;
            IsSearching = false;
            NotifyResultStateChanged();
            QueueCurrentQueryRefresh(generation);
        });
    }

    private void CancelAdvancedFilterLoad()
    {
        Interlocked.Increment(ref _advancedStateGeneration);
        var cancellation = Interlocked.Exchange(ref _advancedStateCancellation, null);
        CancelSafely(cancellation);
    }

    private void QueueCurrentQueryRefresh(int? stateGeneration = null)
    {
        var startWorker = false;
        lock (_refreshLock)
        {
            if (stateGeneration.HasValue)
            {
                if (stateGeneration != _stateGeneration) return;
                _queuedStateGeneration = stateGeneration;
            }
            if (!_refreshQueued)
            {
                _refreshQueued = true;
                startWorker = true;
            }
        }
        if (startWorker)
        {
            _ = RunCoalescedRefreshAsync();
        }
    }

    private async Task RunCoalescedRefreshAsync()
    {
        await Task.Yield();
        int? generation;
        lock (_refreshLock)
        {
            generation = _queuedStateGeneration;
            _queuedStateGeneration = null;
            _refreshQueued = false;
        }
        if (_disposed || !_isInitialized)
        {
            return;
        }
        if (generation is { } current)
        {
            await ResnapshotCurrentContextAsync(current).ConfigureAwait(false);
        }
        else
        {
            await SearchAsync(append: false, TimeSpan.Zero, _lifetimeToken).ConfigureAwait(false);
        }
    }
}
