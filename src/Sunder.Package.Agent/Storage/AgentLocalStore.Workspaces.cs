using Microsoft.Data.Sqlite;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Services;

namespace Sunder.Package.Agent.Storage;

public sealed partial class AgentLocalStore
{
    // Microsoft.Data.Sqlite executes its async ADO.NET methods synchronously, so workspace reads
    // own this thread-pool boundary rather than blocking an RPC dispatch thread.
    internal Action<CancellationToken>? WorkspaceReadStarting { get; set; }

    public IReadOnlyList<AgentWorkspaceRecord> ListWorkspaces()
    {
        using var connection = CreateConnection();
        connection.Open();
        return ListWorkspaces(connection);
    }

    public AgentWorkspaceRecord? GetWorkspace(string workspaceId)
    {
        using var connection = CreateConnection();
        connection.Open();
        return GetWorkspace(connection, workspaceId);
    }

    public Task<IReadOnlyList<AgentWorkspaceRecord>> ListWorkspacesAsync(
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IReadOnlyList<AgentWorkspaceRecord>>(cancellationToken);
        }

        return Task.Run(
            () => ListWorkspacesCoreAsync(cancellationToken),
            CancellationToken.None);
    }

    public Task<AgentWorkspaceRecord?> GetWorkspaceAsync(
        string workspaceId,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<AgentWorkspaceRecord?>(cancellationToken);
        }

        return Task.Run(
            () => GetWorkspaceCoreAsync(workspaceId, cancellationToken),
            CancellationToken.None);
    }

    public void SaveWorkspace(AgentWorkspaceRecord workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace.WorkspaceId))
        {
            throw new InvalidOperationException("Workspace id cannot be empty.");
        }

        using var connection = CreateConnection();
        connection.Open();
        InsertOrReplaceWorkspace(connection, workspace);
    }

    internal Action<string>? WorkspaceAggregateStageCompleted { get; set; }

    internal (AgentWorkspaceRecord Workspace, AgentSessionRecord Session) CreateWorkspaceWithFirstSession(
        string displayName, string? selectedProfileId)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var created = CreateWorkspaceWithFirstSession(connection, transaction, displayName, selectedProfileId);
        transaction.Commit();
        return created;
    }

    private static (AgentWorkspaceRecord Workspace, AgentSessionRecord Session) CreateWorkspaceWithFirstSession(
        SqliteConnection connection, SqliteTransaction transaction, string displayName, string? selectedProfileId)
    {
        var now = DateTimeOffset.UtcNow;
        var workspace = new AgentWorkspaceRecord(Guid.NewGuid().ToString("N"), displayName, null, now, now);
        InsertOrReplaceWorkspace(connection, workspace, transaction);

        string? profileId = null;
        string? behaviorLoopId = null;
        if (selectedProfileId is not null)
        {
            using var lookup = connection.CreateCommand();
            lookup.Transaction = transaction;
            lookup.CommandText = "SELECT ProfileId, BehaviorLoopId FROM AgentProfiles WHERE ProfileId = $id AND IsInternal = 0;";
            lookup.Parameters.AddWithValue("$id", selectedProfileId);
            using var reader = lookup.ExecuteReader();
            if (reader.Read())
            {
                profileId = reader.GetString(0);
                behaviorLoopId = reader.IsDBNull(1) ? null : reader.GetString(1);
            }
        }

        var session = CreateSession(connection, transaction, AgentSessionTitleDefaults.CreateNextTitle([]),
            workspace.WorkspaceId, profileId: profileId, behaviorLoopId: behaviorLoopId);
        return (workspace, session);
    }

    public void SaveWorkspaceAggregate(
        AgentWorkspaceRecord workspace,
        IReadOnlyList<AgentWorkspacePathRecord> paths,
        IReadOnlyList<AgentWorkspaceDocumentRecord> documents,
        AgentWorkspaceBindingRecord? primaryExecutionBinding)
    {
        if (string.IsNullOrWhiteSpace(workspace.WorkspaceId))
        {
            throw new InvalidOperationException("Workspace id cannot be empty.");
        }

        using var connection = CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction(deferred: false);

        InsertOrReplaceWorkspace(connection, workspace, transaction);
        WorkspaceAggregateStageCompleted?.Invoke("workspace");

        ReplaceWorkspacePaths(connection, transaction, workspace.WorkspaceId, paths);
        WorkspaceAggregateStageCompleted?.Invoke("paths");

        ReplaceWorkspaceDocuments(connection, transaction, workspace.WorkspaceId, documents);
        WorkspaceAggregateStageCompleted?.Invoke("documents");

        DeletePrimaryExecutionBindings(connection, transaction, workspace.WorkspaceId);
        if (primaryExecutionBinding is not null)
        {
            InsertOrReplaceWorkspaceBinding(connection, primaryExecutionBinding, transaction);
        }
        WorkspaceAggregateStageCompleted?.Invoke("bindings");

        transaction.Commit();
    }

    public void DeleteWorkspace(string workspaceId)
        => _ = DeleteWorkspaceWithSessions(workspaceId);

    internal IReadOnlyList<Guid> DeleteWorkspaceWithSessions(string workspaceId)
        => DeleteWorkspaceWithSessions(workspaceId, []);

    internal IReadOnlyList<Guid> DeleteWorkspaceWithSessions(
        string workspaceId,
        IReadOnlyList<AgentSessionDataCleanerIdentity> activeCleaners)
    {
        var normalizedWorkspaceId = NormalizeWorkspaceId(workspaceId)
            ?? throw new InvalidOperationException("Workspace id cannot be empty.");
        using var connection = CreateConnection();
        connection.Open();
        EnableSecureDelete(connection);
        using var transaction = connection.BeginTransaction(deferred: false);

        string? workspaceCreatedAtUtc;
        using (var existsCommand = connection.CreateCommand())
        {
            existsCommand.Transaction = transaction;
            existsCommand.CommandText = "SELECT CreatedAtUtc FROM AgentWorkspaces WHERE WorkspaceId = $workspaceId LIMIT 1;";
            existsCommand.Parameters.AddWithValue("$workspaceId", normalizedWorkspaceId);
            workspaceCreatedAtUtc = existsCommand.ExecuteScalar() as string;
        }
        var deletedSessionIds = DeleteSessionTreesForWorkspace(connection, transaction, normalizedWorkspaceId);

        using (var deleteDocumentsCommand = connection.CreateCommand())
        {
            deleteDocumentsCommand.Transaction = transaction;
            deleteDocumentsCommand.CommandText = "DELETE FROM AgentWorkspaceDocuments WHERE WorkspaceId = $workspaceId;";
            deleteDocumentsCommand.Parameters.AddWithValue("$workspaceId", normalizedWorkspaceId);
            deleteDocumentsCommand.ExecuteNonQuery();
        }

        using (var deletePathsCommand = connection.CreateCommand())
        {
            deletePathsCommand.Transaction = transaction;
            deletePathsCommand.CommandText = "DELETE FROM AgentWorkspacePaths WHERE WorkspaceId = $workspaceId;";
            deletePathsCommand.Parameters.AddWithValue("$workspaceId", normalizedWorkspaceId);
            deletePathsCommand.ExecuteNonQuery();
        }

        using (var deleteBindingsCommand = connection.CreateCommand())
        {
            deleteBindingsCommand.Transaction = transaction;
            deleteBindingsCommand.CommandText = "DELETE FROM AgentWorkspaceBindings WHERE WorkspaceId = $workspaceId;";
            deleteBindingsCommand.Parameters.AddWithValue("$workspaceId", normalizedWorkspaceId);
            deleteBindingsCommand.ExecuteNonQuery();
        }

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM AgentWorkspaces WHERE WorkspaceId = $workspaceId;";
            command.Parameters.AddWithValue("$workspaceId", normalizedWorkspaceId);
            command.ExecuteNonQuery();
        }

        if (workspaceCreatedAtUtc is not null)
        {
            EnqueueWorkspaceDeletedLifecycleEvent(
                connection,
                transaction,
                normalizedWorkspaceId,
                ComputeLowerHash(
                    $"agent-workspace-incarnation-v1\n{normalizedWorkspaceId}\n{workspaceCreatedAtUtc}"),
                deletedSessionIds);
        }
        EnqueueSessionCleanupJobs(
            connection,
            transaction,
            deletedSessionIds,
            activeCleaners,
            DateTimeOffset.UtcNow);

        transaction.Commit();
        if (workspaceCreatedAtUtc is not null || deletedSessionIds.Count > 0)
        {
            ScheduleWriteAheadLogCheckpoint();
        }
        if (deletedSessionIds.Count > 0)
        {
            SignalSessionCleanupJobsChanged();
        }
        return deletedSessionIds;
    }

    public IReadOnlyList<AgentWorkspacePathRecord> ListWorkspacePaths(string workspaceId)
    {
        using var connection = CreateConnection();
        connection.Open();
        return ListWorkspacePaths(connection, workspaceId);
    }

    public void SaveWorkspacePaths(string workspaceId, IReadOnlyList<AgentWorkspacePathRecord> paths)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction();

        ReplaceWorkspacePaths(connection, transaction, workspaceId, paths);

        transaction.Commit();
    }

    public IReadOnlyList<AgentWorkspaceDocumentRecord> ListWorkspaceDocuments(string workspaceId)
    {
        using var connection = CreateConnection();
        connection.Open();
        return ListWorkspaceDocuments(connection, workspaceId);
    }

    public void SaveWorkspaceDocuments(string workspaceId, IReadOnlyList<AgentWorkspaceDocumentRecord> documents)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction();

        ReplaceWorkspaceDocuments(connection, transaction, workspaceId, documents);

        transaction.Commit();
    }

    public IReadOnlyList<AgentWorkspaceBindingRecord> ListWorkspaceBindings(string workspaceId)
    {
        using var connection = CreateConnection();
        connection.Open();
        return ListWorkspaceBindings(connection, workspaceId);
    }

    public Task<IReadOnlyList<AgentWorkspaceBindingRecord>> ListWorkspaceBindingsAsync(
        string workspaceId,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IReadOnlyList<AgentWorkspaceBindingRecord>>(cancellationToken);
        }

        return Task.Run(
            () => ListWorkspaceBindingsCoreAsync(workspaceId, cancellationToken),
            CancellationToken.None);
    }

    public AgentWorkspaceBindingRecord? GetWorkspaceBinding(string bindingId)
    {
        using var connection = CreateConnection();
        connection.Open();
        return GetWorkspaceBinding(connection, bindingId);
    }

    public void SaveWorkspaceBinding(AgentWorkspaceBindingRecord binding)
    {
        using var connection = CreateConnection();
        connection.Open();
        InsertOrReplaceWorkspaceBinding(connection, binding);
    }

    public void DeleteWorkspaceBinding(string bindingId)
    {
        using var connection = CreateConnection();
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM AgentWorkspaceBindings WHERE BindingId = $bindingId;";
        command.Parameters.AddWithValue("$bindingId", bindingId);
        command.ExecuteNonQuery();
    }

    private static IReadOnlyList<AgentWorkspaceRecord> ListWorkspaces(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT WorkspaceId, DisplayName, Description, CreatedAtUtc, UpdatedAtUtc FROM AgentWorkspaces ORDER BY DisplayName, UpdatedAtUtc DESC;";

        var items = new List<AgentWorkspaceRecord>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                items.Add(ReadWorkspace(reader));
            }
        }

        return items.Select(workspace => HydrateWorkspace(connection, workspace)).ToArray();
    }

    private async Task<IReadOnlyList<AgentWorkspaceRecord>> ListWorkspacesCoreAsync(
        CancellationToken cancellationToken)
    {
        WorkspaceReadStarting?.Invoke(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT WorkspaceId, DisplayName, Description, CreatedAtUtc, UpdatedAtUtc FROM AgentWorkspaces ORDER BY DisplayName, UpdatedAtUtc DESC;";
        var items = new List<AgentWorkspaceRecord>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                items.Add(ReadWorkspace(reader));
            }
        }

        var hydrated = new List<AgentWorkspaceRecord>(items.Count);
        foreach (var workspace in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            hydrated.Add(await HydrateWorkspaceAsync(connection, workspace, cancellationToken).ConfigureAwait(false));
        }
        return hydrated;
    }

    private static AgentWorkspaceRecord? GetWorkspace(SqliteConnection connection, string workspaceId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT WorkspaceId, DisplayName, Description, CreatedAtUtc, UpdatedAtUtc FROM AgentWorkspaces WHERE WorkspaceId = $workspaceId;";
        command.Parameters.AddWithValue("$workspaceId", workspaceId);

        AgentWorkspaceRecord? workspace = null;
        using (var reader = command.ExecuteReader())
        {
            if (reader.Read())
            {
                workspace = ReadWorkspace(reader);
            }
        }

        return workspace is null ? null : HydrateWorkspace(connection, workspace);
    }

    private async Task<AgentWorkspaceRecord?> GetWorkspaceCoreAsync(
        string workspaceId,
        CancellationToken cancellationToken)
    {
        WorkspaceReadStarting?.Invoke(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT WorkspaceId, DisplayName, Description, CreatedAtUtc, UpdatedAtUtc FROM AgentWorkspaces WHERE WorkspaceId = $workspaceId;";
        command.Parameters.AddWithValue("$workspaceId", workspaceId);

        AgentWorkspaceRecord? workspace = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                workspace = ReadWorkspace(reader);
            }
        }

        return workspace is null
            ? null
            : await HydrateWorkspaceAsync(connection, workspace, cancellationToken).ConfigureAwait(false);
    }

    private static AgentWorkspaceRecord HydrateWorkspace(SqliteConnection connection, AgentWorkspaceRecord workspace)
        => workspace with
        {
            Paths = ListWorkspacePaths(connection, workspace.WorkspaceId),
            Documents = ListWorkspaceDocuments(connection, workspace.WorkspaceId),
        };

    private static async Task<AgentWorkspaceRecord> HydrateWorkspaceAsync(
        SqliteConnection connection,
        AgentWorkspaceRecord workspace,
        CancellationToken cancellationToken)
        => workspace with
        {
            Paths = await ListWorkspacePathsAsync(connection, workspace.WorkspaceId, cancellationToken)
                .ConfigureAwait(false),
            Documents = await ListWorkspaceDocumentsAsync(connection, workspace.WorkspaceId, cancellationToken)
                .ConfigureAwait(false),
        };

    private static AgentWorkspaceRecord ReadWorkspace(SqliteDataReader reader)
        => new(
            reader.GetString(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            DateTimeOffset.Parse(reader.GetString(3)),
            DateTimeOffset.Parse(reader.GetString(4)));

    private static void InsertOrReplaceWorkspace(SqliteConnection connection, AgentWorkspaceRecord workspace, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO AgentWorkspaces (WorkspaceId, DisplayName, Description, CreatedAtUtc, UpdatedAtUtc)
            VALUES ($workspaceId, $displayName, $description, $createdAtUtc, $updatedAtUtc)
            ON CONFLICT(WorkspaceId) DO UPDATE SET
                DisplayName = excluded.DisplayName,
                Description = excluded.Description,
                UpdatedAtUtc = excluded.UpdatedAtUtc;
            """;
        command.Parameters.AddWithValue("$workspaceId", workspace.WorkspaceId);
        command.Parameters.AddWithValue("$displayName", workspace.DisplayName);
        command.Parameters.AddWithValue("$description", (object?)workspace.Description ?? DBNull.Value);
        command.Parameters.AddWithValue("$createdAtUtc", workspace.CreatedAtUtc.ToString("O"));
        command.Parameters.AddWithValue("$updatedAtUtc", workspace.UpdatedAtUtc.ToString("O"));
        command.ExecuteNonQuery();
    }

    private static void EnsureUnassignedSessionsWorkspace(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        var now = DateTimeOffset.UtcNow;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR IGNORE INTO AgentWorkspaces (WorkspaceId, DisplayName, Description, CreatedAtUtc, UpdatedAtUtc) VALUES ($workspaceId, $displayName, NULL, $createdAtUtc, $updatedAtUtc);";
        command.Parameters.AddWithValue("$workspaceId", UnassignedSessionsWorkspaceId);
        command.Parameters.AddWithValue("$displayName", UnassignedSessionsWorkspaceDisplayName);
        command.Parameters.AddWithValue("$createdAtUtc", now.ToString("O"));
        command.Parameters.AddWithValue("$updatedAtUtc", now.ToString("O"));
        command.ExecuteNonQuery();
    }

    private static IReadOnlyList<AgentWorkspacePathRecord> ListWorkspacePaths(
        SqliteConnection connection,
        string workspaceId,
        SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT PathId, WorkspaceId, HostPath, IsDefault, SortOrder, CreatedAtUtc, UpdatedAtUtc FROM AgentWorkspacePaths WHERE WorkspaceId = $workspaceId ORDER BY SortOrder, HostPath;";
        command.Parameters.AddWithValue("$workspaceId", workspaceId);

        using var reader = command.ExecuteReader();
        var paths = new List<AgentWorkspacePathRecord>();
        while (reader.Read())
        {
            paths.Add(new AgentWorkspacePathRecord(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt64(3) != 0,
                reader.GetInt32(4),
                DateTimeOffset.Parse(reader.GetString(5)),
                DateTimeOffset.Parse(reader.GetString(6))));
        }

        return paths;
    }

    private static async Task<IReadOnlyList<AgentWorkspacePathRecord>> ListWorkspacePathsAsync(
        SqliteConnection connection,
        string workspaceId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT PathId, WorkspaceId, HostPath, IsDefault, SortOrder, CreatedAtUtc, UpdatedAtUtc FROM AgentWorkspacePaths WHERE WorkspaceId = $workspaceId ORDER BY SortOrder, HostPath;";
        command.Parameters.AddWithValue("$workspaceId", workspaceId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var paths = new List<AgentWorkspacePathRecord>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            paths.Add(new AgentWorkspacePathRecord(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt64(3) != 0,
                reader.GetInt32(4),
                DateTimeOffset.Parse(reader.GetString(5)),
                DateTimeOffset.Parse(reader.GetString(6))));
        }

        return paths;
    }

    private static void InsertWorkspacePath(
        SqliteConnection connection,
        AgentWorkspacePathRecord path,
        SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO AgentWorkspacePaths (PathId, WorkspaceId, HostPath, IsDefault, SortOrder, CreatedAtUtc, UpdatedAtUtc)
            VALUES ($pathId, $workspaceId, $hostPath, $isDefault, $sortOrder, $createdAtUtc, $updatedAtUtc);
            """;
        command.Parameters.AddWithValue("$pathId", path.PathId);
        command.Parameters.AddWithValue("$workspaceId", path.WorkspaceId);
        command.Parameters.AddWithValue("$hostPath", path.HostPath);
        command.Parameters.AddWithValue("$isDefault", path.IsDefault ? 1 : 0);
        command.Parameters.AddWithValue("$sortOrder", path.SortOrder);
        command.Parameters.AddWithValue("$createdAtUtc", path.CreatedAtUtc.ToString("O"));
        command.Parameters.AddWithValue("$updatedAtUtc", path.UpdatedAtUtc.ToString("O"));
        command.ExecuteNonQuery();
    }

    private static void ReplaceWorkspacePaths(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string workspaceId,
        IReadOnlyList<AgentWorkspacePathRecord> paths)
    {
        using (var deleteCommand = connection.CreateCommand())
        {
            deleteCommand.Transaction = transaction;
            deleteCommand.CommandText = "DELETE FROM AgentWorkspacePaths WHERE WorkspaceId = $workspaceId;";
            deleteCommand.Parameters.AddWithValue("$workspaceId", workspaceId);
            deleteCommand.ExecuteNonQuery();
        }
        foreach (var path in paths)
        {
            InsertWorkspacePath(connection, path, transaction);
        }
    }

    private static IReadOnlyList<AgentWorkspaceDocumentRecord> ListWorkspaceDocuments(
        SqliteConnection connection,
        string workspaceId,
        SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT DocumentId, WorkspaceId, FilePath, SortOrder, CreatedAtUtc, UpdatedAtUtc FROM AgentWorkspaceDocuments WHERE WorkspaceId = $workspaceId ORDER BY SortOrder, FilePath;";
        command.Parameters.AddWithValue("$workspaceId", workspaceId);

        using var reader = command.ExecuteReader();
        var documents = new List<AgentWorkspaceDocumentRecord>();
        while (reader.Read())
        {
            documents.Add(new AgentWorkspaceDocumentRecord(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt32(3),
                DateTimeOffset.Parse(reader.GetString(4)),
                DateTimeOffset.Parse(reader.GetString(5))));
        }

        return documents;
    }

    private static async Task<IReadOnlyList<AgentWorkspaceDocumentRecord>> ListWorkspaceDocumentsAsync(
        SqliteConnection connection,
        string workspaceId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT DocumentId, WorkspaceId, FilePath, SortOrder, CreatedAtUtc, UpdatedAtUtc FROM AgentWorkspaceDocuments WHERE WorkspaceId = $workspaceId ORDER BY SortOrder, FilePath;";
        command.Parameters.AddWithValue("$workspaceId", workspaceId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var documents = new List<AgentWorkspaceDocumentRecord>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            documents.Add(new AgentWorkspaceDocumentRecord(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt32(3),
                DateTimeOffset.Parse(reader.GetString(4)),
                DateTimeOffset.Parse(reader.GetString(5))));
        }

        return documents;
    }

    private static void InsertWorkspaceDocument(
        SqliteConnection connection,
        AgentWorkspaceDocumentRecord document,
        SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO AgentWorkspaceDocuments (DocumentId, WorkspaceId, FilePath, SortOrder, CreatedAtUtc, UpdatedAtUtc)
            VALUES ($documentId, $workspaceId, $filePath, $sortOrder, $createdAtUtc, $updatedAtUtc);
            """;
        command.Parameters.AddWithValue("$documentId", document.DocumentId);
        command.Parameters.AddWithValue("$workspaceId", document.WorkspaceId);
        command.Parameters.AddWithValue("$filePath", document.FilePath);
        command.Parameters.AddWithValue("$sortOrder", document.SortOrder);
        command.Parameters.AddWithValue("$createdAtUtc", document.CreatedAtUtc.ToString("O"));
        command.Parameters.AddWithValue("$updatedAtUtc", document.UpdatedAtUtc.ToString("O"));
        command.ExecuteNonQuery();
    }

    private static void ReplaceWorkspaceDocuments(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string workspaceId,
        IReadOnlyList<AgentWorkspaceDocumentRecord> documents)
    {
        using (var deleteCommand = connection.CreateCommand())
        {
            deleteCommand.Transaction = transaction;
            deleteCommand.CommandText = "DELETE FROM AgentWorkspaceDocuments WHERE WorkspaceId = $workspaceId;";
            deleteCommand.Parameters.AddWithValue("$workspaceId", workspaceId);
            deleteCommand.ExecuteNonQuery();
        }
        foreach (var document in documents)
        {
            InsertWorkspaceDocument(connection, document, transaction);
        }
    }

    private static IReadOnlyList<AgentWorkspaceBindingRecord> ListWorkspaceBindings(
        SqliteConnection connection,
        string workspaceId,
        SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT BindingId, WorkspaceId, ExtensionPointId, ContributionId, Role, IsEnabled, SortOrder, CreatedAtUtc, UpdatedAtUtc FROM AgentWorkspaceBindings WHERE WorkspaceId = $workspaceId ORDER BY SortOrder, ContributionId;";
        command.Parameters.AddWithValue("$workspaceId", workspaceId);

        using var reader = command.ExecuteReader();
        var bindings = new List<AgentWorkspaceBindingRecord>();
        while (reader.Read())
        {
            bindings.Add(ReadWorkspaceBinding(reader));
        }

        return bindings;
    }

    private async Task<IReadOnlyList<AgentWorkspaceBindingRecord>> ListWorkspaceBindingsCoreAsync(
        string workspaceId,
        CancellationToken cancellationToken)
    {
        WorkspaceReadStarting?.Invoke(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT BindingId, WorkspaceId, ExtensionPointId, ContributionId, Role, IsEnabled, SortOrder, CreatedAtUtc, UpdatedAtUtc FROM AgentWorkspaceBindings WHERE WorkspaceId = $workspaceId ORDER BY SortOrder, ContributionId;";
        command.Parameters.AddWithValue("$workspaceId", workspaceId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var bindings = new List<AgentWorkspaceBindingRecord>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            bindings.Add(ReadWorkspaceBinding(reader));
        }
        return bindings;
    }

    private static AgentWorkspaceBindingRecord? GetWorkspaceBinding(SqliteConnection connection, string bindingId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT BindingId, WorkspaceId, ExtensionPointId, ContributionId, Role, IsEnabled, SortOrder, CreatedAtUtc, UpdatedAtUtc FROM AgentWorkspaceBindings WHERE BindingId = $bindingId;";
        command.Parameters.AddWithValue("$bindingId", bindingId);

        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadWorkspaceBinding(reader) : null;
    }

    private static AgentWorkspaceBindingRecord ReadWorkspaceBinding(SqliteDataReader reader)
        => new(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetInt64(5) != 0,
            reader.GetInt32(6),
            DateTimeOffset.Parse(reader.GetString(7)),
            DateTimeOffset.Parse(reader.GetString(8)));

    private static void InsertOrReplaceWorkspaceBinding(
        SqliteConnection connection,
        AgentWorkspaceBindingRecord binding,
        SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO AgentWorkspaceBindings (BindingId, WorkspaceId, ExtensionPointId, ContributionId, Role, IsEnabled, SortOrder, CreatedAtUtc, UpdatedAtUtc)
            VALUES ($bindingId, $workspaceId, $extensionPointId, $contributionId, $role, $isEnabled, $sortOrder, $createdAtUtc, $updatedAtUtc)
            ON CONFLICT(BindingId) DO UPDATE SET
                WorkspaceId = excluded.WorkspaceId,
                ExtensionPointId = excluded.ExtensionPointId,
                ContributionId = excluded.ContributionId,
                Role = excluded.Role,
                IsEnabled = excluded.IsEnabled,
                SortOrder = excluded.SortOrder,
                UpdatedAtUtc = excluded.UpdatedAtUtc;
            """;
        command.Parameters.AddWithValue("$bindingId", binding.BindingId);
        command.Parameters.AddWithValue("$workspaceId", binding.WorkspaceId);
        command.Parameters.AddWithValue("$extensionPointId", binding.ExtensionPointId);
        command.Parameters.AddWithValue("$contributionId", binding.ContributionId);
        command.Parameters.AddWithValue("$role", binding.Role);
        command.Parameters.AddWithValue("$isEnabled", binding.IsEnabled ? 1 : 0);
        command.Parameters.AddWithValue("$sortOrder", binding.SortOrder);
        command.Parameters.AddWithValue("$createdAtUtc", binding.CreatedAtUtc.ToString("O"));
        command.Parameters.AddWithValue("$updatedAtUtc", binding.UpdatedAtUtc.ToString("O"));
        command.ExecuteNonQuery();
    }

    private static void DeletePrimaryExecutionBindings(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string workspaceId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM AgentWorkspaceBindings WHERE WorkspaceId = $workspaceId AND Role = $role COLLATE NOCASE;";
        command.Parameters.AddWithValue("$workspaceId", workspaceId);
        command.Parameters.AddWithValue("$role", Services.AgentWorkspaceBindingRoles.PrimaryExecutionTarget);
        command.ExecuteNonQuery();
    }
}
