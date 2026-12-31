using CommunityToolkit.Mvvm.Input;
using Sunder.Package.Agent.HistorySearch;

namespace Sunder.Package.Agent.PackageViews;

public sealed partial class AgentHistorySearchViewModel
{
    private async Task InitializeCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Preparation can overlap several changes. Only search once the
            // selected workspace and its metadata belong to the same read.
            int generation;
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                generation = Volatile.Read(ref _stateGeneration);
            } while (!await TryRefreshPrimaryStateAsync(generation, cancellationToken).ConfigureAwait(false));
            await SearchAsync(append: false, TimeSpan.Zero, cancellationToken, generation).ConfigureAwait(false);
        }
        finally
        {
            await RunOnUiThreadAsync(() =>
            {
                IsInitialLoading = false;
                NotifyResultStateChanged();
            }).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task SearchNowAsync()
    {
        _dateRangeSnapshot = null;
        await SearchAsync(append: false, TimeSpan.Zero, _lifetimeToken).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(CanLoadMore))]
    private async Task LoadMoreAsync()
        => await SearchAsync(append: true, TimeSpan.Zero, _lifetimeToken).ConfigureAwait(false);

    [RelayCommand]
    private async Task ClearQueryAsync()
    {
        if (!HasQuery)
        {
            return;
        }
        _suppressSelectionChanges = true;
        QueryText = string.Empty;
        _suppressSelectionChanges = false;
        _dateRangeSnapshot = null;
        NotifyQueryStateChanged();
        await SearchAsync(append: false, TimeSpan.Zero, _lifetimeToken).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task EscapeAsync()
    {
        if (HasQuery)
        {
            await ClearQueryAsync().ConfigureAwait(false);
            return;
        }
        if (IsAdvancedExpanded)
        {
            IsAdvancedExpanded = false;
        }
    }

    [RelayCommand]
    private async Task OpenResultAsync(AgentHistorySearchResultViewModel? result)
    {
        if (result is null)
        {
            return;
        }
        NavigationError = string.Empty;
        try
        {
            var opened = await _shellViewService.OpenViewPanelAsync(
                result.IsChildSession ? SubsessionsViewId : ChatViewId,
                HistorySearchNavigation.ToParameters(result.Hit),
                _lifetimeToken).ConfigureAwait(false);
            if (!opened)
            {
                await RunOnUiThreadAsync(() => NavigationError = result.IsChildSession
                        ? "The Subsessions view is unavailable. Your search results are unchanged."
                        : "Agent Chat is unavailable. Your search results are unchanged.")
                    .ConfigureAwait(false);
            }
        }
        catch (Exception) when (!_lifetime.IsCancellationRequested)
        {
            await RunOnUiThreadAsync(() => NavigationError = result.IsChildSession
                    ? "The Subsessions view could not open this result. Your search results are unchanged."
                    : "Agent Chat could not open this result. Your search results are unchanged.")
                .ConfigureAwait(false);
        }
    }

    private void ScheduleSearch(TimeSpan delay)
    {
        if (_suppressSelectionChanges || _disposed)
        {
            return;
        }
        _dateRangeSnapshot = null;
        _ = SearchAsync(append: false, delay, _lifetimeToken);
    }

    private async Task SearchAsync(bool append, TimeSpan delay, CancellationToken cancellationToken, int? stateGeneration = null)
    {
        int generation;
        ReplacementCancellation current;
        ReplacementCancellation? previous;
        lock (_refreshLock)
        {
            if (_disposed || !_isInitialized || _contextRefreshPending
                || stateGeneration.HasValue && stateGeneration != _stateGeneration) return;
            current = ReplacementCancellation.CreateLinked(cancellationToken, _lifetimeToken);
            previous = Interlocked.Exchange(ref _searchCancellation, current);
            generation = Interlocked.Increment(ref _searchGeneration);
        }
        CancelSafely(previous);
        var token = current.Token;
        try
        {
            await RunOnUiThreadAsync(() =>
            {
                if (generation != Volatile.Read(ref _searchGeneration))
                {
                    return;
                }
                IsSearching = true;
                SearchError = string.Empty;
                NotifyResultStateChanged();
            }).ConfigureAwait(false);
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, _timeProvider, token).ConfigureAwait(false);
            }

            HistorySearchRequest? request = null;
            await RunOnUiThreadAsync(() =>
            {
                if (generation == Volatile.Read(ref _searchGeneration))
                    request = CreateRequest(append ? _continuation : null);
            }).ConfigureAwait(false);
            if (request is null) return;
            token.ThrowIfCancellationRequested();
            var response = await _gateway.SearchHistoryAsync(request, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            await RunOnUiThreadAsync(() =>
            {
                if (generation != Volatile.Read(ref _searchGeneration) || token.IsCancellationRequested)
                {
                    return;
                }
                if (!append || response.Restarted)
                {
                    Results.Clear();
                }
                foreach (var hit in response.Results)
                {
                    Results.Add(new AgentHistorySearchResultViewModel(hit));
                }
                _continuation = response.Continuation;
                IsPartial = response.IsPartial;
                ApplyStatus(response.Status, establishRefreshBaseline: false);
                NotifyResultStateChanged();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception) when (!_lifetime.IsCancellationRequested)
        {
            await RunOnUiThreadAsync(() =>
            {
                if (generation == Volatile.Read(ref _searchGeneration) && !token.IsCancellationRequested)
                {
                    SearchError = HasResults
                        ? "History search could not complete. Your previous results are still shown."
                        : "History search could not complete. Try again.";
                    NotifyResultStateChanged();
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            await RunOnUiThreadAsync(() =>
            {
                if (generation == Volatile.Read(ref _searchGeneration))
                {
                    IsSearching = false;
                    NotifyResultStateChanged();
                }
            }).ConfigureAwait(false);
            Interlocked.CompareExchange(ref _searchCancellation, null, current);
            current.Dispose();
        }
    }

    private void NotifyQueryStateChanged()
    {
        OnPropertyChanged(nameof(HasQuery));
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyDescription));
        NotifyResultStateChanged();
    }

    private void NotifyResultStateChanged()
    {
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(HasNoResults));
        OnPropertyChanged(nameof(HasSearchError));
        OnPropertyChanged(nameof(HasNavigationError));
        OnPropertyChanged(nameof(HasRuntimeNotice));
        OnPropertyChanged(nameof(IsSearchProgressActive));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(CanLoadMore));
        LoadMoreCommand.NotifyCanExecuteChanged();
    }
}
