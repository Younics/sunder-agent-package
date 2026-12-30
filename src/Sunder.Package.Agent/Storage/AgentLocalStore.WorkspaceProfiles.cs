using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Sunder.Package.Agent.Contracts;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Shared.Storage;
using static Sunder.Package.Agent.Shared.Storage.WorkspaceAgentDirectory;

namespace Sunder.Package.Agent.Storage;

public sealed partial class AgentLocalStore
{
    private readonly object _workspaceAgentWrites = new();

    private string RevisionDirectory => Path.Combine(Path.GetDirectoryName(DatabasePath)!, "workspace-agents");
    private string RevisionPath(string id) => Path.Combine(RevisionDirectory, Digest(Encoding.UTF8.GetBytes(id)));
    private static string Prefix(AgentWorkspacePathRecord path) =>
        WorkspaceAgentDirectory.Prefix(path.WorkspaceId, path.PathId, path.HostPath);

    private static AgentWorkspacePathRecord? AgentRoot(AgentWorkspaceRecord? workspace)
        => workspace is null ? null : AgentRoot(workspace.Paths);

    private static AgentWorkspacePathRecord? AgentRoot(IReadOnlyList<AgentWorkspacePathRecord> paths)
        => paths.OrderByDescending(p => p.IsDefault).ThenBy(p => p.SortOrder).FirstOrDefault()
            is { } path && !path.WorkspaceId.Contains(':') && Path.IsPathFullyQualified(path.HostPath) ? path : null;

    private static bool FileError(Exception e) => e is JsonException or IOException or InvalidDataException
        or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    internal bool WorkspaceProfilesMatch(AgentChatSnapshotProjection snapshot, CancellationToken token)
    {
        if (snapshot.SelectedWorkspace is not { } workspace) return true;
        var cached = snapshot.Profiles.Where(p => WorkspaceProfileId.IsScoped(p.ProfileId));
        // Snapshot paths can be truncated to fit the transport budget. Always
        // resolve the actual configured root before opening any checkout.
        var source = workspace with { Paths = ListWorkspacePaths(workspace.WorkspaceId) };
        var current = WorkspaceProfiles(source, false, token).Profiles;
        return current.Select(p => (p.ProfileId, p.UpdatedAtUtc))
            .SequenceEqual(cached.Select(p => (p.ProfileId, p.UpdatedAtUtc)));
    }

    internal WorkspaceProfileList WorkspaceProfiles(AgentWorkspaceRecord? workspace, bool editor, CancellationToken token)
    {
        if (AgentRoot(workspace) is not { } root) return new(false, []);
        WorkspaceProfileList list;
        lock (_workspaceAgentWrites)
        {
            list = ReadWorkspaceProfiles(root, token);
            token.ThrowIfCancellationRequested();
            RetireMissingWorkspaceAccess(root.WorkspaceId, list.Profiles);
        }
        if (!editor) return list;

        // Fit the owner response only after reconciling every file. An omitted
        // row due to JSON escaping does not mean the file was removed.
        var available = AgentRuntimePayloadLimits.GetResponsePayloadBytes(AgentRuntimePayloadLimits.StandardFallbackProfile) - 1024;
        for (var index = 0; index < list.Profiles.Count; index++)
        {
            available -= AgentRuntimePayloadLimits.GetSerializedByteCount(list.Profiles[index]) + 1;
            if (available < 0)
                return new(false, list.Profiles.Take(index).ToArray(),
                    "The workspace agent list is too large. Reduce the size or number of files.");
        }
        return list;
    }

    private WorkspaceProfileList ReadWorkspaceProfiles(AgentWorkspacePathRecord root, CancellationToken token)
    {
        var rows = new List<AgentProfileRecord>();
        string? warning = null;
        try
        {
            token.ThrowIfCancellationRequested();
            using var directory = new WorkspaceAgentDirectory(root.HostPath, false);
            var names = directory.Names().ToArray();
            if (names.Length > 256) return new(false, [], "Too many entries in .sunder/agents (maximum 256).");
            var files = names.Where(name => name.EndsWith(".json", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
            if (files.Length > 32) return new(false, [], "Too many workspace agents (maximum 32).");
            foreach (var name in files)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (!ValidSlug(name[..^5])) throw new InvalidDataException();
                    var id = Prefix(root) + name[..^5];
                    rows.Add(ReadAgent(directory, name, id));
                }
                catch (Exception error) when (FileError(error))
                {
                    warning = "Some workspace agents could not be read. Check .sunder/agents for invalid JSON, names, links or oversized files.";
                }
            }
            return new(files.Length < 32 && names.Length < 256, rows.OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray(), warning);
        }
        catch (FileNotFoundException) { return new(true, []); }
        catch (Exception error) when (FileError(error))
        {
            return new(false, [], "Could not open .sunder/agents safely.");
        }
    }

    // A durable admission can outlive the originating Subagents RPC. Keep its
    // immutable history, but require the original source bytes at execution.
    internal bool CurrentWorkspaceChild(string id, SqliteTransaction? transaction = null)
    {
        try
        {
            var parts = id.Split(':');
            if (parts.Length != 4 || parts[3].Length != 81 || parts[3][64] != '-') return false;
            var (root, _, name) = Locate(id["subagent-".Length..id.LastIndexOf(':')], transaction);
            using var directory = new WorkspaceAgentDirectory(root.HostPath, false, subagents: true);
            directory.CheckEntry(name);
            return Digest(directory.Read(name)) == parts[3][..64];
        }
        catch (Exception error) when (FileError(error)) { return false; }
    }

    private static WorkspaceAgentFile ParseAgent(byte[] bytes)
    {
        var file = JsonSerializer.Deserialize<WorkspaceAgentFile>(bytes, WorkspaceAgentFile.Options);
        if (file is null || string.IsNullOrWhiteSpace(file.DisplayName) || file.DisplayName.Length > 128
            || file.DisplayName.Any(char.IsControl) || file.Capabilities is { Length: > 128 }
            || file.Capabilities?.Any(c => c is null || string.IsNullOrWhiteSpace(c.Kind) || string.IsNullOrWhiteSpace(c.CapabilityId)
                || WorkspaceAgentFile.IsLocalSubagent(c) && !ValidSlug(c.CapabilityId[WorkspaceAgentFile.Local.Length..])) == true)
            throw new InvalidDataException();
        foreach (var json in new[] { file.ChatModelSettingsJson, file.BehaviorLoopSettingsJson })
            if (json is not null && JsonSerializer.Deserialize<JsonElement>(json, WorkspaceAgentFile.Options).ValueKind != JsonValueKind.Object)
                throw new InvalidDataException();
        return file;
    }

    private AgentProfileRecord ReadAgent(WorkspaceAgentDirectory directory, string name, string id)
    {
        var bytes = directory.Read(name);
        var file = ParseAgent(bytes);
        return ProjectAgent(file, id, ObserveRevision(id, Digest(bytes)));
    }

    private static AgentProfileRecord ProjectAgent(WorkspaceAgentFile file, string id, DateTimeOffset time)
        => new(id, file.DisplayName, file.Description, file.Instructions, file.ChatProviderId, file.ChatModelId,
            file.EmbeddingProviderId, file.EmbeddingModelId, time, time,
            AgentProfileService.BuildModelBindings(id, file.ChatProviderId, file.ChatModelId, file.ChatModelSettingsJson,
                file.EmbeddingProviderId, file.EmbeddingModelId, null, time), file.ResolveCapabilities(id),
            file.BehaviorLoopId, file.BehaviorLoopSourceId, file.BehaviorLoopSettingsJson);

    // The local revision tracks bytes, including edits that preserve the checkout's
    // modification time. A revision never confers permission to submit messages.
    private static (string? Digest, long Ticks) ReadRevision(string path)
    {
        if (!File.Exists(path)) return default;
        var value = File.ReadAllText(path);
        if (value.Length == 64) return (value, File.GetLastWriteTimeUtc(path).Ticks);
        return value.Length > 65 && value[64] == ':' && long.TryParse(value.AsSpan(65), out var ticks)
            && ticks > 0 && ticks < DateTime.MaxValue.Ticks ? (value[..64], ticks) : default;
    }

    private DateTimeOffset ObserveRevision(string id, string hash)
    {
        var path = RevisionPath(id);
        var previous = ReadRevision(path);
        if (previous.Digest == hash) return new(previous.Ticks, TimeSpan.Zero);
        var ticks = Math.Max(DateTimeOffset.UtcNow.UtcTicks, previous.Ticks + 1);
        Directory.CreateDirectory(RevisionDirectory);
        ResetWorkspaceAccess(id, path);
        File.WriteAllText(path, FormattableString.Invariant($"{hash}:{ticks}"));
        return new(ticks, TimeSpan.Zero);
    }

    private (AgentWorkspacePathRecord Root, string Id, string Name) Locate(string id, SqliteTransaction? transaction = null)
    {
        var parts = id.Split(':');
        if (parts.Length is 3 or 4 && AgentRoot(transaction is null ? ListWorkspacePaths(parts[1])
                : ListWorkspacePaths(transaction.Connection!, parts[1], transaction)) is { } root)
        {
            var slug = parts[2][(parts[2].LastIndexOf('/') + 1)..];
            var canonical = Prefix(root) + slug;
            if (ValidSlug(slug) && (id == canonical || id.StartsWith(canonical + ":", StringComparison.Ordinal)))
                return (root, canonical, slug + ".json");
        }
        throw new InvalidDataException();
    }

    internal AgentProfileRecord? GetWorkspaceProfile(string id)
    {
        lock (_workspaceAgentWrites)
        try
        {
            var (root, canonical, name) = Locate(id);
            if (id != canonical) return null;
            try
            {
                using var directory = new WorkspaceAgentDirectory(root.HostPath, false);
                directory.CheckEntry(name);
                return ReadAgent(directory, name, canonical);
            }
            catch (Exception error) when (FileError(error))
            {
                var stamp = RevisionPath(canonical);
                if (File.Exists(stamp)) ResetWorkspaceAccess(canonical, stamp);
                return null;
            }
        }
        catch (Exception error) when (FileError(error)) { return null; }
    }

    // The inbox already holds the database writer. Verify the last observed
    // bytes without taking the editor lock or advancing a grant to new content.
    private bool CurrentWorkspaceProfile(string id, SqliteTransaction transaction)
    {
        try
        {
            var (root, canonical, name) = Locate(id, transaction);
            if (canonical != id) return false;
            using var directory = new WorkspaceAgentDirectory(root.HostPath, false);
            directory.CheckEntry(name);
            return Digest(directory.Read(name)) == ReadRevision(RevisionPath(id)).Digest;
        }
        catch (Exception error) when (FileError(error)) { return false; }
    }

    internal AgentProfileRecord ReadLegacyWorkspaceDraft(string id)
    {
        var canonical = WorkspaceProfileId.Canonical(id);
        if (GetWorkspaceProfile(canonical) is { } profile && id == $"{canonical}:{ReadRevision(RevisionPath(canonical)).Digest}")
            return profile;
        throw new AgentProfileOperationException("This file changed. Refresh Agents to load the latest version.");
    }

    internal string NewWorkspaceProfileId(string workspaceId)
    {
        var workspace = GetWorkspace(workspaceId);
        if (AgentRoot(workspace) is not { } root || !WorkspaceProfiles(workspace, true, default).CanCreate)
            throw new AgentProfileOperationException("Choose a workspace with a writable default folder and fewer than 32 agents.");
        return Prefix(root) + Guid.NewGuid().ToString("N");
    }

    internal AgentProfileRecord? WriteWorkspaceProfile(string id, AgentProfileRecord? profile, bool create = false)
    {
        lock (_workspaceAgentWrites)
        try
        {
            var (root, canonical, name) = Locate(id);
            using var directory = new WorkspaceAgentDirectory(root.HostPath, create);
            directory.CheckEntry(name, create);
            var original = create ? null : directory.Read(name);
            var stamp = RevisionPath(canonical);
            var previous = ReadRevision(stamp);
            if (original is null ? id != canonical : previous.Digest != Digest(original)
                || id != FormattableString.Invariant($"{canonical}:{previous.Ticks}"))
                throw new AgentProfileOperationException("This file changed. Refresh Agents to load the latest version.");
            if (profile is null)
            {
                directory.Delete(name);
                ResetWorkspaceAccess(canonical, stamp);
                return null;
            }
            var scope = Prefix(root);
            var capabilities = NormalizeSelectableAssignments(profile).Select(a =>
                WorkspaceAgentFile.IsLocalSubagent(a) && a.CapabilityId.StartsWith(scope, StringComparison.Ordinal)
                    ? a with { CapabilityId = WorkspaceAgentFile.Local + a.CapabilityId[scope.Length..] } : a).ToArray();
            var file = new WorkspaceAgentFile(profile.DisplayName, profile.Description, profile.Instructions, profile.ChatProviderId,
                profile.ChatModelId, profile.ModelBindings?.FirstOrDefault(b => b.CapabilityKind == AgentModelCapabilityKinds.Chat)?.SettingsJson,
                profile.EmbeddingProviderId, profile.EmbeddingModelId, capabilities,
                profile.BehaviorLoopId, profile.BehaviorLoopSourceId, profile.BehaviorLoopSettingsJson);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(file, WorkspaceAgentFile.Options);
            if (bytes.Length > 65536 || string.IsNullOrWhiteSpace(file.DisplayName) || file.DisplayName.Length > 128
                || file.DisplayName.Any(char.IsControl) || file.Capabilities is { Length: > 128 })
                throw new AgentProfileOperationException("Workspace agents require a name of up to 128 characters and a file of up to 64 KiB.");
            ParseAgent(bytes);
            var hash = Digest(bytes);
            directory.Write(name, bytes, create, original);
            return ProjectAgent(file, canonical, ObserveRevision(canonical, hash));
        }
        catch (Exception error) when (FileError(error))
        {
            throw new AgentProfileOperationException("Cannot update this workspace agent. Check the folder and refresh Agents.");
        }
    }

    // A deleted or invalid file never reaches ObserveRevision. A later checkout
    // of identical bytes must not revive package grants or pending approvals.
    private void RetireMissingWorkspaceAccess(string workspaceId, IReadOnlyList<AgentProfileRecord> current)
    {
        if (!Directory.Exists(RevisionDirectory)) return;
        using var connection = CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ProfileId FROM AgentSessionInputGrants WHERE WorkspaceId = $workspace
            UNION
            SELECT ProfileId FROM AgentPendingPermissionRequests WHERE WorkspaceId = $workspace
              AND ProfileId IS NOT NULL AND Status IN ('Pending', 'Claimed')
              AND ExecutionFingerprint <> '' AND CallId <> '';
            """;
        command.Parameters.AddWithValue("$workspace", workspaceId);
        var missing = new List<string>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var id = reader.GetString(0);
                if (WorkspaceProfileId.IsScoped(id) && current.All(p => p.ProfileId != id)) missing.Add(id);
            }
        }
        foreach (var id in missing)
        {
            var stamp = RevisionPath(id);
            if (File.Exists(stamp)) ResetWorkspaceAccess(id, stamp);
        }
    }

    // Invalidate the old revision under the database writer before publishing
    // a new revision. No grant or queued package request can carry over.
    private void ResetWorkspaceAccess(string id, string stamp)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        EnsureRuntimeGenerationCurrent(connection, transaction);
        RevokeWorkspaceGrants(transaction, id);
        File.Delete(stamp);
        transaction.Commit();
    }
}
