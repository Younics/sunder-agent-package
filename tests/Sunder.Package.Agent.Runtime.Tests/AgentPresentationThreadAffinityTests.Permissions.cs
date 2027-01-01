extern alias AgentCore;

using System.Collections.Concurrent;
using AgentCore::Sunder.Package.Agent.Contracts.Models;
using AgentCore::Sunder.Package.Agent.Models;
using AgentCore::Sunder.Package.Agent.PackageViews;
using AgentCore::Sunder.Package.Agent.Runtime;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed partial class AgentPresentationThreadAffinityTests
{
    [Theory]
    [InlineData("once", false)]
    [InlineData("session", false)]
    [InlineData("deny", false)]
    [InlineData("once", true)]
    [InlineData("session", true)]
    [InlineData("deny", true)]
    public async Task PermissionClickDismissesBeforeAwaitAndGuardsAllThreeDecisions(string action, bool snapshots)
    {
        using var dispatcher = new DedicatedTestDispatcher();
        var sessions = new DeferredTranscriptGateway(turnIsAvailable: true);
        var request = CreatePermissionRequest() with { SessionId = sessions.Turn.SessionId };
        FallbackPermissionGateway permissions = snapshots ? new SnapshotPermissionGateway(request) : new(request);
        var runs = new DeferredPermissionRunGateway(permissions);
        await using var model = new AgentChatViewModel(new StaticProfileGateway(), new StaticWorkspaceGateway(),
            sessions, permissions, runs, dispatcher);
        Task initialization = Task.CompletedTask;
        await dispatcher.InvokeAsync(() => initialization = model.InitializeAsync());
        await initialization.WaitAsync(TimeSpan.FromSeconds(5));
        var collectionThreads = new ConcurrentQueue<int>();
        model.PendingPermissionRequests.CollectionChanged += (_, _) => collectionThreads.Enqueue(Environment.CurrentManagedThreadId);
        Task operation = Task.CompletedTask;
        await dispatcher.InvokeAsync(() =>
        {
            Assert.Single(model.PendingPermissionRequests);
            operation = action switch
            {
                "once" => model.ApprovePermissionCommand.ExecuteAsync(request),
                "session" => model.ApprovePermissionForSessionCommand.ExecuteAsync(request),
                _ => model.DenyPermissionCommand.ExecuteAsync(request),
            };
            Assert.Empty(model.PendingPermissionRequests);
            Assert.False(model.HasPendingPermissionRequests);
            Assert.False(operation.IsCompleted);
        });
        try
        {
            await runs.MutationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task repeated = Task.CompletedTask;
            await dispatcher.InvokeAsync(() => repeated = Task.WhenAll(
                model.ApprovePermissionCommand.ExecuteAsync(request),
                model.ApprovePermissionForSessionCommand.ExecuteAsync(request),
                model.DenyPermissionCommand.ExecuteAsync(request)));
            await repeated.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, runs.MutationCount);
        }
        finally { runs.ReleaseMutation.TrySetResult(); }
        await operation.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(model.PendingPermissionRequests);
        Assert.NotEmpty(collectionThreads);
        Assert.All(collectionThreads, thread => Assert.Equal(dispatcher.ThreadId, thread));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task FailedPermissionSubmissionRestoresOnlyStillPendingRequests(bool appliedBeforeFailure, bool snapshots)
    {
        using var dispatcher = new DedicatedTestDispatcher();
        var sessions = new DeferredTranscriptGateway(turnIsAvailable: true);
        var request = CreatePermissionRequest() with { SessionId = sessions.Turn.SessionId };
        FallbackPermissionGateway permissions = snapshots ? new SnapshotPermissionGateway(request) : new(request);
        var runs = new DeferredPermissionRunGateway(permissions) { FailNextMutation = true, ApplyBeforeFailure = appliedBeforeFailure };
        await using var model = new AgentChatViewModel(new StaticProfileGateway(), new StaticWorkspaceGateway(),
            sessions, permissions, runs, dispatcher);
        Task initialization = Task.CompletedTask;
        await dispatcher.InvokeAsync(() => initialization = model.InitializeAsync());
        await initialization.WaitAsync(TimeSpan.FromSeconds(5));
        Task operation = Task.CompletedTask;
        await dispatcher.InvokeAsync(() => operation = model.ApprovePermissionCommand.ExecuteAsync(request));
        runs.ReleaseMutation.TrySetResult();
        await operation.WaitAsync(TimeSpan.FromSeconds(5));
        await dispatcher.InvokeAsync(() =>
        {
            if (appliedBeforeFailure) Assert.Empty(model.PendingPermissionRequests);
            else Assert.Equal(request, Assert.Single(model.PendingPermissionRequests));
            operation = model.DenyPermissionCommand.ExecuteAsync(request);
        });
        await operation.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(appliedBeforeFailure ? 1 : 2, runs.MutationCount);
        Assert.Empty(model.PendingPermissionRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PermissionCompletionCannotChangeTheNewSessionOrLoseFailedRequests(bool fail)
    {
        using var dispatcher = new DedicatedTestDispatcher();
        var sessions = new DeferredTranscriptGateway(turnIsAvailable: true);
        var firstSession = sessions.ListSessions()[0];
        var otherId = Guid.NewGuid();
        sessions.OtherSession = firstSession with { SessionId = otherId, RootSessionId = otherId, Title = "Other session" };
        var request = CreatePermissionRequest() with { SessionId = firstSession.SessionId };
        var otherRequest = request with { SessionId = otherId, RequestId = "other-request" };
        var permissions = new FallbackPermissionGateway(request, otherRequest);
        var runs = new DeferredPermissionRunGateway(permissions) { FailNextMutation = fail };
        await using var model = new AgentChatViewModel(new StaticProfileGateway(), new StaticWorkspaceGateway(),
            sessions, permissions, runs, dispatcher);
        Task initialization = Task.CompletedTask;
        await dispatcher.InvokeAsync(() => initialization = model.InitializeAsync());
        await initialization.WaitAsync(TimeSpan.FromSeconds(5));
        Task operation = Task.CompletedTask;
        string? otherStatus = null;
        await dispatcher.InvokeAsync(() =>
        {
            model.SelectedSession = model.Sessions.Single(session => session.SessionId == firstSession.SessionId);
            operation = model.DenyPermissionCommand.ExecuteAsync(request);
            model.SelectedSession = model.Sessions.Single(session => session.SessionId == otherId);
            otherStatus = model.StatusText;
        });
        runs.ReleaseMutation.TrySetResult();
        await operation.WaitAsync(TimeSpan.FromSeconds(5));
        await dispatcher.InvokeAsync(() =>
        {
            Assert.Equal(otherId, model.SelectedSession?.SessionId);
            Assert.Equal(otherStatus, model.StatusText);
            Assert.Equal(otherRequest, Assert.Single(model.PendingPermissionRequests));
            model.SelectedSession = model.Sessions.Single(session => session.SessionId == firstSession.SessionId);
            if (fail) Assert.Equal(request, Assert.Single(model.PendingPermissionRequests));
            else Assert.Empty(model.PendingPermissionRequests);
        });
    }

    [Fact]
    public async Task PermissionSnapshotsKeepDismissedRequestsHiddenAndRetiredDecisionsCannotReleaseNewOnes()
    {
        using var dispatcher = new DedicatedTestDispatcher();
        var request = CreatePermissionRequest();
        var other = request with { SessionId = Guid.NewGuid(), RequestId = "other-request" };
        var permissions = new FallbackPermissionGateway(request, other);
        var state = new AgentPermissionPanelState(permissions, NoOpRunGateway.Instance, dispatcher);
        await dispatcher.InvokeAsync(() =>
        {
            state.ApplySnapshot(request.SessionId, null, [request]);
            var decision = Assert.IsType<AgentPermissionPanelState.Decision>(state.TryBeginDecision(request));
            state.ApplySnapshot(request.SessionId, null, [request]);
            Assert.Empty(state.Requests);
            Assert.Null(state.TryBeginDecision(request));
            state.ApplySnapshot(other.SessionId, null, [other]);
            Assert.Equal(other, Assert.Single(state.Requests));
            state.ApplySnapshot(request.SessionId, null, [request]);
            Assert.Empty(state.Requests);
            state.AcceptDecision(decision);
            state.ApplySnapshot(request.SessionId, null, [request]);
            Assert.Empty(state.Requests);
            state.ApplySnapshot(request.SessionId, null, []);
            Assert.False(state.IsCurrentDecision(decision));
            state.ApplySnapshot(request.SessionId, null, [request]);
            var retired = Assert.IsType<AgentPermissionPanelState.Decision>(state.TryBeginDecision(request));
            state.ResetDecisions();
            state.ApplySnapshot(request.SessionId, null, [request]);
            var current = Assert.IsType<AgentPermissionPanelState.Decision>(state.TryBeginDecision(request));
            state.AcceptDecision(retired);
            state.ReleaseFailedDecision(retired);
            Assert.True(state.IsCurrentDecision(current));
            Assert.False(current.Accepted);
            state.ApplySnapshot(request.SessionId, null, [request]);
            Assert.Empty(state.Requests);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PermissionNotificationsDuringAReadRequireOneFreshReadEvenAfterFailure(bool fail)
    {
        using var dispatcher = new DedicatedTestDispatcher();
        var sessions = new DeferredTranscriptGateway(turnIsAvailable: true);
        var permissions = new SnapshotPermissionGateway();
        await using var model = new AgentChatViewModel(new StaticProfileGateway(), new StaticWorkspaceGateway(),
            sessions, permissions, NoOpRunGateway.Instance, dispatcher);
        Task initialization = Task.CompletedTask;
        await dispatcher.InvokeAsync(() => initialization = model.InitializeAsync());
        var timeout = TimeSpan.FromSeconds(5);
        await initialization.WaitAsync(timeout);

        var current = CreatePermissionRequest() with { SessionId = sessions.Turn.SessionId };
        var stale = current with { RequestId = "stale" };
        var first = new TaskCompletionSource<AgentChatPermissionProjection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<AgentChatPermissionProjection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        permissions.Reload = token =>
        {
            if (Interlocked.Increment(ref reads) == 1) return first.Task.WaitAsync(token);
            refreshing.TrySetResult();
            return second.Task.WaitAsync(token);
        };
        await dispatcher.InvokeAsync(() =>
        {
            model.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(model.PendingPermissionRequests) && model.HasPendingPermissionRequests)
                    applied.TrySetResult();
            };
            for (var i = 0; i < 6; i++) sessions.RaiseSessionChanged();
        });
        await dispatcher.WaitForIdleAsync();
        Assert.Equal(1, Volatile.Read(ref reads));
        if (fail) first.SetException(new IOException("Interrupted read."));
        else first.SetResult(new AgentChatPermissionProjection(2, null, [stale]));
        await refreshing.Task.WaitAsync(timeout);
        await dispatcher.InvokeAsync(() =>
        {
            Assert.False(applied.Task.IsCompleted);
            Assert.Empty(model.PendingPermissionRequests);
        });
        second.SetResult(new AgentChatPermissionProjection(3, null, [current]));
        await applied.Task.WaitAsync(timeout);
        await dispatcher.InvokeAsync(() => Assert.Equal(current, Assert.Single(model.PendingPermissionRequests)));
        Assert.Equal(2, Volatile.Read(ref reads));
        Assert.NotEqual("Interrupted read.", model.StatusText);
    }

    [Fact]
    public async Task ReselectingTheSameSessionRetiresItsPreviousPermissionReadAndQueuedRefresh()
    {
        using var dispatcher = new DedicatedTestDispatcher();
        var sessions = new DeferredTranscriptGateway(turnIsAvailable: true);
        var firstSession = sessions.ListSessions()[0];
        var otherId = Guid.NewGuid();
        sessions.OtherSession = firstSession with { SessionId = otherId, RootSessionId = otherId, Title = "Other" };
        var permissions = new SnapshotPermissionGateway();
        await using var model = new AgentChatViewModel(new StaticProfileGateway(), new StaticWorkspaceGateway(),
            sessions, permissions, NoOpRunGateway.Instance, dispatcher);
        Task initialization = Task.CompletedTask;
        await dispatcher.InvokeAsync(() => initialization = model.InitializeAsync());
        var timeout = TimeSpan.FromSeconds(5);
        await initialization.WaitAsync(timeout);

        var current = CreatePermissionRequest() with { SessionId = firstSession.SessionId };
        var previous = new TaskCompletionSource<AgentChatPermissionProjection>();
        var next = new TaskCompletionSource<AgentChatPermissionProjection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        await dispatcher.InvokeAsync(() =>
        {
            model.SelectedSession = model.Sessions.Single(row => row.SessionId == firstSession.SessionId);
            permissions.Reload = token => (++reads == 1 ? previous.Task : next.Task).WaitAsync(token);
            model.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(model.PendingPermissionRequests) && model.HasPendingPermissionRequests)
                    applied.TrySetResult();
            };
            sessions.RaiseSessionChanged();
            sessions.RaiseSessionChanged();
        });
        await dispatcher.WaitForIdleAsync();
        await dispatcher.InvokeAsync(() =>
        {
            Assert.Equal(1, reads);
            model.SelectedSession = model.Sessions.Single(row => row.SessionId == otherId);
            model.SelectedSession = model.Sessions.Single(row => row.SessionId == firstSession.SessionId);
            sessions.RaiseSessionChanged();
        });
        await dispatcher.WaitForIdleAsync();
        await dispatcher.InvokeAsync(() =>
        {
            Assert.Equal(2, reads);
            previous.SetResult(new AgentChatPermissionProjection(99, null, [current with { RequestId = "retired" }]));
            Assert.False(applied.Task.IsCompleted);
            next.SetResult(new AgentChatPermissionProjection(2, null, [current]));
        });
        await applied.Task.WaitAsync(timeout);
        await dispatcher.InvokeAsync(() =>
        {
            Assert.Equal(2, reads);
            Assert.Equal(current, Assert.Single(model.PendingPermissionRequests));
        });
    }

    [Fact]
    public async Task ChatDisposalDrainsAnOutstandingPermissionReloadBeforeDispatcherShutdown()
    {
        using var dispatcher = new DedicatedTestDispatcher();
        var sessions = new DeferredTranscriptGateway(turnIsAvailable: true);
        var permissions = new SnapshotPermissionGateway();
        await using var model = new AgentChatViewModel(new StaticProfileGateway(), new StaticWorkspaceGateway(),
            sessions, permissions, NoOpRunGateway.Instance, dispatcher);
        Task initialization = Task.CompletedTask;
        await dispatcher.InvokeAsync(() => initialization = model.InitializeAsync());
        await initialization.WaitAsync(TimeSpan.FromSeconds(5));

        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<AgentChatPermissionProjection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        permissions.Reload = token =>
        {
            Interlocked.Increment(ref reads);
            started.TrySetResult(token);
            return reply.Task;
        };
        Task retirement;
        try
        {
            await dispatcher.InvokeAsync(sessions.RaiseSessionChanged);
            var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await dispatcher.InvokeAsync(sessions.RaiseSessionChanged);
            retirement = model.DisposeAsync().AsTask();
            Assert.True(token.IsCancellationRequested);
            Assert.False(retirement.IsCompleted);
        }
        finally
        {
            var late = CreatePermissionRequest() with { SessionId = sessions.Turn.SessionId };
            reply.TrySetResult(new AgentChatPermissionProjection(2, null, [late]));
        }
        await retirement.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(model.PendingPermissionRequests);
        Assert.Equal(1, reads);
    }

    private sealed class SnapshotPermissionGateway(params AgentPendingPermissionRequestRecord[] requests)
        : FallbackPermissionGateway(requests), IAgentChatPermissionCommandGateway
    {
        public Func<CancellationToken, Task<AgentChatPermissionProjection>>? Reload { get; set; }

        public Task<AgentChatPermissionProjection> LoadSessionPermissionsAsync(Guid sessionId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Reload is { } reload) return reload(cancellationToken);
            return Task.FromResult(new AgentChatPermissionProjection(1, GetSessionState(sessionId), ListPendingRequestsForSessionTree(sessionId)));
        }

    }
}
