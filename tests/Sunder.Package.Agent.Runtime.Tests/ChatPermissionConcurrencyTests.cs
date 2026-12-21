extern alias AgentCore;

using System.Reflection;
using AgentCore::Sunder.Package.Agent.Contracts.Models;
using AgentCore::Sunder.Package.Agent.PackageViews;
using AgentCore::Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Services;
using Xunit;
using AgentPermissionCommandHandler = Sunder.Package.Agent.Runtime.AgentPermissionCommandHandler;
using WorkerRuntime = Sunder.Package.Agent.Runtime;
using static Sunder.Package.Agent.Tests.RuntimeSnapshotFixture;

namespace Sunder.Package.Agent.Tests;

[Collection("Runtime correctness")]
public sealed class ChatPermissionConcurrencyTests
{
    [Theory]
    [InlineData(1, true, false)]
    [InlineData(1, false, true)]
    [InlineData(101, false, false)]
    public async Task ChatViewModel_OnlyAcceptsLowerPermissionRevisionAfterRuntimeReset(
        long revision, bool restart, bool expected)
    {
        var initial = CreateChatSnapshot(100);
        var sessionId = initial.SelectedSession!.Session.SessionId;
        initial = initial with
        {
            Permissions = new AgentChatPermissionProjection(100, new AgentSessionPermissionState(sessionId, true), []),
        };
        using var gateway = new AgentAppRuntimeGateway(new StaticChatSnapshotRuntimeClient(initial));
        using var viewModel = new AgentChatViewModel(gateway, gateway, gateway, gateway, gateway);
        await viewModel.InitializeAsync();
        Assert.True(viewModel.IsUnrestrictedModeEnabled);

        var snapshot = initial with
        {
            Revision = restart ? 1 : 101,
            RuntimeInstanceId = restart ? "runtime-2" : initial.RuntimeInstanceId,
            InitialTranscript = initial.InitialTranscript with { Revision = restart ? 1 : 101 },
            Permissions = new AgentChatPermissionProjection(revision, new AgentSessionPermissionState(sessionId, false), []),
        };
        typeof(AgentChatViewModel).GetMethod("ApplyChatSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(viewModel, [snapshot, true]);
        Assert.Equal(expected, viewModel.IsUnrestrictedModeEnabled);
    }

    [Fact]
    public async Task PermissionHandler_GlobalModeIsExplicitAndDoesNotExposeSessionRequests()
    {
        using var scope = RegressionTestPackageScope.Create();
        var runtime = CreateSnapshotRuntime(scope.Context);
        using var profiles = runtime.Profiles;
        using var catalog = new RegressionTestExtensionCatalog();
        var permissions = new AgentPermissionService(runtime.Store, catalog.PermissionSurfaces);
        var handler = new AgentPermissionCommandHandler(permissions, runtime.Changes);
        var session = Assert.Single(runtime.Store.ListSessions());
        var read = new WorkerRuntime.AgentPermissionCommand(WorkerRuntime.AgentPermissionCommandKind.Read);
        Assert.True((await handler.HandleAsync(read)).SessionState?.IsUnrestrictedModeEnabled);
        var change = new WorkerRuntime.AgentPermissionCommand(WorkerRuntime.AgentPermissionCommandKind.SetUnrestricted);
        await Assert.ThrowsAsync<WorkerRuntime.AgentOwnerOperationException>(() => handler.HandleAsync(change).AsTask());
        await Assert.ThrowsAsync<WorkerRuntime.AgentOwnerOperationException>(() =>
            handler.HandleAsync(change with { SessionId = Guid.Empty, IsEnabled = false }).AsTask());
        var global = await handler.HandleAsync(change with { IsEnabled = false });
        Assert.False(global.SessionState?.IsUnrestrictedModeEnabled);
        Assert.Empty(global.PendingRequests);
        var chat = await handler.HandleAsync(read with { SessionId = session.SessionId });
        Assert.Equal(session.SessionId, chat.SessionState?.SessionId);
        Assert.False(chat.SessionState?.IsUnrestrictedModeEnabled);
        Assert.Empty(chat.Actions);
        Assert.Empty(chat.Overrides);
    }

    [Fact]
    public async Task PermissionHandler_UnknownCommandIsRejected()
    {
        using var scope = RegressionTestPackageScope.Create();
        var runtime = CreateSnapshotRuntime(scope.Context);
        using var profiles = runtime.Profiles;
        using var catalog = new RegressionTestExtensionCatalog();
        var permissions = new AgentPermissionService(runtime.Store, catalog.PermissionSurfaces);
        var handler = new AgentPermissionCommandHandler(permissions, runtime.Changes);

        var exception = await Assert.ThrowsAsync<WorkerRuntime.AgentOwnerOperationException>(() => handler.HandleAsync(
            new WorkerRuntime.AgentPermissionCommand((WorkerRuntime.AgentPermissionCommandKind)int.MaxValue)).AsTask());

        Assert.Equal("Unknown permission command.", exception.Message);
    }
}
