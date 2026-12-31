extern alias AgentCore;

using AgentCore::Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Storage;
using Sunder.Package.Agent.TestSupport;
using Xunit;
using AgentAppRuntimePayloadLimits = AgentCore::Sunder.Package.Agent.Runtime.AgentRuntimePayloadLimits;
using AgentChatSnapshotHandler = Sunder.Package.Agent.Runtime.AgentChatSnapshotHandler;
using AgentRuntimeChangeHub = Sunder.Package.Agent.Runtime.AgentRuntimeChangeHub;
using AgentRuntimeTransportBudgetState = Sunder.Package.Agent.Runtime.AgentRuntimeTransportBudgetState;
using WorkerModels = Sunder.Package.Agent.Contracts.Models;
using WorkerRuntime = Sunder.Package.Agent.Runtime;
using static Sunder.Package.Agent.Tests.RuntimeSnapshotFixture;

namespace Sunder.Package.Agent.Tests;

[Collection("Runtime correctness")]
public sealed class ChatSnapshotHandlerTests
{
    [Fact]
    public async Task WorkspaceAgents_TrackExactFileRevisionsAndStayBoundToTheirWorkspace()
    {
        using var scope = RegressionTestPackageScope.Create();
        var runtime = CreateSnapshotRuntime(scope.Context);
        using var profiles = runtime.Profiles;
        using var changes = runtime.Changes;
        var root = Directory.CreateDirectory(Path.Combine(scope.RootPath, "checkout")).FullName;
        if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal)) root = "/private" + root;
        var global = Assert.Single(profiles.ListProfiles());
        var other = Assert.Single(runtime.Store.ListWorkspaces());
        var workspace = runtime.Workspaces.CreateWorkspace("Local").WorkspaceId;
        runtime.Workspaces.SaveWorkspaceAggregate(workspace, "Local", null,
            [new("checkout", workspace, root, true, 0, default, default)], [], null);
        var folder = Path.Combine(root, ".sunder", "agents");
        Assert.True((await profiles.ListWorkspaceProfilesAsync(workspace)).CanCreate);
        Assert.False(Directory.Exists(folder));
        var created = await profiles.CreateWorkspaceProfileAsync(workspace);
        var path = Assert.Single(Directory.GetFiles(folder, "*.json"));
        profiles.SaveProfile(WorkerModels.WorkspaceProfileId.ForEdit(created), global.DisplayName, "Project specific", "Inspect this checkout",
            "local", "chat", null, null, [new("tool", "read", "files")], chatModelSettingsJson: """{"speed":"fast"}""");
        Assert.Equal("chat", profiles.GetChatBinding(created.ProfileId)?.ModelId);
        Assert.Equal("read", Assert.Single(profiles.GetProfile(created.ProfileId)!.SelectableCapabilityAssignments!).CapabilityId);
        var handler = new AgentChatSnapshotHandler(runtime.Store, changes);
        var snapshot = await handler.HandleAsync(new(PreferredWorkspaceId: workspace, PreferredProfileId: created.ProfileId));
        Assert.Equal(created.ProfileId, snapshot.SelectedProfile?.ProfileId);
        Assert.Equal(2, snapshot.Profiles.Count);
        Assert.Equal([created.ProfileId, global.ProfileId], snapshot.Profiles.Select(p => p.ProfileId));
        Assert.All(snapshot.Profiles, p => Assert.Equal(global.DisplayName, p.DisplayName));
        Assert.Null(snapshot.Profiles[0].Instructions);
        Assert.Equal(global.ProfileId, (await handler.HandleAsync(new(PreferredWorkspaceId: workspace))).SelectedProfile?.ProfileId);
        var switched = await handler.HandleAsync(new(PreferredWorkspaceId: other.WorkspaceId, PreferredProfileId: created.ProfileId));
        Assert.Equal(global.ProfileId, Assert.Single(switched.Profiles).ProfileId);
        Assert.False(WorkerModels.WorkspaceProfileId.Allows(created.ProfileId, other.WorkspaceId));
        Assert.Throws<AgentSessionOperationException>(() =>
            runtime.Sessions.CreateSession("Wrong workspace", profileId: created.ProfileId, workspaceId: other.WorkspaceId));
        var session = runtime.Sessions.CreateSession("Scoped", profileId: created.ProfileId, workspaceId: workspace);
        Assert.Equal(created.ProfileId, session.ProfileId);
        var catalog = new AgentRuntimeCatalog(runtime.Sessions, profiles, runtime.Workspaces);
        const string capability = WorkerModels.AgentModelCapabilityKinds.Chat;
        Assert.Equal("chat", (await catalog.GetSessionModelBindingAsync(session.SessionId, capability))?.ModelId);
        const string caller = "example.automation";
        var request = Guid.NewGuid();
        WorkerRuntime.AgentInputReceipt Submit(Guid id) => runtime.Store.SubmitSessionInput(caller, id,
            session.SessionId, created.ProfileId, workspace, WorkerRuntime.AgentInputMode.Queue, 0, "Review this change");
        runtime.Store.SetSubmissionGrant(session.SessionId, workspace, created.ProfileId, caller, false);
        Assert.Equal(WorkerRuntime.AgentInputState.Pending, Submit(request).State);

        var preferred = new WorkerRuntime.AgentChatSnapshotRequest(PreferredWorkspaceId: workspace, PreferredProfileId: created.ProfileId);
        var enabled = await handler.HandleAsync(preferred);
        Assert.Same(enabled, await handler.HandleAsync(preferred));
        Assert.Equal(created.ProfileId, enabled.SelectedProfile?.ProfileId);
        var original = File.ReadAllBytes(path);
        var modified = File.GetLastWriteTimeUtc(path);
        await File.WriteAllTextAsync(path, File.ReadAllText(path).Replace("Inspect this checkout", "Inspect that checkout"));
        File.SetLastWriteTimeUtc(path, modified);
        var changedSnapshot = await handler.HandleAsync(preferred);
        Assert.Equal(enabled.Revision, changedSnapshot.Revision);
        Assert.Equal(created.ProfileId, changedSnapshot.SelectedProfile?.ProfileId);
        Assert.NotEqual(enabled.SelectedProfile!.UpdatedAtUtc, changedSnapshot.SelectedProfile!.UpdatedAtUtc);
        Assert.Equal("Inspect that checkout", profiles.GetProfile(created.ProfileId)?.Instructions);
        Assert.Empty(runtime.Store.GetSubmissionGrants(session.SessionId));
        Assert.Equal(WorkerRuntime.AgentInputState.Cancelled, Submit(request).State);
        File.WriteAllBytes(path, original);
        var restored = (await handler.HandleAsync(preferred)).SelectedProfile!;
        Assert.Equal(created.ProfileId, restored.ProfileId);
        Assert.NotEqual(enabled.SelectedProfile.UpdatedAtUtc, restored.UpdatedAtUtc);
        Assert.Throws<AgentSubmissionAccessException>(() => Submit(Guid.NewGuid()));

        await File.WriteAllTextAsync(path, """{"displayName":"Tester","instructions":"Inspect results"}""");
        Assert.Throws<AgentUserTurnAdmissionException>(() =>
            runtime.Store.SetSubmissionGrant(session.SessionId, workspace, created.ProfileId, caller, true));
        Assert.Equal("Tester", profiles.GetProfile(created.ProfileId)?.DisplayName);
        Assert.Null(profiles.GetChatBinding(created.ProfileId));
        Assert.Null(await catalog.GetSessionModelBindingAsync(session.SessionId, capability));
        Assert.Throws<AgentSubmissionAccessException>(() => Submit(Guid.NewGuid()));
        Assert.Equal(created.ProfileId, runtime.Sessions.CreateSession("Changed", profileId: created.ProfileId, workspaceId: workspace).ProfileId);
        Assert.Equal(2, (await handler.HandleAsync(new(PreferredWorkspaceId: workspace))).Profiles.Count);
        var row = Assert.Single((await profiles.ListWorkspaceProfilesAsync(workspace)).Profiles);
        var edit = WorkerModels.WorkspaceProfileId.ForEdit(row);
        Assert.False(WorkerModels.WorkspaceProfileId.Allows(edit, workspace));
        Assert.Null(profiles.GetProfile(edit));
        var legacy = row.ProfileId + ":" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
        Assert.Equal(row.ProfileId, (await profiles.ApproveWorkspaceProfileAsync(legacy)).ProfileId);
        await File.WriteAllTextAsync(path, """{"displayName":"Tester","instructions":"Changed during editing"}""");
        Assert.Equal("Changed during editing", profiles.GetProfile(created.ProfileId)?.Instructions);
        await Assert.ThrowsAsync<Sunder.Sdk.Rpc.SunderRpcException>(() => profiles.ApproveWorkspaceProfileAsync(legacy));
        await Assert.ThrowsAsync<Sunder.Sdk.Rpc.SunderRpcException>(() =>
            profiles.SaveProfileAsync(edit, "Old draft", null, null, null, null, null, null));
        Assert.Throws<AgentProfileOperationException>(() => profiles.DeleteProfile(edit));
        await Assert.ThrowsAsync<Sunder.Sdk.Rpc.SunderRpcException>(() =>
            profiles.SaveProfileAsync(row.ProfileId, "Unversioned draft", null, null, null, null, null, null));
        await Assert.ThrowsAsync<Sunder.Sdk.Rpc.SunderRpcException>(() => profiles.DeleteProfileAsync(row.ProfileId));
        Assert.Equal("Changed during editing", profiles.GetProfile(created.ProfileId)?.Instructions);
        Assert.Empty(runtime.Store.GetSubmissionGrants(session.SessionId));
        Assert.Equal(WorkerRuntime.AgentInputState.Cancelled, Submit(request).State);
        Assert.Throws<AgentSubmissionAccessException>(() => Submit(Guid.NewGuid()));
        runtime.Store.SetSubmissionGrant(session.SessionId, workspace, created.ProfileId, caller, false);
        var changed = Guid.NewGuid();
        Assert.Equal(WorkerRuntime.AgentInputState.Pending, Submit(changed).State);
        var currentBytes = File.ReadAllBytes(path);
        await File.AppendAllTextAsync(path, " ");
        Assert.Null(runtime.Store.AdmitNextQueuedInput());
        Assert.Equal(WorkerRuntime.AgentInputState.Cancelled, Submit(changed).State);
        Assert.Empty(runtime.Store.GetSubmissionGrants(session.SessionId));
        File.WriteAllBytes(path, currentBytes);
        runtime.Store.SetSubmissionGrant(session.SessionId, workspace, created.ProfileId, caller, false);
        using var reopened = new AgentLocalStore(scope.Context);
        Assert.Equal("Tester", reopened.GetProfile(created.ProfileId)?.DisplayName);
        await File.WriteAllTextAsync(Path.Combine(folder, "bad.json"), """{"displayName":"Bad","isInternal":true}""");
        var report = await profiles.ListWorkspaceProfilesAsync(workspace);
        Assert.NotNull(report.Warning);
        Assert.Equal(created.ProfileId, Assert.Single(report.Profiles).ProfileId);
        Assert.Single(runtime.Store.GetSubmissionGrants(session.SessionId));
        foreach (var invalid in new[] { false, true })
        {
            var pending = Guid.NewGuid();
            Assert.Equal(WorkerRuntime.AgentInputState.Pending, Submit(pending).State);
            var before = profiles.GetProfile(created.ProfileId)!;
            if (invalid) await File.WriteAllTextAsync(path, "{");
            else File.Delete(path);
            Assert.Empty((await profiles.ListWorkspaceProfilesAsync(workspace)).Profiles);
            Assert.Empty(runtime.Store.GetSubmissionGrants(session.SessionId));
            File.WriteAllBytes(path, currentBytes);
            Assert.NotEqual(before.UpdatedAtUtc, profiles.GetProfile(created.ProfileId)!.UpdatedAtUtc);
            Assert.Equal(WorkerRuntime.AgentInputState.Cancelled, Submit(pending).State);
            Assert.Throws<AgentSubmissionAccessException>(() => Submit(Guid.NewGuid()));
            runtime.Store.SetSubmissionGrant(session.SessionId, workspace, created.ProfileId, caller, false);
        }
        runtime.Workspaces.SaveWorkspaceAggregate(workspace, "Local", null,
            [new("replacement", workspace, root, true, 0, default, default)], [], null);
        Assert.Null(profiles.GetProfile(created.ProfileId));
        var moved = Assert.Single((await profiles.ListWorkspaceProfilesAsync(workspace)).Profiles);
        Assert.NotEqual(created.ProfileId, moved.ProfileId);
        Assert.Equal("Tester", profiles.GetProfile(moved.ProfileId)?.DisplayName);
        runtime.Workspaces.SaveWorkspaceAggregate(workspace, "Local", null,
            [new("checkout", workspace, root, true, 0, default, default)], [], null);
        profiles.DeleteProfile(WorkerModels.WorkspaceProfileId.ForEdit(profiles.GetProfile(created.ProfileId)!));
        Assert.False(File.Exists(path));
        Assert.Empty(runtime.Store.GetSubmissionGrants(session.SessionId));
        Assert.Single(profiles.ListProfiles());
    }

    [Fact]
    public async Task WorkspaceAgents_ResolveSharedSubagentNamesOnlyWithinTheCurrentCheckout()
    {
        using var scope = RegressionTestPackageScope.Create();
        var runtime = CreateSnapshotRuntime(scope.Context);
        using var profiles = runtime.Profiles;
        using var changes = runtime.Changes;
        var root = Directory.CreateDirectory(Path.Combine(scope.RootPath, "checkout")).FullName;
        if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal)) root = "/private" + root;
        var workspace = runtime.Workspaces.CreateWorkspace("Local").WorkspaceId;
        void SetRoot(string id) => runtime.Workspaces.SaveWorkspaceAggregate(workspace, "Local", null,
            [new(id, workspace, root, true, 0, default, default)], [], null);
        SetRoot("first");
        var created = await profiles.CreateWorkspaceProfileAsync(workspace);
        static string Scout(string id) => id[..(id.LastIndexOf('/') + 1)] + "scout";
        var original = Scout(created.ProfileId);
        const string source = "younics.ai.agent.subagents";
        profiles.SaveProfile(WorkerModels.WorkspaceProfileId.ForEdit(created), "Planner", null, null, null, null, null, null,
            [new("subagent", original, source), new("subagent", "global-reviewer", source)]);
        var path = Assert.Single(Directory.GetFiles(Path.Combine(root, ".sunder", "agents")));
        var json = await File.ReadAllTextAsync(path);
        Assert.Contains("workspace:scout", json);
        Assert.DoesNotContain(workspace, json);
        SetRoot("second");
        var moved = Assert.Single((await profiles.ListWorkspaceProfilesAsync(workspace)).Profiles);
        Assert.NotEqual(original, Scout(moved.ProfileId));
        Assert.Equal([Scout(moved.ProfileId), "global-reviewer"],
            moved.SelectableCapabilityAssignments!.Select(a => a.CapabilityId));
        Assert.Throws<AgentProfileOperationException>(() =>
            profiles.SaveProfile(WorkerModels.WorkspaceProfileId.ForEdit(moved), "Planner", null, null, null, null, null, null,
                [new("subagent", original, source)]));
        Assert.Equal(json, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task WorkspaceAgents_BoundDiscoveryAndRejectMalformedOrPrivilegedFiles()
    {
        using var scope = RegressionTestPackageScope.Create();
        var runtime = CreateSnapshotRuntime(scope.Context);
        using var profiles = runtime.Profiles;
        using var changes = runtime.Changes;
        var workspace = Assert.Single(runtime.Store.ListWorkspaces()).WorkspaceId;
        var root = Path.Combine(scope.RootPath, "checkout");
        if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal)) root = "/private" + root;
        var folder = Directory.CreateDirectory(Path.Combine(root, ".sunder", "agents")).FullName;
        runtime.Workspaces.SaveWorkspaceAggregate(workspace, "Local", null,
            [new("checkout", workspace, root, true, 0, default, default)], [], null);
        var created = await profiles.CreateWorkspaceProfileAsync(workspace);
        var valid = """{"displayName":"Reviewer","chatProviderId":"demo","chatModelId":"chat","capabilities":[{"kind":"tool","capabilityId":"read"}]}""";
        var invalid = new[]
        {
            """{"displayName":"Test","profileId":"spoof"}""", """{"displayName":"One","displayName":"Two"}""",
            """{"displayName":"Test","permissions":["all"]}""", """{"displayName":"Test","apiKey":"dummy"}""",
            """{"displayName":"Bad","capabilities":[null]}""", """{"displayName":"Test","chatModelSettingsJson":"[]"}""",
            "{", new string(' ', 65536) + valid,
        };
        for (var i = 0; i < invalid.Length; i++) File.WriteAllText(Path.Combine(folder, $"bad-{i}.json"), invalid[i]);
        File.WriteAllText(Path.Combine(folder, "Bad Name.json"), valid);
        File.WriteAllText(Path.Combine(folder, "reviewer.json"), valid);
        var list = await profiles.ListWorkspaceProfilesAsync(workspace);
        Assert.NotNull(list.Warning);
        Assert.Equal(2, list.Profiles.Count);
        var enabled = Assert.Single(list.Profiles, p => p.DisplayName == "Reviewer");
        Assert.Equal(enabled.ProfileId, profiles.GetProfile(enabled.ProfileId)?.ProfileId);
        Assert.Contains(profiles.ListWorkspaceChatProfiles(workspace, default), p => p.ProfileId == enabled.ProfileId);
        Assert.Equal("demo", enabled.ChatProviderId);
        Assert.Equal("read", Assert.Single(enabled.SelectableCapabilityAssignments!).CapabilityId);
        for (var i = 0; i < 33; i++) File.WriteAllText(Path.Combine(folder, $"agent-{i}.json"), valid);
        var excess = await profiles.ListWorkspaceProfilesAsync(workspace);
        Assert.False(excess.CanCreate);
        Assert.Empty(excess.Profiles);
        Assert.Null(profiles.GetProfile(created.ProfileId));
        await Assert.ThrowsAsync<Sunder.Sdk.Rpc.SunderRpcException>(() => profiles.CreateWorkspaceProfileAsync(workspace));
        for (var i = 0; i < 257; i++) File.WriteAllText(Path.Combine(folder, $"other-{i}"), "");
        Assert.Contains("256", (await profiles.ListWorkspaceProfilesAsync(workspace)).Warning);
        Assert.Single(profiles.ListProfiles());
    }

    [FileSystemFact(TestFileSystemCapability.FileSymbolicLinks, "Workspace agent containment requires links.",
        TestFileSystemCapability.DirectorySymbolicLinks, TestFileSystemCapability.HardLinks)]
    public async Task WorkspaceAgents_RefuseLinkedFilesAndDirectoriesForReadSaveAndDelete()
    {
        using var scope = RegressionTestPackageScope.Create();
        var runtime = CreateSnapshotRuntime(scope.Context);
        using var profiles = runtime.Profiles;
        using var changes = runtime.Changes;
        var workspace = Assert.Single(runtime.Store.ListWorkspaces()).WorkspaceId;
        var root = Directory.CreateDirectory(Path.Combine(scope.RootPath, "checkout")).FullName;
        if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal)) root = "/private" + root;
        runtime.Workspaces.SaveWorkspaceAggregate(workspace, "Local", null,
            [new("project", workspace, root, true, 0, default, default)], [], null);
        var created = await profiles.CreateWorkspaceProfileAsync(workspace);
        var id = created.ProfileId;
        var edit = WorkerModels.WorkspaceProfileId.ForEdit(created);
        var folder = Path.Combine(root, ".sunder", "agents");
        var path = Assert.Single(Directory.GetFiles(folder));
        var original = File.ReadAllBytes(path);
        var outside = Path.Combine(scope.RootPath, "outside");
        Directory.Move(folder, outside);
        var target = Path.Combine(outside, Path.GetFileName(path));
        void Refused()
        {
            Assert.Null(profiles.GetProfile(id));
            Assert.Throws<AgentProfileOperationException>(() => profiles.SaveProfile(edit, "Replacement", null, null, null, null, null, null));
            Assert.Throws<AgentProfileOperationException>(() => profiles.DeleteProfile(edit));
            Assert.Equal(original, File.ReadAllBytes(target));
        }
        Directory.CreateSymbolicLink(folder, outside);
        Refused();
        await Assert.ThrowsAsync<Sunder.Sdk.Rpc.SunderRpcException>(() => profiles.CreateWorkspaceProfileAsync(workspace));
        Assert.Single(Directory.GetFiles(outside));
        Directory.Delete(folder);
        Directory.CreateDirectory(folder);
        File.CreateSymbolicLink(path, target);
        Refused();
        File.Delete(path);
        TestFileSystemCapabilities.CreateHardLink(path, target);
        Refused();
        Assert.Empty((await profiles.ListWorkspaceProfilesAsync(workspace)).Profiles);
    }

    [Fact]
    public async Task ChatSnapshotHandler_ResolvesExplicitSelectionsWithoutReadingAppState()
    {
        using var scope = RegressionTestPackageScope.Create();
        var catalog = new RegressionTestExtensionCatalog();
        var store = new AgentLocalStore(scope.Context);
        var sessions = new AgentSessionService(store, catalog.SessionCleaners);
        var workspaces = new AgentWorkspaceService(store, catalog.SessionCleaners, sessions);
        var executionTargets = new AgentExecutionTargetService(catalog.ExecutionTargets);
        var tools = new AgentToolService(
            sessions,
            workspaces,
            executionTargets,
            catalog.ToolSources,
            catalog.ObservedToolExecutions);
        using var profiles = catalog.CreateProfileService(store, tools);
        var permissions = new AgentPermissionService(store, catalog.PermissionSurfaces);
        using var changes = new AgentRuntimeChangeHub(profiles, workspaces, sessions);
        var profile = Assert.Single(store.ListProfiles());
        var workspace = Assert.Single(store.ListWorkspaces());
        var rootSession = Assert.Single(store.ListSessionsForWorkspace(workspace.WorkspaceId));
        var childSession = sessions.CreateSession(
            "Child session",
            parentSessionId: rootSession.SessionId,
            rootSessionId: rootSession.SessionId,
            workspaceId: workspace.WorkspaceId);
        var checkpoint = sessions.SaveCheckpoint(
            rootSession.SessionId,
            1,
            WorkerModels.AgentRunStatus.Completed,
            "Snapshot complete.");
        var transcriptContent = new string('x', 10_000);
        sessions.AppendTextTurn(
            rootSession.SessionId,
            WorkerModels.AgentMessageRole.Assistant,
            transcriptContent);
        permissions.SetSessionUnrestrictedMode(rootSession.SessionId, true);
        var handler = new AgentChatSnapshotHandler(store, changes);

        var snapshot = await handler.HandleAsync(new WorkerRuntime.AgentChatSnapshotRequest(
            PreferredProfileId: "missing-preferred-profile",
            PreferredWorkspaceId: "missing-preferred-workspace",
            PreferredSessionId: Guid.NewGuid()));

        Assert.Equal(changes.Revision, snapshot.Revision);
        Assert.Equal(changes.InstanceId, snapshot.RuntimeInstanceId);
        Assert.Equal(snapshot.Revision, snapshot.InitialTranscript.Revision);
        Assert.Equal(profile.ProfileId, snapshot.SelectedProfile?.ProfileId);
        Assert.Equal(workspace.WorkspaceId, snapshot.SelectedWorkspace?.WorkspaceId);
        Assert.Equal(rootSession.SessionId, snapshot.SelectedSession?.Session.SessionId);
        Assert.Equal(checkpoint.CheckpointId, snapshot.SelectedSession?.Checkpoint?.CheckpointId);
        Assert.Contains(snapshot.WorkspaceSessions, item => item.Session.SessionId == childSession.SessionId);
        Assert.True(snapshot.Permissions.SessionState?.IsUnrestrictedModeEnabled);
        Assert.DoesNotContain(
            typeof(AgentChatPermissionProjection).GetProperties(),
            property => property.Name is "Actions" or "Overrides");
        var transcriptItem = Assert.Single(snapshot.InitialTranscript.Turns).Items[0];
        Assert.Equal(transcriptContent, transcriptItem.TextContent);
        Assert.False(transcriptItem.WasTruncated);
    }

    [Fact]
    public async Task ChatSnapshotHandler_PrefersValidRequestedSelectionsWithoutPersistingThem()
    {
        using var scope = RegressionTestPackageScope.Create();
        var catalog = new RegressionTestExtensionCatalog();
        var store = new AgentLocalStore(scope.Context);
        var sessions = new AgentSessionService(store, catalog.SessionCleaners);
        var workspaces = new AgentWorkspaceService(store, catalog.SessionCleaners, sessions);
        var executionTargets = new AgentExecutionTargetService(catalog.ExecutionTargets);
        var tools = new AgentToolService(
            sessions,
            workspaces,
            executionTargets,
            catalog.ToolSources,
            catalog.ObservedToolExecutions);
        using var profiles = catalog.CreateProfileService(store, tools);
        var permissions = new AgentPermissionService(store, catalog.PermissionSurfaces);
        using var changes = new AgentRuntimeChangeHub(profiles, workspaces, sessions);
        var storedProfile = await profiles.CreateProfileAsync("Stored profile");
        var preferredProfile = await profiles.CreateProfileAsync("Preferred profile");
        var storedWorkspace = workspaces.CreateWorkspace("Stored workspace");
        var preferredWorkspace = workspaces.CreateWorkspace("Preferred workspace");
        var storedSession = sessions.CreateSession(
            "Stored session",
            workspaceId: storedWorkspace.WorkspaceId);
        var preferredSession = sessions.CreateSession(
            "Preferred session",
            workspaceId: preferredWorkspace.WorkspaceId);
        var handler = new AgentChatSnapshotHandler(store, changes);

        var snapshot = await handler.HandleAsync(new WorkerRuntime.AgentChatSnapshotRequest(
            PreferredProfileId: preferredProfile.ProfileId,
            PreferredWorkspaceId: preferredWorkspace.WorkspaceId,
            PreferredSessionId: preferredSession.SessionId));

        Assert.Equal(preferredProfile.ProfileId, snapshot.SelectedProfile?.ProfileId);
        Assert.Equal(preferredWorkspace.WorkspaceId, snapshot.SelectedWorkspace?.WorkspaceId);
        Assert.Equal(preferredSession.SessionId, snapshot.SelectedSession?.Session.SessionId);
        Assert.NotEqual(storedProfile.ProfileId, snapshot.SelectedProfile?.ProfileId);
        Assert.NotEqual(storedWorkspace.WorkspaceId, snapshot.SelectedWorkspace?.WorkspaceId);
        Assert.NotEqual(storedSession.SessionId, snapshot.SelectedSession?.Session.SessionId);
    }

    [Fact]
    public async Task ChatSnapshotHandler_ReusesUnchangedSnapshotAndInvalidatesForRuntimeChanges()
    {
        using var scope = RegressionTestPackageScope.Create();
        var catalog = new RegressionTestExtensionCatalog();
        var store = new AgentLocalStore(scope.Context);
        var sessions = new AgentSessionService(store, catalog.SessionCleaners);
        var workspaces = new AgentWorkspaceService(store, catalog.SessionCleaners, sessions);
        var executionTargets = new AgentExecutionTargetService(catalog.ExecutionTargets);
        var tools = new AgentToolService(
            sessions,
            workspaces,
            executionTargets,
            catalog.ToolSources,
            catalog.ObservedToolExecutions);
        using var profiles = catalog.CreateProfileService(store, tools);
        using var changes = new AgentRuntimeChangeHub(profiles, workspaces, sessions);
        var profile = await profiles.CreateProfileAsync("Cached profile");
        var workspace = workspaces.CreateWorkspace("Cached workspace");
        var session = sessions.CreateSession(
            "Cached session",
            profileId: profile.ProfileId,
            workspaceId: workspace.WorkspaceId);
        var handler = new AgentChatSnapshotHandler(store, changes);
        var request = new WorkerRuntime.AgentChatSnapshotRequest(
            PreferredProfileId: profile.ProfileId,
            PreferredWorkspaceId: workspace.WorkspaceId,
            PreferredSessionId: session.SessionId);

        var first = await handler.HandleAsync(request);
        var cached = await handler.HandleAsync(request);
        sessions.AppendTextTurn(session.SessionId, WorkerModels.AgentMessageRole.User, "Invalidate the cache.");
        var refreshed = await handler.HandleAsync(request);

        Assert.Same(first, cached);
        Assert.NotSame(first, refreshed);
        Assert.True(refreshed.Revision > first.Revision);
        Assert.Equal("Invalidate the cache.", Assert.Single(refreshed.InitialTranscript.Turns).Items[0].TextContent);
    }

    [Fact]
    public async Task ChatSnapshotHandler_InvalidatesWhenRequestedSessionSelectionChanges()
    {
        using var scope = RegressionTestPackageScope.Create();
        var catalog = new RegressionTestExtensionCatalog();
        var store = new AgentLocalStore(scope.Context);
        var sessions = new AgentSessionService(store, catalog.SessionCleaners);
        var workspaces = new AgentWorkspaceService(store, catalog.SessionCleaners, sessions);
        var executionTargets = new AgentExecutionTargetService(catalog.ExecutionTargets);
        var tools = new AgentToolService(
            sessions,
            workspaces,
            executionTargets,
            catalog.ToolSources,
            catalog.ObservedToolExecutions);
        using var profiles = catalog.CreateProfileService(store, tools);
        using var changes = new AgentRuntimeChangeHub(profiles, workspaces, sessions);
        var workspace = workspaces.CreateWorkspace("Selection workspace");
        var firstSession = sessions.CreateSession("First session", workspaceId: workspace.WorkspaceId);
        var secondSession = sessions.CreateSession("Second session", workspaceId: workspace.WorkspaceId);
        var handler = new AgentChatSnapshotHandler(store, changes);
        var firstRequest = new WorkerRuntime.AgentChatSnapshotRequest(
            PreferredWorkspaceId: workspace.WorkspaceId,
            PreferredSessionId: firstSession.SessionId);
        var secondRequest = firstRequest with { PreferredSessionId = secondSession.SessionId };

        var first = await handler.HandleAsync(firstRequest);
        var second = await handler.HandleAsync(secondRequest);

        Assert.NotSame(first, second);
        Assert.Equal(firstSession.SessionId, first.SelectedSession?.Session.SessionId);
        Assert.Equal(secondSession.SessionId, second.SelectedSession?.Session.SessionId);
    }

    [Fact]
    public async Task ChatSnapshot_ReadTransactionDoesNotMixWorkspaceAggregateMutationStages()
    {
        using var scope = RegressionTestPackageScope.Create();
        var runtime = CreateSnapshotRuntime(scope.Context);
        using var profiles = runtime.Profiles;
        using var changes = runtime.Changes;
        var profile = await profiles.CreateProfileAsync("Atomic profile");
        var workspace = runtime.Workspaces.CreateWorkspace("Before mutation");
        var beforePath = CreateWorkspacePath(workspace.WorkspaceId, "before");
        runtime.Workspaces.SaveWorkspaceAggregate(
            workspace.WorkspaceId,
            "Before mutation",
            null,
            [beforePath],
            [],
            null);
        runtime.Sessions.CreateSession(
            "Atomic session",
            profileId: profile.ProfileId,
            workspaceId: workspace.WorkspaceId);
        var handler = new AgentChatSnapshotHandler(runtime.Store, changes);
        var mutationReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseMutation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.Store.WorkspaceAggregateStageCompleted = stage =>
        {
            if (!string.Equals(stage, "workspace", StringComparison.Ordinal))
            {
                return;
            }
            mutationReached.TrySetResult();
            releaseMutation.Task.GetAwaiter().GetResult();
        };
        var mutation = Task.Run(() => runtime.Workspaces.SaveWorkspaceAggregate(
            workspace.WorkspaceId,
            "After mutation",
            null,
            [CreateWorkspacePath(workspace.WorkspaceId, "after")],
            [],
            null));

        try
        {
            await mutationReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var snapshot = await handler.HandleAsync(new WorkerRuntime.AgentChatSnapshotRequest());

            Assert.Equal("Before mutation", snapshot.SelectedWorkspace?.DisplayName);
            Assert.EndsWith(
                "before",
                Assert.Single(snapshot.SelectedWorkspace!.Paths).HostPath,
                StringComparison.Ordinal);
        }
        finally
        {
            releaseMutation.TrySetResult();
            await mutation.WaitAsync(TimeSpan.FromSeconds(10));
            runtime.Store.WorkspaceAggregateStageCompleted = null;
        }
    }

    [Fact]
    public async Task ChatSnapshot_IncludesActiveRunCheckpoint()
    {
        using var scope = RegressionTestPackageScope.Create();
        var runtime = CreateSnapshotRuntime(scope.Context);
        using var profiles = runtime.Profiles;
        using var changes = runtime.Changes;
        var profile = await profiles.CreateProfileAsync("Running profile");
        var workspace = runtime.Workspaces.CreateWorkspace("Running workspace");
        var session = runtime.Sessions.CreateSession(
            "Running session",
            profileId: profile.ProfileId,
            workspaceId: workspace.WorkspaceId);
        var checkpoint = runtime.Sessions.SaveCheckpoint(
            session.SessionId,
            7,
            WorkerModels.AgentRunStatus.Running,
            "Running now.");
        var handler = new AgentChatSnapshotHandler(
            runtime.Store,
            changes);

        var snapshot = await handler.HandleAsync(new WorkerRuntime.AgentChatSnapshotRequest(
            PreferredWorkspaceId: workspace.WorkspaceId,
            PreferredSessionId: session.SessionId));

        Assert.Equal(checkpoint, snapshot.SelectedSession?.Checkpoint);
        Assert.Equal(WorkerModels.AgentRunStatus.Running, snapshot.SelectedSession?.Checkpoint?.Status);
    }

    [Fact]
    public async Task ChatSnapshot_JsonRoundTripsAndStaysUnderRuntimePayloadLimit()
    {
        using var scope = RegressionTestPackageScope.Create();
        var runtime = CreateSnapshotRuntime(scope.Context);
        using var profiles = runtime.Profiles;
        using var changes = runtime.Changes;
        var profile = await profiles.CreateProfileAsync("Payload profile");
        var workspace = runtime.Workspaces.CreateWorkspace("Payload workspace");
        var session = runtime.Sessions.CreateSession(
            "Payload session",
            profileId: profile.ProfileId,
            workspaceId: workspace.WorkspaceId);
        var large = new string('x', 4_000);
        for (var index = 0; index < 180; index++)
        {
            runtime.Sessions.AppendToolResultTurn(
                session.SessionId,
                $"call-{index}",
                "payload_tool",
                large,
                large,
                large,
                large,
                large,
                wasTruncated: false,
                isError: false,
                errorCode: null,
                backendId: "payload",
                presentationPayloadJson: large);
        }
        var handler = new AgentChatSnapshotHandler(
            runtime.Store,
            changes);

        var snapshot = await handler.HandleAsync(new WorkerRuntime.AgentChatSnapshotRequest(
            InitialTranscriptLimit: 500,
            PreferredWorkspaceId: workspace.WorkspaceId,
            PreferredSessionId: session.SessionId));
        var roundTrip = AgentChatSnapshotPayload.RoundTrip(snapshot);

        Assert.False(snapshot.InitialTranscript.HasMore);
        Assert.Equal(180, snapshot.InitialTranscript.Turns.Count);
        Assert.All(snapshot.InitialTranscript.Turns, turn =>
        {
            var item = Assert.Single(turn.Items);
            Assert.True(item.IsToolHeaderProjection);
            Assert.True(item.ToolHasDetails);
            Assert.Null(item.TextContent);
            Assert.Null(item.ArgumentsJson);
            Assert.Null(item.ResultSummary);
            Assert.Null(item.StructuredPayloadJson);
            Assert.Null(item.SourcesJson);
            Assert.Null(item.PresentationPayloadJson);
        });
        Assert.True(
            AgentChatSnapshotPayload.GetSerializedByteCount(snapshot)
            <= AgentAppRuntimePayloadLimits.GetResponsePayloadBytes(
                AgentAppRuntimePayloadLimits.StandardFallbackProfile));
        Assert.True(
            AgentChatSnapshotPayload.GetSerializedByteCount(snapshot)
            < AgentAppRuntimePayloadLimits.StandardFallbackProfile.ResponseValueBytes);
        Assert.Equal(snapshot.SelectedSession?.Session.SessionId, roundTrip.SelectedSession?.Session.SessionId);
        Assert.Equal(snapshot.InitialTranscript.Turns.Count, roundTrip.InitialTranscript.Turns.Count);
    }

    [Fact]
    public async Task ChatSnapshot_OversizedSingleTurnRemainsCursorReachable()
    {
        using var scope = RegressionTestPackageScope.Create();
        var runtime = CreateSnapshotRuntime(scope.Context);
        using var profiles = runtime.Profiles;
        using var changes = runtime.Changes;
        var profile = await profiles.CreateProfileAsync("Oversized turn profile");
        var workspace = runtime.Workspaces.CreateWorkspace("Oversized turn workspace");
        var session = runtime.Sessions.CreateSession(
            "Oversized turn session",
            profileId: profile.ProfileId,
            workspaceId: workspace.WorkspaceId);
        var turn = runtime.Sessions.AppendTextTurn(
            session.SessionId,
            WorkerModels.AgentMessageRole.Assistant,
            new string('x', 6 * 1024 * 1024));
        var transportBudgets = new AgentRuntimeTransportBudgetState();
        var browser = transportBudgets.Negotiate(new WorkerRuntime.AgentTransportProfileRequest(
            1024 * 1024,
            1024 * 1024,
            1024 * 1024,
            0,
            RuntimeReported: true));
        var handler = new AgentChatSnapshotHandler(
            runtime.Store,
            changes,
            transportBudgets);

        var request = new WorkerRuntime.AgentChatSnapshotRequest(
            InitialTranscriptLimit: 1,
            PreferredWorkspaceId: workspace.WorkspaceId,
            PreferredSessionId: session.SessionId);
        var snapshot = await handler.HandleAsync(request with { ResponseValueBytes = browser.ResponseValueBytes });
        var projectedTurn = Assert.Single(snapshot.InitialTranscript.Turns);

        Assert.Equal(turn.TurnId, projectedTurn.TurnId);
        Assert.True(snapshot.InitialTranscript.HasMore);
        Assert.Equal(turn.TurnId, snapshot.InitialTranscript.Continuation?.TurnId);
        var projectedItem = Assert.Single(projectedTurn.Items);
        Assert.True(projectedItem.WasTruncated);
        Assert.Contains(
            "Content truncated for display",
            projectedItem.TextContent,
            StringComparison.Ordinal);
        Assert.True(
            AgentChatSnapshotPayload.GetSerializedByteCount(snapshot)
            <= AgentAppRuntimePayloadLimits.GetResponsePayloadBytes(AgentRoleBoundary.As<AgentTransportProfile>(browser)));
        var roundTrip = AgentChatSnapshotPayload.RoundTrip(snapshot);
        Assert.Equal(turn.TurnId, roundTrip.InitialTranscript.Continuation?.TurnId);
        var desktop = await handler.HandleAsync(request);
        var item = Assert.Single(Assert.Single(desktop.InitialTranscript.Turns).Items);
        Assert.False(item.WasTruncated);
        Assert.Equal(6 * 1024 * 1024, item.TextContent?.Length);
    }

    [Fact]
    public async Task ChatSnapshot_DoesNotFanOutToExtensionCatalogs()
    {
        using var scope = RegressionTestPackageScope.Create();
        var catalog = new CountingExtensionCatalog();
        var runtime = CreateSnapshotRuntime(scope.Context, catalog);
        using var profiles = runtime.Profiles;
        using var changes = runtime.Changes;
        var profile = await profiles.CreateProfileAsync("Catalog profile");
        var workspace = runtime.Workspaces.CreateWorkspace("Catalog workspace");
        runtime.Sessions.CreateSession(
            "Catalog session",
            profileId: profile.ProfileId,
            workspaceId: workspace.WorkspaceId);
        var baselineCalls = catalog.InvocationCount;
        var handler = new AgentChatSnapshotHandler(
            runtime.Store,
            changes);

        _ = await handler.HandleAsync(new WorkerRuntime.AgentChatSnapshotRequest(
            PreferredWorkspaceId: workspace.WorkspaceId));

        Assert.Equal(baselineCalls, catalog.InvocationCount);
    }

    private static WorkerModels.AgentWorkspacePathRecord CreateWorkspacePath(
        string workspaceId,
        string name)
    {
        var now = DateTimeOffset.UtcNow;
        return new WorkerModels.AgentWorkspacePathRecord(
            Guid.NewGuid().ToString("N"),
            workspaceId,
            Path.Combine(Path.GetTempPath(), name),
            true,
            0,
            now,
            now);
    }

    private sealed class CountingExtensionCatalog : RegressionTestExtensionCatalog
    {
        public int InvocationCount => DiscoveryCount;
    }
}
