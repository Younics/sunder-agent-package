using System.Collections.Concurrent;
using Sunder.Package.Agent.Contracts.Contracts;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Protocol;
using Sunder.Package.Agent.Storage;
using Sunder.Package.Agent.Runtime;
using Sunder.Sdk.Services;
using AgentServices = Sunder.Generated.Packages.Younics_Ai_Agent_Services;

namespace Sunder.Package.Agent.Services;

public sealed class AgentWorkspaceService : IAgentWorkspaceGateway
{
    public const string UnassignedSessionsWorkspaceId = AgentLocalStore.UnassignedSessionsWorkspaceId;
    public const string UnassignedSessionsWorkspaceDisplayName = AgentLocalStore.UnassignedSessionsWorkspaceDisplayName;

    private readonly AgentLocalStore _store;
    private readonly IServiceProviders<AgentServices.ISessionCleanerService>? _cleaners;
    private readonly AgentSessionService? _sessionService;
    private readonly ConcurrentDictionary<string, object> _executionContextSyncRoots = new(StringComparer.Ordinal);

    public AgentWorkspaceService(
        AgentLocalStore store,
        IServiceProviders<AgentServices.ISessionCleanerService>? cleaners = null,
        AgentSessionService? sessionService = null)
    {
        _store = store;
        _cleaners = cleaners;
        _sessionService = sessionService;
    }

    public event Action? WorkspacesChanged;

    internal object GetExecutionContextSyncRoot(string workspaceId)
        => _executionContextSyncRoots.GetOrAdd(workspaceId, static _ => new object());

    public IReadOnlyList<AgentWorkspaceRecord> ListWorkspaces()
    {
        return _store.ListWorkspaces();
    }

    public Task<IReadOnlyList<AgentWorkspaceRecord>> ListWorkspacesAsync(
        CancellationToken cancellationToken = default)
        => _store.ListWorkspacesAsync(cancellationToken);

    public AgentWorkspaceRecord? GetWorkspace(string workspaceId)
    {
        return _store.GetWorkspace(workspaceId);
    }

    public Task<AgentWorkspaceRecord?> GetWorkspaceAsync(
        string workspaceId,
        CancellationToken cancellationToken = default)
        => _store.GetWorkspaceAsync(workspaceId, cancellationToken);

    public AgentWorkspaceRecord CreateWorkspace(string displayName)
        => CreateWorkspace(displayName, selectedProfileId: null);

    internal AgentWorkspaceRecord CreateWorkspace(string displayName, string? selectedProfileId)
    {
        var (workspace, session) = _store.CreateWorkspaceWithFirstSession(
            string.IsNullOrWhiteSpace(displayName) ? "New Workspace" : displayName.Trim(), selectedProfileId);
        NotifyWorkspacesChanged();
        _sessionService?.PublishCommittedSessionChanged(session.SessionId);
        return workspace;
    }

    public void SaveWorkspace(
        string workspaceId,
        string displayName,
        string? description)
    {
        lock (GetExecutionContextSyncRoot(workspaceId))
        {
            var existing = _store.GetWorkspace(workspaceId)
                ?? throw new AgentWorkspaceOperationException($"Workspace '{workspaceId}' was not found.");

            var next = existing with
            {
                DisplayName = string.IsNullOrWhiteSpace(displayName) ? "Unnamed Workspace" : displayName.Trim(),
                Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim(),
                UpdatedAtUtc = DateTimeOffset.UtcNow,
            };

            _store.SaveWorkspace(next);
        }
        NotifyWorkspacesChanged();
    }

    public void SaveWorkspacePaths(string workspaceId, IReadOnlyList<AgentWorkspacePathRecord> paths)
    {
        SaveWorkspacePathsCore(workspaceId, paths);
        NotifyWorkspacesChanged();
    }

    public void SaveWorkspaceDocuments(string workspaceId, IReadOnlyList<AgentWorkspaceDocumentRecord> documents)
    {
        SaveWorkspaceDocumentsCore(workspaceId, documents);
        NotifyWorkspacesChanged();
    }

    public void SaveWorkspaceAggregate(
        string workspaceId,
        string displayName,
        string? description,
        IReadOnlyList<AgentWorkspacePathRecord> paths,
        IReadOnlyList<AgentWorkspaceDocumentRecord> documents,
        string? executionTargetId)
        => SaveWorkspaceAggregate(workspaceId, displayName, description, paths, documents, executionTargetId, false);

    internal void SaveWorkspaceAggregate(
        string workspaceId,
        string displayName,
        string? description,
        IReadOnlyList<AgentWorkspacePathRecord> paths,
        IReadOnlyList<AgentWorkspaceDocumentRecord> documents,
        string? executionTargetId,
        bool fromApp)
    {
        lock (GetExecutionContextSyncRoot(workspaceId))
        {
            var existing = _store.GetWorkspace(workspaceId)
                ?? throw new AgentWorkspaceOperationException($"Workspace '{workspaceId}' was not found.");
            var now = DateTimeOffset.UtcNow;
            var workspace = existing with
            {
                DisplayName = string.IsNullOrWhiteSpace(displayName) ? "Unnamed Workspace" : displayName.Trim(),
                Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim(),
                UpdatedAtUtc = now,
            };
            var existingBinding = _store.ListWorkspaceBindings(workspaceId)
                .FirstOrDefault(binding => string.Equals(
                    binding.Role,
                    AgentWorkspaceBindingRoles.PrimaryExecutionTarget,
                    StringComparison.OrdinalIgnoreCase));
            var binding = string.IsNullOrWhiteSpace(executionTargetId)
                ? null
                : existingBinding is null
                    ? new AgentWorkspaceBindingRecord(
                        BuildPrimaryBindingId(workspaceId),
                        workspaceId,
                        AgentWorkspaceBindingRoles.ExecutionTargetExtensionPoint,
                        executionTargetId,
                        AgentWorkspaceBindingRoles.PrimaryExecutionTarget,
                        true,
                        0,
                        now,
                        now)
                    : existingBinding with
                    {
                        ContributionId = executionTargetId,
                        IsEnabled = true,
                        UpdatedAtUtc = now,
                    };
            _store.SaveWorkspaceAggregate(
                workspace,
                NormalizePathRecords(workspaceId, paths, fromApp),
                NormalizeDocumentRecords(workspaceId, documents, fromApp),
                binding);
        }
        NotifyWorkspacesChanged();
    }

    public async Task DeleteWorkspaceAsync(string workspaceId, CancellationToken cancellationToken = default)
    {
        var cleaners = await (_sessionService?.SnapshotSessionDataCleanersAsync(cancellationToken)
            ?? AgentSessionService.SnapshotSessionDataCleanersAsync(_cleaners, cancellationToken)).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var deletedSessionIds = DeleteWorkspaceRecords(workspaceId, cleaners);
        if (_sessionService is not null)
            await _sessionService.CompleteSessionDeletionAsync(deletedSessionIds).ConfigureAwait(false);
        else if (_cleaners is not null)
        {
            try { await AgentSessionCleanupDispatcher.DispatchAvailableNowAsync(_store, _cleaners).ConfigureAwait(false); }
            catch { /* Cleanup jobs remain durable after the committed workspace deletion. */ }
        }
    }

    internal IReadOnlyList<Guid> DeleteWorkspaceRecords(string workspaceId, IReadOnlyList<AgentSessionDataCleanerIdentity> cleaners)
    {
        IReadOnlyList<Guid> deletedSessionIds;
        lock (GetExecutionContextSyncRoot(workspaceId))
            deletedSessionIds = _store.DeleteWorkspaceWithSessions(workspaceId, cleaners);
        NotifyWorkspacesChanged();
        return deletedSessionIds;
    }

    public void ImportWorkspace(
        AgentWorkspaceRecord workspace,
        IReadOnlyList<AgentWorkspacePathRecord>? paths = null,
        IReadOnlyList<AgentWorkspaceDocumentRecord>? documents = null,
        string? primaryExecutionTargetId = null)
    {
        if (string.IsNullOrWhiteSpace(workspace.WorkspaceId))
        {
            throw new AgentWorkspaceOperationException("Workspace id cannot be empty.");
        }

        var workspaceId = workspace.WorkspaceId.Trim();
        lock (GetExecutionContextSyncRoot(workspaceId))
        {
            var existing = _store.GetWorkspace(workspaceId);
            var now = DateTimeOffset.UtcNow;
            var imported = new AgentWorkspaceRecord(
                workspaceId,
                string.IsNullOrWhiteSpace(workspace.DisplayName) ? "Imported Workspace" : workspace.DisplayName.Trim(),
                string.IsNullOrWhiteSpace(workspace.Description) ? null : workspace.Description.Trim(),
                existing?.CreatedAtUtc ?? now,
                now);
            var existingBinding = _store.ListWorkspaceBindings(workspaceId)
                .FirstOrDefault(binding => string.Equals(
                    binding.Role,
                    AgentWorkspaceBindingRoles.PrimaryExecutionTarget,
                    StringComparison.OrdinalIgnoreCase));
            var binding = string.IsNullOrWhiteSpace(primaryExecutionTargetId)
                ? existingBinding
                : existingBinding is null
                    ? new AgentWorkspaceBindingRecord(
                        BuildPrimaryBindingId(workspaceId),
                        workspaceId,
                        AgentWorkspaceBindingRoles.ExecutionTargetExtensionPoint,
                        primaryExecutionTargetId.Trim(),
                        AgentWorkspaceBindingRoles.PrimaryExecutionTarget,
                        IsEnabled: true,
                        SortOrder: 0,
                        now,
                        now)
                    : existingBinding with
                    {
                        ContributionId = primaryExecutionTargetId.Trim(),
                        IsEnabled = true,
                        UpdatedAtUtc = now,
                    };
            _store.SaveWorkspaceAggregate(
                imported,
                paths is null
                    ? existing?.Paths ?? []
                    : NormalizePathRecords(workspaceId, paths),
                documents is null
                    ? existing?.Documents ?? []
                    : NormalizeDocumentRecords(workspaceId, documents),
                binding);
        }

        NotifyWorkspacesChanged();
    }

    public void NotifyWorkspacesImported()
        => NotifyWorkspacesChanged();

    public IReadOnlyList<AgentWorkspaceBindingRecord> ListBindings(string workspaceId)
        => _store.ListWorkspaceBindings(workspaceId);

    public Task<IReadOnlyList<AgentWorkspaceBindingRecord>> ListBindingsAsync(
        string workspaceId,
        CancellationToken cancellationToken = default)
        => _store.ListWorkspaceBindingsAsync(workspaceId, cancellationToken);

    public AgentWorkspaceBindingRecord SavePrimaryExecutionBinding(
        string workspaceId,
        string contributionId,
        string displayRole = AgentWorkspaceBindingRoles.PrimaryExecutionTarget)
    {
        AgentWorkspaceBindingRecord binding;
        lock (GetExecutionContextSyncRoot(workspaceId))
        {
            var existing = _store.ListWorkspaceBindings(workspaceId)
                .FirstOrDefault(candidate => string.Equals(candidate.Role, displayRole, StringComparison.OrdinalIgnoreCase));
            var now = DateTimeOffset.UtcNow;
            binding = existing is null
                ? new AgentWorkspaceBindingRecord(
                    BuildPrimaryBindingId(workspaceId, displayRole),
                    workspaceId,
                    AgentWorkspaceBindingRoles.ExecutionTargetExtensionPoint,
                    contributionId,
                    displayRole,
                    IsEnabled: true,
                    SortOrder: 0,
                    now,
                    now)
                : existing with
                {
                    ContributionId = contributionId,
                    IsEnabled = true,
                    UpdatedAtUtc = now,
                };

            _store.SaveWorkspaceBinding(binding);
        }
        NotifyWorkspacesChanged();
        return binding;
    }

    private void NotifyWorkspacesChanged()
    {
        var handlers = WorkspacesChanged;
        if (handlers is null)
        {
            return;
        }

        foreach (Action handler in handlers.GetInvocationList())
        {
            try
            {
                handler();
            }
            catch (Exception exception) when (!AgentServiceExceptionPolicy.IsFatal(exception))
            {
                // Listeners cannot invalidate an already committed workspace mutation.
            }
        }
    }

    public static string BuildPrimaryBindingId(string workspaceId, string role = AgentWorkspaceBindingRoles.PrimaryExecutionTarget)
        => $"{workspaceId}:{role}";

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        // The in-process gateway is ready immediately; App gateways load and observe their dashboard here.
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    private void SaveWorkspacePathsCore(string workspaceId, IReadOnlyList<AgentWorkspacePathRecord> paths)
    {
        lock (GetExecutionContextSyncRoot(workspaceId))
        {
            _store.SaveWorkspacePaths(workspaceId, NormalizePathRecords(workspaceId, paths));
        }
    }

    private void SaveWorkspaceDocumentsCore(string workspaceId, IReadOnlyList<AgentWorkspaceDocumentRecord> documents)
    {
        lock (GetExecutionContextSyncRoot(workspaceId))
        {
            _store.SaveWorkspaceDocuments(workspaceId, NormalizeDocumentRecords(workspaceId, documents));
        }
    }

    private static IReadOnlyList<AgentWorkspacePathRecord> NormalizePathRecords(
        string workspaceId,
        IReadOnlyList<AgentWorkspacePathRecord> paths, bool fromApp = false)
    {
        var comparer = GetPathStringComparer();
        var now = DateTimeOffset.UtcNow;
        var normalized = new List<AgentWorkspacePathRecord>();
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path.HostPath))
            {
                if (fromApp) throw new AgentWorkspaceOperationException("Enter a folder on the Host.");
                continue;
            }

            var hostPath = GetFullWorkspacePath(path.HostPath, "path", fromApp);
            if (fromApp && !Directory.Exists(hostPath))
                throw new AgentWorkspaceOperationException("The workspace folder is unavailable on the Host.");
            if (normalized.Any(item => comparer.Equals(item.HostPath, hostPath)))
            {
                continue;
            }

            normalized.Add(path with
            {
                PathId = string.IsNullOrWhiteSpace(path.PathId) ? Guid.NewGuid().ToString("N") : path.PathId,
                WorkspaceId = workspaceId,
                HostPath = hostPath,
                SortOrder = normalized.Count,
                CreatedAtUtc = path.CreatedAtUtc == default ? now : path.CreatedAtUtc,
                UpdatedAtUtc = now,
            });
        }

        var defaultIndex = normalized.FindIndex(path => path.IsDefault);
        if (defaultIndex < 0 && normalized.Count > 0)
        {
            defaultIndex = 0;
        }

        for (var index = 0; index < normalized.Count; index++)
        {
            normalized[index] = normalized[index] with
            {
                IsDefault = index == defaultIndex,
                SortOrder = index,
            };
        }

        return normalized;
    }

    private static IReadOnlyList<AgentWorkspaceDocumentRecord> NormalizeDocumentRecords(
        string workspaceId,
        IReadOnlyList<AgentWorkspaceDocumentRecord> documents, bool fromApp = false)
    {
        var comparer = GetPathStringComparer();
        var now = DateTimeOffset.UtcNow;
        var normalized = new List<AgentWorkspaceDocumentRecord>();
        foreach (var document in documents)
        {
            if (string.IsNullOrWhiteSpace(document.FilePath))
            {
                if (fromApp) throw new AgentWorkspaceOperationException("Enter a document on the Host.");
                continue;
            }

            var filePath = GetFullWorkspacePath(document.FilePath, "document path", fromApp);
            if (fromApp && !File.Exists(filePath))
                throw new AgentWorkspaceOperationException("The workspace document is unavailable on the Host.");
            if (normalized.Any(item => comparer.Equals(item.FilePath, filePath)))
            {
                continue;
            }

            normalized.Add(document with
            {
                DocumentId = string.IsNullOrWhiteSpace(document.DocumentId) ? Guid.NewGuid().ToString("N") : document.DocumentId,
                WorkspaceId = workspaceId,
                FilePath = filePath,
                SortOrder = normalized.Count,
                CreatedAtUtc = document.CreatedAtUtc == default ? now : document.CreatedAtUtc,
                UpdatedAtUtc = now,
            });
        }

        return normalized;
    }

    private static string ExpandPath(string path, bool fromApp)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        if (path == "~")
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        return path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..])
            : fromApp ? path : Environment.ExpandEnvironmentVariables(path);
    }

    private static string GetFullWorkspacePath(string path, string description, bool fromApp)
    {
        try
        {
            var expanded = ExpandPath(path.Trim(), fromApp);
            if (fromApp && (!Path.IsPathFullyQualified(expanded)
                || (OperatingSystem.IsWindows() && Path.GetPathRoot(expanded)?.Length != 3)))
                throw new AgentWorkspaceOperationException($"Enter an absolute local {description} on the Host or use ~/.");
            return Path.GetFullPath(expanded);
        }
        catch (ArgumentException exception)
        {
            throw new AgentWorkspaceOperationException($"The workspace {description} is invalid.", exception);
        }
        catch (NotSupportedException exception)
        {
            throw new AgentWorkspaceOperationException($"The workspace {description} is invalid.", exception);
        }
        catch (PathTooLongException exception)
        {
            throw new AgentWorkspaceOperationException($"The workspace {description} is too long.", exception);
        }
    }

    private static StringComparer GetPathStringComparer()
        => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
}

internal sealed class AgentWorkspaceOperationException(
    string message,
    Exception? innerException = null) : InvalidOperationException(message, innerException);
