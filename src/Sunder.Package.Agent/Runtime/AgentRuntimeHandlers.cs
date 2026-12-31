using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Storage;
using Sunder.Package.Agent.Models;
using Sunder.Sdk.Rpc;

namespace Sunder.Package.Agent.Runtime;

internal sealed class AgentRuntimeChangeHub : IDisposable
{
    // A replay is emitted in a burst. Leave room in the 32-item Worker
    // stream queue for Connected and changes arriving during handoff.
    private const int ReplayCapacity = 16;
    private const int SubscriberCapacity = 64;
    private readonly AgentProfileService _profiles;
    private readonly AgentWorkspaceService _workspaces;
    private readonly AgentSessionService _sessions;
    private readonly AgentRuntimeTransportBudgetState _transportBudgets;
    private readonly object _gate = new();
    private readonly Dictionary<long, Subscriber> _subscribers = [];
    private readonly Queue<ReplayEntry> _replay = new(ReplayCapacity);
    private readonly string _instanceId = Guid.NewGuid().ToString("N");
    private long _replayBytes;
    private long _revision;
    private long _subscriberId;

    public AgentRuntimeChangeHub(
        AgentProfileService profiles,
        AgentWorkspaceService workspaces,
        AgentSessionService sessions,
        AgentRuntimeTransportBudgetState? transportBudgets = null)
    {
        _profiles = profiles;
        _workspaces = workspaces;
        _sessions = sessions;
        _transportBudgets = transportBudgets ?? new AgentRuntimeTransportBudgetState();
        profiles.ProfileChanged += OnProfileChanged;
        profiles.SelectableCapabilitiesChanged += OnCatalogChanged;
        workspaces.WorkspacesChanged += OnWorkspacesChanged;
        sessions.SessionChanged += OnSessionChanged;
        sessions.TurnMutated += OnTurnMutated;
        sessions.TranscriptReset += OnTranscriptReset;
        sessions.RunActivityChanged += OnRunActivityChanged;
    }

    public long Revision => Interlocked.Read(ref _revision);

    public string InstanceId => _instanceId;

    internal void NotifyWorkspaceSelectionChanged() => _profiles.NotifyWorkspaceSelectionChanged();

    internal void NotifyChatPreferencesChanged(AgentChatPreferences? preferences)
        => Publish(preferences is null
            ? new AgentRuntimeChange(0, AgentRuntimeChangeKind.ResnapshotRequired)
            : new AgentRuntimeChange(0, AgentRuntimeChangeKind.ChatPreferences, Preferences: preferences));

    public void NotifyPermissionChanged(Guid? sessionId)
        => Publish(new AgentRuntimeChange(
            0, AgentRuntimeChangeKind.Permission, SessionId: sessionId));

    public async IAsyncEnumerable<AgentRuntimeChange> SubscribeAsync(
        AgentChangeSubscription request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var profile = _transportBudgets.ForSubscription(request.EventValueBytes);
        var maximumBytes = AgentRuntimePayloadLimits.GetEventPayloadBytes(profile);
        if (AgentRuntimePayloadLimits.GetSerializedByteCount(new AgentRuntimeChange(
                long.MaxValue, AgentRuntimeChangeKind.ResnapshotRequired, RuntimeInstanceId: _instanceId)) > maximumBytes)
            throw new AgentOwnerOperationException("The event limit cannot carry a replay cursor.");
        var subscriber = new Subscriber(
            Channel.CreateBounded<QueuedChange>(new BoundedChannelOptions(SubscriberCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
            }),
            request.SupportsTurnMutations, maximumBytes, AgentRuntimePayloadLimits.GetStreamQueueBytes(profile));
        ReplayEntry[] replay;
        bool reset;
        long subscribedRevision;
        var id = Interlocked.Increment(ref _subscriberId);
        lock (_gate)
        {
            var revision = Revision;
            subscribedRevision = revision;
            var oldestRevision = _replay.Count == 0 ? revision + 1 : _replay.Peek().Revision;
            reset = request.AfterRevision > revision || request.AfterRevision < oldestRevision - 1;
            replay = reset ? [] : _replay.Where(item => item.Revision > request.AfterRevision).ToArray();
            _subscribers[id] = subscriber;
        }
        try
        {
            // Bound the whole burst, including when every item individually
            // fits. The subscriber is already registered for later revisions.
            var batch = replay.Select(subscriber.Project).ToArray();
            if (reset || batch.Sum(item => (long)item.Bytes) > maximumBytes)
            {
                yield return new AgentRuntimeChange(subscribedRevision,
                    AgentRuntimeChangeKind.ResnapshotRequired, RuntimeInstanceId: _instanceId);
            }
            else
            {
                foreach (var entry in batch)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return entry.Change;
                }
                yield return new AgentRuntimeChange(
                    subscribedRevision,
                    AgentRuntimeChangeKind.Connected,
                    RuntimeInstanceId: _instanceId);
            }
            await foreach (var queued in subscriber.Channel.Reader.ReadAllAsync(cancellationToken))
            {
                subscriber.Release(queued.Bytes);
                yield return queued.Change;
            }
            if (subscriber.Overflowed)
            {
                yield return new AgentRuntimeChange(
                    Revision,
                    AgentRuntimeChangeKind.ResnapshotRequired,
                    RuntimeInstanceId: _instanceId);
            }
        }
        finally
        {
            lock (_gate)
            {
                _subscribers.Remove(id);
            }
            subscriber.Channel.Writer.TryComplete();
        }
    }

    private void OnProfileChanged(string profileId)
        => Publish(new AgentRuntimeChange(
            0, AgentRuntimeChangeKind.Profile, ProfileId: profileId,
            Profile: _profiles.GetProfile(profileId)));

    private void OnCatalogChanged()
        => Publish(new AgentRuntimeChange(0, AgentRuntimeChangeKind.Catalog));

    private void OnWorkspacesChanged()
        => Publish(new AgentRuntimeChange(0, AgentRuntimeChangeKind.Workspace));

    private void OnSessionChanged(Guid sessionId)
    {
        var session = _sessions.GetSession(sessionId);
        PublishSessionSnapshot(sessionId, session);
        // The root chat also displays questions from its children, including
        // transitions that answered, stopped or superseded the child.
        if (session?.RootSessionId is { } rootId && rootId != sessionId)
            PublishSessionSnapshot(rootId, _sessions.GetSession(rootId));
    }

    private void PublishSessionSnapshot(Guid sessionId, AgentSessionRecord? session)
    {
        Publish(new AgentRuntimeChange(
            0, AgentRuntimeChangeKind.Session, SessionId: sessionId,
            WorkspaceId: session?.WorkspaceId,
            Session: session is null
                ? null
                : new AgentSessionSnapshot(session, _sessions.GetLatestCheckpoint(sessionId), _sessions.GetRunActivity(sessionId),
                    _sessions.Store.GetInputStatus(sessionId), _sessions.Store.GetPendingQuestion(sessionId))));
    }

    internal AgentRunActivityUpdate? GetRunActivity(Guid sessionId) => _sessions.GetRunActivity(sessionId);

    private void OnTurnChanged(Guid sessionId, AgentTurnRecord turn)
        => Publish(new AgentRuntimeChange(
            0, AgentRuntimeChangeKind.Turn, SessionId: sessionId, Turn: turn));

    private void OnTurnMutated(AgentTurnMutation mutation)
        => Publish(new AgentRuntimeChange(
            0,
            AgentRuntimeChangeKind.TurnMutation,
            SessionId: mutation.SessionId,
            Turn: _sessions.GetTranscriptHeader(mutation.TurnId) ?? mutation.Turn,
            TurnMutation: mutation));

    private void OnTranscriptReset(Guid sessionId)
        => Publish(new AgentRuntimeChange(
            0, AgentRuntimeChangeKind.TranscriptReset, SessionId: sessionId));

    private void OnRunActivityChanged(Guid sessionId, AgentRunActivityUpdate activity)
        => Publish(new AgentRuntimeChange(
            0, AgentRuntimeChangeKind.RunActivity, SessionId: sessionId, RunActivity: activity));

    private void Publish(AgentRuntimeChange change)
    {
        lock (_gate)
        {
            change = change with
            {
                Revision = Interlocked.Increment(ref _revision),
                RuntimeInstanceId = _instanceId,
            };
            change = AgentRuntimePayloadLimits.ProjectChange(change);
            // Retain both wire representations once, under Worker policy.
            // Each subscriber independently chooses a representation and may
            // need a reset even when the other devices can consume the event.
            var profile = _transportBudgets.WorkerProfile;
            var maximumEventBytes = AgentRuntimePayloadLimits.GetEventPayloadBytes(profile);
            var entry = new ReplayEntry(
                QueuedChange.Measure(ProjectForSubscriber(change, true)).Fit(maximumEventBytes),
                change.Kind == AgentRuntimeChangeKind.TurnMutation
                    ? QueuedChange.Measure(ProjectForSubscriber(change, false)).Fit(maximumEventBytes)
                    : null);
            _replay.Enqueue(entry);
            _replayBytes += entry.Bytes;
            var maximumReplayBytes = AgentRuntimePayloadLimits.GetReplayQueueBytes(profile);
            while (_replay.Count > ReplayCapacity || _replayBytes > maximumReplayBytes)
            {
                _replayBytes -= _replay.Dequeue().Bytes;
            }
            foreach (var subscriber in _subscribers.Values)
            {
                if (subscriber.Overflowed) continue;
                var projected = subscriber.Project(entry);
                var reserved = subscriber.TryReserve(projected.Bytes);
                if (!reserved || !subscriber.Channel.Writer.TryWrite(projected))
                {
                    if (reserved)
                    {
                        subscriber.Release(projected.Bytes);
                    }
                    subscriber.Overflowed = true;
                    subscriber.Channel.Writer.TryComplete();
                }
            }
        }
    }

    private static AgentRuntimeChange ProjectForSubscriber(
        AgentRuntimeChange change,
        bool supportsTurnMutations)
    {
        if (change.Kind != AgentRuntimeChangeKind.TurnMutation)
        {
            return change;
        }

        return supportsTurnMutations
            ? change with { Turn = null }
            : change with
            {
                Kind = AgentRuntimeChangeKind.Turn,
                TurnMutation = null,
            };
    }

    public void Dispose()
    {
        _profiles.ProfileChanged -= OnProfileChanged;
        _profiles.SelectableCapabilitiesChanged -= OnCatalogChanged;
        _workspaces.WorkspacesChanged -= OnWorkspacesChanged;
        _sessions.SessionChanged -= OnSessionChanged;
        _sessions.TurnMutated -= OnTurnMutated;
        _sessions.TranscriptReset -= OnTranscriptReset;
        _sessions.RunActivityChanged -= OnRunActivityChanged;
        lock (_gate)
        {
            foreach (var subscriber in _subscribers.Values)
            {
                subscriber.Channel.Writer.TryComplete();
            }
            _subscribers.Clear();
        }
    }

    private sealed class Subscriber(
        Channel<QueuedChange> channel,
        bool supportsTurnMutations, int maximumEventBytes, long maximumQueueBytes)
    {
        private long _pendingBytes;

        public Channel<QueuedChange> Channel { get; } = channel;
        public bool Overflowed { get; set; }

        public QueuedChange Project(ReplayEntry entry)
            => (supportsTurnMutations ? entry.Current : entry.Legacy ?? entry.Current).Fit(maximumEventBytes);

        public bool TryReserve(int bytes)
        {
            while (true)
            {
                var pending = Volatile.Read(ref _pendingBytes);
                if (bytes > maximumQueueBytes - pending)
                {
                    return false;
                }
                if (Interlocked.CompareExchange(ref _pendingBytes, pending + bytes, pending) == pending)
                {
                    return true;
                }
            }
        }

        public void Release(int bytes)
            => Interlocked.Add(ref _pendingBytes, -bytes);
    }

    private readonly record struct ReplayEntry(QueuedChange Current, QueuedChange? Legacy)
    {
        internal long Revision => Current.Change.Revision;
        internal long Bytes => (long)Current.Bytes + (Legacy?.Bytes ?? 0);
    }

    private readonly record struct QueuedChange(AgentRuntimeChange Change, int Bytes)
    {
        internal static QueuedChange Measure(AgentRuntimeChange change)
            => new(change, AgentRuntimePayloadLimits.GetSerializedByteCount(change));

        internal QueuedChange Fit(int maximumBytes)
        {
            var bounded = AgentRuntimePayloadLimits.ReplaceWithResnapshotIfOversized(Change, maximumBytes, Bytes);
            return ReferenceEquals(bounded, Change) ? this : Measure(bounded);
        }
    }
}

internal sealed class AgentDashboardHandler(
    AgentProfileService profiles,
    AgentWorkspaceService workspaces,
    AgentRuntimeChangeHub changes)
{
    public ValueTask<AgentDashboardProjection> HandleAsync(
        AgentDashboardRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var workspaceItems = workspaces.ListWorkspaces();
        return ValueTask.FromResult(new AgentDashboardProjection(
            changes.Revision,
            profiles.ListProfiles(),
            workspaceItems,
            workspaceItems
                .SelectMany(workspace => workspaces.ListBindings(workspace.WorkspaceId))
                .ToArray()));
    }
}

internal sealed class AgentChatSnapshotHandler(
    AgentLocalStore store,
    AgentRuntimeChangeHub changes,
    AgentRuntimeTransportBudgetState? transportBudgets = null)
{
    private readonly AgentChatPreferencesHandler? _preferences;

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    internal AgentChatSnapshotHandler(AgentLocalStore store, AgentRuntimeChangeHub changes,
        AgentRuntimeTransportBudgetState transportBudgets, AgentChatPreferencesHandler preferences)
        : this(store, changes, transportBudgets) => _preferences = preferences;

    private readonly AgentRuntimeTransportBudgetState _transportBudgets =
        transportBudgets ?? new AgentRuntimeTransportBudgetState();
    private readonly object _cacheGate = new();
    private ChatSnapshotCacheEntry? _cache;

    public async ValueTask<AgentChatSnapshotProjection> HandleAsync(
        AgentChatSnapshotRequest request,
        CancellationToken cancellationToken = default)
    {
        var revision = changes.Revision;
        var maximumBytes = AgentRuntimePayloadLimits.GetResponsePayloadBytes(_transportBudgets.ForResponse(request.ResponseValueBytes));
        var key = new ChatSnapshotCacheKey(revision, request, maximumBytes);
        ChatSnapshotCacheEntry? cached;
        lock (_cacheGate) cached = _cache;
        // External edits do not advance the runtime revision. Revalidate on
        // demand, outside the lock, without a timer or per-workspace watchers.
        cancellationToken.ThrowIfCancellationRequested();
        if (cached?.Key == key && store.WorkspaceProfilesMatch(cached.Snapshot, cancellationToken)
            && changes.Revision == revision)
            return cached.Snapshot;

        // Capture the replay cursor before resolving preferences. A concurrent
        // selection is then either included here or observed after handoff.
        AgentChatPreferences? preferences = null;
        if (_preferences is not null)
        {
            preferences = await _preferences.ReadAsync(new(), cancellationToken).ConfigureAwait(false);
            var current = preferences.Selection;
            var workspaceId = request.PreferredWorkspaceId ?? current.WorkspaceId;
            var sessionId = request.PreferredSessionId;
            if (sessionId is null && workspaceId is not null)
                sessionId = workspaceId == current.WorkspaceId ? current.SessionId
                    : (await _preferences.ReadAsync(new(workspaceId), cancellationToken).ConfigureAwait(false)).Selection.SessionId;
            request = request with
            {
                PreferredProfileId = request.PreferredProfileId ?? current.ProfileId,
                PreferredWorkspaceId = workspaceId,
                PreferredSessionId = sessionId,
            };
        }
        var snapshot = await store.ReadChatSnapshotAsync(
            revision,
            request,
            maximumBytes,
            cancellationToken).ConfigureAwait(false);
        snapshot = snapshot with { RuntimeInstanceId = changes.InstanceId, Preferences = preferences };
        var sessionItems = snapshot.WorkspaceSessions.Select(item => item with
        {
            Activity = changes.GetRunActivity(item.Session.SessionId),
        }).ToArray();
        snapshot = snapshot with
        {
            WorkspaceSessions = sessionItems,
            SelectedSession = snapshot.SelectedSession is { } selected
                ? sessionItems.FirstOrDefault(item => item.Session.SessionId == selected.Session.SessionId) ?? selected : null,
        };
        snapshot = AgentChatSnapshotPayload.Fit(snapshot, maximumBytes);
        if (changes.Revision == revision)
        {
            lock (_cacheGate)
            {
                _cache = new ChatSnapshotCacheEntry(key, snapshot);
            }
        }
        return snapshot;
    }

    private readonly record struct ChatSnapshotCacheKey(
        long Revision,
        AgentChatSnapshotRequest Request,
        int MaximumBytes);

    private sealed record ChatSnapshotCacheEntry(
        ChatSnapshotCacheKey Key,
        AgentChatSnapshotProjection Snapshot);
}

internal sealed partial class AgentTranscriptPageHandler(
    AgentSessionService sessions,
    AgentRuntimeChangeHub changes,
    AgentRuntimeTransportBudgetState? transportBudgets = null)
{
    private readonly AgentRuntimeTransportBudgetState _transportBudgets =
        transportBudgets ?? new AgentRuntimeTransportBudgetState();

    public ValueTask<AgentTranscriptPage> HandleAsync(
        AgentTranscriptPageRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var limit = Math.Clamp(request.Limit, 1, 500);
        IReadOnlyList<AgentTurnRecord> turns = request.Direction switch
        {
            AgentTranscriptPageDirection.Recent => sessions.ListRecentTranscriptHeaders(request.SessionId, limit + 1),
            AgentTranscriptPageDirection.Before when request.AnchorCreatedAtUtc is { } createdAt
                                                     && request.AnchorTurnId is { } turnId
                => sessions.ListTranscriptHeadersBefore(request.SessionId, createdAt, turnId, limit + 1),
            AgentTranscriptPageDirection.After when request.AnchorCreatedAtUtc is { } createdAt
                                                    && request.AnchorTurnId is { } turnId
                => sessions.ListTranscriptHeadersAfter(request.SessionId, createdAt, turnId, limit + 1),
            AgentTranscriptPageDirection.Turn when request.AnchorTurnId is { } turnId
                => sessions.GetTranscriptHeader(turnId) is { } turn ? [turn] : [],
            _ => throw new AgentOwnerOperationException("The transcript page anchor is invalid."),
        };
        var hasMore = turns.Count > limit;
        var pageTurns = !hasMore
            ? turns
            : request.Direction is AgentTranscriptPageDirection.Recent or AgentTranscriptPageDirection.Before
                ? turns.Skip(turns.Count - limit).ToArray()
                : turns.Take(limit).ToArray();
        return ValueTask.FromResult(AgentRuntimePayloadLimits.FitTranscriptPage(
            new AgentTranscriptPage(changes.Revision, pageTurns, hasMore),
            request.Direction,
            maximumBytes: AgentRuntimePayloadLimits.GetResponsePayloadBytes(_transportBudgets.ForResponse(request.ResponseValueBytes))));
    }
}

internal sealed class AgentTranscriptToolDetailHandler(
    AgentSessionService sessions,
    AgentRuntimeTransportBudgetState? transportBudgets = null)
{
    private readonly AgentRuntimeTransportBudgetState _transportBudgets =
        transportBudgets ?? new AgentRuntimeTransportBudgetState();

    public ValueTask<AgentTranscriptToolDetailResult> HandleAsync(
        AgentTranscriptToolDetailRequest request,
        CancellationToken cancellationToken = default, int? responseValueBytes = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var detail = sessions.GetTranscriptToolDetail(request);
        return ValueTask.FromResult(new AgentTranscriptToolDetailResult(
            detail is not null,
            detail is null
                ? null
                : AgentRuntimePayloadLimits.FitToolDetail(
                    detail,
                    AgentRuntimePayloadLimits.GetResponsePayloadBytes(_transportBudgets.ForResponse(responseValueBytes)))));
    }
}

internal sealed class AgentCatalogHandler(
    AgentProfileService profiles,
    AgentExecutionTargetService executionTargets,
    AgentRuntimeChangeHub changes)
{
    public async ValueTask<AgentCatalogProjection> HandleAsync(
        AgentCatalogRequest request, CancellationToken cancellationToken = default)
    {
        var toolsTask = profiles.ListInstalledLocalToolsAsync(cancellationToken);
        var capabilitiesTask = profiles.ListSelectableProfileCapabilitiesAsync(request.Profile, cancellationToken);
        var chatTask = profiles.GetChatProviderCatalogAsync(request.ChatProviderId, cancellationToken);
        var embeddingTask = profiles.GetEmbeddingProviderCatalogAsync(request.EmbeddingProviderId, cancellationToken);
        var behaviorLoopsTask = profiles.ListBehaviorLoopDescriptorsAsync(cancellationToken);
        var embeddingConsumersTask = profiles.HasProfileCapabilityConsumersAsync(AgentModelCapabilityKinds.Embedding, cancellationToken);
        var executionTargetsTask = executionTargets.ListTargetsAsync(cancellationToken);
        try
        {
            await Task.WhenAll(toolsTask, capabilitiesTask, chatTask, embeddingTask,
                behaviorLoopsTask, embeddingConsumersTask, executionTargetsTask).ConfigureAwait(false);
        }
        catch (SunderRpcException error) when (error.Error.Kind is SunderRpcErrorKind.ProviderFaulted
            or SunderRpcErrorKind.StaleEndpoint or SunderRpcErrorKind.Unavailable)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new AgentOwnerOperationException("An Agent catalog provider is unavailable. Refresh the catalog to try again.", error);
        }
        var chat = await chatTask.ConfigureAwait(false);
        var embedding = await embeddingTask.ConfigureAwait(false);
        return new AgentCatalogProjection(
            changes.Revision,
            chat.Providers,
            embedding.Providers,
            await behaviorLoopsTask.ConfigureAwait(false),
            await executionTargetsTask.ConfigureAwait(false),
            await toolsTask.ConfigureAwait(false),
            await capabilitiesTask.ConfigureAwait(false),
            await embeddingConsumersTask.ConfigureAwait(false),
            chat.Models,
            embedding.Models,
            chat.Readiness,
            embedding.Readiness);
    }
}

internal sealed class AgentProfileCommandHandler(
    AgentProfileService profiles,
    AgentRuntimeChangeHub changes)
{
    public async ValueTask<AgentProfileCommandResult> HandleAsync(
        AgentProfileCommand request, CancellationToken cancellationToken = default)
    {
        try
        {
            AgentProfileRecord? profile;
            switch (request.Kind)
            {
                case AgentProfileCommandKind.Create:
                    profile = await profiles.CreateProfileAsync(request.DisplayName ?? "New Agent", cancellationToken)
                        .ConfigureAwait(false);
                    break;
                case AgentProfileCommandKind.Save:
                    var profileId = Require(request.ProfileId, "Profile id");
                    profiles.SaveProfile(profileId, request.DisplayName ?? "Unnamed Profile", request.Description,
                        request.Instructions, request.ChatProviderId, request.ChatModelId,
                        request.EmbeddingProviderId, request.EmbeddingModelId, request.Assignments,
                        request.BehaviorLoopId, request.BehaviorLoopSourceId,
                        request.BehaviorLoopSettingsJson, request.ChatModelSettingsJson);
                    profile = profiles.GetProfile(WorkspaceProfileId.Canonical(profileId));
                    break;
                case AgentProfileCommandKind.Delete:
                    profiles.DeleteProfile(Require(request.ProfileId, "Profile id"));
                    profile = null;
                    break;
                default:
                    throw new AgentOwnerOperationException("Unknown profile command.");
            }
            return new AgentProfileCommandResult(changes.Revision, profile);
        }
        catch (AgentProfileOperationException exception)
        {
            throw new AgentOwnerOperationException(exception.Message, exception);
        }
    }

    private static string Require(string? value, string name)
        => string.IsNullOrWhiteSpace(value) ? throw new AgentOwnerOperationException($"{name} is required.") : value;
}

internal sealed class AgentWorkspaceCommandHandler(
    AgentWorkspaceService workspaces,
    AgentExecutionTargetWarmupService warmup,
    AgentSessionDeletionService deletion,
    AgentSessionDeletionFence deletionFence,
    AgentRuntimeChangeHub changes)
{
    public async ValueTask<AgentWorkspaceCommandResult> HandleAsync(
        AgentWorkspaceCommand request, CancellationToken cancellationToken = default)
    {
        try
        {
            AgentWorkspaceRecord? workspace;
            AgentExecutionTargetWarmupResult? result = null;
            switch (request.Kind)
            {
                case AgentWorkspaceCommandKind.Create:
                    workspace = workspaces.CreateWorkspace(request.DisplayName ?? "New Workspace", request.SelectedProfileId);
                    break;
                case AgentWorkspaceCommandKind.Save:
                    var workspaceId = Require(request.WorkspaceId);
                    ThrowIfWorkspaceFenced(workspaceId);
                    cancellationToken.ThrowIfCancellationRequested();
                    workspaces.SaveWorkspaceAggregate(workspaceId, request.DisplayName ?? "Unnamed Workspace",
                        request.Description, request.Paths ?? [], request.Documents ?? [], request.ExecutionTargetId, fromApp: true);
                    workspace = workspaces.GetWorkspace(workspaceId);
                    break;
                case AgentWorkspaceCommandKind.Delete:
                    await deletion.DeleteWorkspaceAsync(
                        Require(request.WorkspaceId),
                        cancellationToken).ConfigureAwait(false);
                    workspace = null;
                    break;
                case AgentWorkspaceCommandKind.Warmup:
                    var warmupWorkspaceId = Require(request.WorkspaceId);
                    ThrowIfWorkspaceFenced(warmupWorkspaceId);
                    workspace = workspaces.GetWorkspace(warmupWorkspaceId)
                        ?? throw new AgentOwnerOperationException("Workspace was not found.");
                    result = await warmup.WarmWorkspaceAsync(workspace, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    throw new AgentOwnerOperationException("Unknown workspace command.");
            }
            return new AgentWorkspaceCommandResult(changes.Revision, workspace, result);
        }
        catch (AgentWorkspaceOperationException exception)
        {
            throw new AgentOwnerOperationException(exception.Message, exception);
        }
    }

    private void ThrowIfWorkspaceFenced(string workspaceId)
    {
        if (deletionFence.IsWorkspaceFenced(workspaceId))
        {
            throw new AgentOwnerOperationException(
                "The workspace is being deleted and cannot be changed.");
        }
    }

    private static string Require(string? value)
        => string.IsNullOrWhiteSpace(value) ? throw new AgentOwnerOperationException("Workspace id is required.") : value;
}

internal sealed class AgentSessionCommandHandler(
    AgentSessionService sessions,
    AgentWorkspaceService workspaces,
    AgentSessionDeletionService deletion,
    AgentSessionDeletionFence deletionFence,
    AgentRuntimeChangeHub changes)
{
    public ValueTask<AgentPackageAccessSnapshot> HandleAsync(AgentPackageAccessRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var session = sessions.GetSession(request.SessionId);
        if (session is null || session.ParentSessionId is not null || deletionFence.IsFenced(session)
            || session.WorkspaceId != request.WorkspaceId || session.ProfileId != request.ProfileId)
            throw new AgentOwnerOperationException("This session's workspace or profile changed. Reopen package access.");
        if (request.Access != AgentPackageAccess.Read)
        {
            bool? allowSteer = request.Access switch
            {
                AgentPackageAccess.Queue => false,
                AgentPackageAccess.QueueAndSteer => true,
                AgentPackageAccess.Revoke => null,
                _ => throw new AgentOwnerOperationException("Unknown package access level."),
            };
            try
            {
                sessions.Store.SetSubmissionGrant(request.SessionId, request.WorkspaceId, request.ProfileId,
                    request.PackageId ?? "", allowSteer);
            }
            catch (AgentUserTurnAdmissionException exception) { throw new AgentOwnerOperationException(exception.Message, exception); }
            sessions.PublishCommittedSessionChanged(request.SessionId);
        }
        return ValueTask.FromResult(new AgentPackageAccessSnapshot(request.SessionId, request.WorkspaceId,
            request.ProfileId, sessions.Store.GetSubmissionGrants(request.SessionId)));
    }

    public async ValueTask<AgentSessionCommandResult> HandleAsync(
        AgentSessionCommand request, CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            AgentSessionRecord? session;
            switch (request.Kind)
            {
                case AgentSessionCommandKind.Create:
                    if (deletionFence.IsWorkspaceFenced(request.WorkspaceId))
                    {
                        throw new AgentOwnerOperationException("The workspace is being deleted and cannot create a session.");
                    }
                    EnsureWorkspaceExists(request.WorkspaceId);
                    session = sessions.CreateSession(request.Title ?? "New Session", profileId: request.ProfileId,
                        behaviorLoopId: request.BehaviorLoopId, workspaceId: request.WorkspaceId);
                    break;
                case AgentSessionCommandKind.Update:
                    session = request.Session ?? throw new AgentOwnerOperationException("Session is required.");
                    if (deletionFence.IsFenced(session))
                    {
                        throw new AgentOwnerOperationException("The session is being deleted and cannot be changed.");
                    }
                    EnsureWorkspaceExists(session.WorkspaceId);
                    sessions.UpdateSession(session);
                    break;
                case AgentSessionCommandKind.Delete:
                    session = request.Session ?? throw new AgentOwnerOperationException("Session is required.");
                    await deletion.DeleteSessionAsync(
                        session.SessionId,
                        cancellationToken).ConfigureAwait(false);
                    session = null;
                    break;
                default:
                    throw new AgentOwnerOperationException("Unknown session command.");
            }
            return new AgentSessionCommandResult(
                changes.Revision,
                session is null ? null : new AgentSessionSnapshot(session, sessions.GetLatestCheckpoint(session.SessionId),
                    sessions.GetRunActivity(session.SessionId), sessions.Store.GetInputStatus(session.SessionId), sessions.Store.GetPendingQuestion(session.SessionId)));
        }
        catch (AgentSessionOperationException exception)
        {
            throw new AgentOwnerOperationException(exception.Message, exception);
        }
    }

    private void EnsureWorkspaceExists(string? workspaceId)
    {
        if (!string.IsNullOrWhiteSpace(workspaceId)
            && !string.Equals(
                workspaceId,
                AgentWorkspaceService.UnassignedSessionsWorkspaceId,
                StringComparison.OrdinalIgnoreCase)
            && workspaces.GetWorkspace(workspaceId.Trim()) is null)
        {
            throw new AgentOwnerOperationException("Workspace was not found.");
        }
    }
}
