namespace Sunder.Package.Agent.Builder;

internal sealed record BuilderReview(string BackendId, string Key, BuilderBuildRequest Request, BuilderProjectInspection? Inspection);

public sealed partial class BuilderProjectViewModel
{
    private BuilderReview? _review;
    internal long IgnoreRequestsThrough { get; set; }
    internal BuilderReview? Review
    {
        get => _review;
        set { if (_review != value) { _review = value; ChangedAll(); } }
    }

    public bool HasRequest => _review is not null;
    public string RequestedAction => _review?.Request.Operation == "archive" ? "Create bundle" : "Build";
    public string RequestTitle => $"Device request: {RequestedAction}";
    public bool CanApprove => CanOperate && !_releasePending && !SetupIncomplete && !HasSourceConflict && !IsDirty
        && _review is { Inspection: { } source } && source == Inspection && _review.Key == BuilderBookmarks.Identity(_record);
}

public sealed partial class BuilderViewModel
{
    private long _reviewGeneration;
    private string _requestStatus = string.Empty;
    public string RequestStatus { get => _requestStatus; private set => Set(ref _requestStatus, value); }

    public Task RefreshRequestsAsync()
    {
        var generation = Interlocked.Increment(ref _reviewGeneration);
        return RunOwnedAsync(async token =>
        {
            await InitializeAsync(token).ConfigureAwait(false);
            BuilderPairedProjects catalog;
            try { catalog = await _application.PairedProjectsAsync(token).ConfigureAwait(false); }
            catch (Exception error) when (error is not OperationCanceledException && BuilderProjectApplicationService.IsRecoverable(error))
            {
                await UpdateUiAsync(() =>
                {
                    if (generation != Volatile.Read(ref _reviewGeneration)) return;
                    foreach (var row in Projects) row.Review = null;
                    RequestStatus = "Couldn’t refresh device requests.";
                }).ConfigureAwait(false);
                return;
            }
            await UpdateUiAsync(() =>
            {
                if (generation != Volatile.Read(ref _reviewGeneration)) return;
                var pending = catalog.Projects.Where(item => item.Request?.State == "pending")
                    .ToDictionary(item => item.Key, StringComparer.Ordinal);
                foreach (var row in Projects)
                {
                    if (generation <= row.IgnoreRequestsThrough) continue;
                    var key = BuilderBookmarks.Identity(row.ToRecord());
                    row.Review = pending.TryGetValue(key, out var project) && project.Request is { Operation: "build" or "archive" } request
                        ? new(catalog.BackendId, key, request, row.Inspection) : null;
                }
                RequestStatus = Projects.Count(row => row.HasRequest) switch
                {
                    0 => "No pending device requests.",
                    1 => "1 device request",
                    var count => $"{count} device requests",
                };
            }).ConfigureAwait(false);
        });
    }

    public Task ReviewRequestAsync(BuilderProjectViewModel row, bool approve)
    {
        if (row.Review is not { } review || !ReferenceEquals(SelectedProject, row) || row.IsBusy
            || approve && !row.CanApprove) return Task.CompletedTask;

        // Capture the displayed review before yielding. A later click or refresh
        // must never redirect a decision to another request or source revision.
        row.IgnoreRequestsThrough = long.MaxValue;
        row.Review = null;
        RequestStatus = string.Empty;
        return RunOwnedAsync(async lifetime =>
        {
            try { await RunProjectActionAsync(row, ReviewAsync, lifetime, approve ? review.Request.Operation : "decline").ConfigureAwait(false); }
            finally
            {
                // A read begun during resolution can still contain this pending
                // request. A fresh read can recover an uncertain decision.
                await UpdateUiAsync(() => row.IgnoreRequestsThrough = Volatile.Read(ref _reviewGeneration)).ConfigureAwait(false);
            }
        });

        async Task ReviewAsync(long generation, CancellationToken token)
        {
            var source = review.Inspection;
            var current = await ReadUiAsync(() => IsCurrent(row, generation) && ReferenceEquals(SelectedProject, row)
                && BuilderBookmarks.Identity(row.ToRecord()) == review.Key
                && (!approve || source is not null && row.Inspection == source && !row.IsMissing
                    && !row.IsDirty && !row.HasSourceConflict && !row.HotreloadPending
                    && _packageOperations.GetSession(row.EntryPoint)?.ReleaseStarted != true)).ConfigureAwait(false);
            if (!current) throw new InvalidOperationException("The project changed. Refresh device requests and review it again.");
            await _application.ResolveRequestAsync(review.BackendId, review.Key, review.Request, approve, token).ConfigureAwait(false);
            if (!approve)
            {
                await UpdateUiAsync(() => row.SetStatus("Device request declined.")).ConfigureAwait(false);
                return;
            }
            // Only a confirmed native decision reaches the normal queue, execution
            // capture and journal. The driver rechecks the source before building.
            var result = await RunRowJobAsync(row, generation, new()
            {
                Operation = review.Request.Operation, BackendId = review.BackendId, Expected = source,
                Kind = source!.Kind, ProjectFolder = source.ProjectFolder, EntryPoint = source.EntryPoint,
                DisplayName = source.DisplayName, PackageId = source.PackageId,
            }, token).ConfigureAwait(false);
            if (result.State != "succeeded") return;
            RequireProjectOutput(review.Request.Operation, result);
            await RefreshSourceAsync(row, generation, token).ConfigureAwait(false);
        }
    }
}
