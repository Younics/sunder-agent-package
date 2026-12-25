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

    private string ApprovalDirectory => Path.Combine(Path.GetDirectoryName(DatabasePath)!, "workspace-agents");
    private string Approval(string id) => Path.Combine(ApprovalDirectory, Digest(Encoding.UTF8.GetBytes(id)));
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
        if (!Directory.Exists(ApprovalDirectory)) return !cached.Any();
        // Snapshot paths can be truncated to fit the transport budget. Always
        // resolve the actual configured root before opening any checkout.
        var source = workspace with { Paths = ListWorkspacePaths(workspace.WorkspaceId) };
        var current = WorkspaceProfiles(source, false, token).Profiles;
        return current.Select(p => (p.ProfileId, p.UpdatedAtUtc))
            .SequenceEqual(cached.Select(p => (p.ProfileId, p.UpdatedAtUtc)));
    }

    internal WorkspaceProfileList WorkspaceProfiles(AgentWorkspaceRecord? workspace, bool editor, CancellationToken token)
    {
        if (AgentRoot(workspace) is not { } root || !editor && !Directory.Exists(ApprovalDirectory))
            return new(false, []);
        var rows = new List<AgentProfileRecord>();
        var available = AgentRuntimePayloadLimits.GetResponsePayloadBytes(AgentRuntimePayloadLimits.StandardFallbackProfile) - 1024;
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
                    if (!editor && !File.Exists(Approval(id))) continue;
                    var profile = ReadAgent(directory.Read(name), id);
                    if (editor)
                    {
                        // Review JSON can expand when escaped in the owner RPC.
                        var size = AgentRuntimePayloadLimits.GetSerializedByteCount(profile) + 1;
                        if (size > available)
                            return new(false, rows, "The workspace agent list is too large. Reduce the size or number of files.");
                        available -= size;
                    }
                    if (editor || !WorkspaceProfileId.IsReview(profile.ProfileId)) rows.Add(profile);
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
    // immutable history, but require the approved source bytes at execution.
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

    private AgentProfileRecord ReadAgent(byte[] bytes, string id)
    {
        var file = ParseAgent(bytes);
        var hash = Digest(bytes);
        var stamp = Approval(id);
        if (!File.Exists(stamp) || File.ReadAllText(stamp) != hash)
        {
            // Only the owner editor can receive this inert review copy. No model
            // catalog or capability provider should see unapproved settings.
            return new(id + ":" + hash, file.DisplayName, "Review required",
                JsonSerializer.Serialize(file, WorkspaceAgentFile.Options), null, null, null, null, default, default);
        }
        var time = File.GetLastWriteTimeUtc(stamp);
        return new(id, file.DisplayName, file.Description, file.Instructions, file.ChatProviderId, file.ChatModelId,
            file.EmbeddingProviderId, file.EmbeddingModelId, time, time,
            AgentProfileService.BuildModelBindings(id, file.ChatProviderId, file.ChatModelId, file.ChatModelSettingsJson,
                file.EmbeddingProviderId, file.EmbeddingModelId, null, time), file.ResolveCapabilities(id),
            file.BehaviorLoopId, file.BehaviorLoopSourceId, file.BehaviorLoopSettingsJson);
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

    internal AgentProfileRecord? GetWorkspaceProfile(string id, SqliteTransaction? transaction = null, bool editor = false)
    {
        try
        {
            if (!editor && WorkspaceProfileId.IsReview(id)) return null;
            var (root, canonical, name) = Locate(id, transaction);
            using var directory = new WorkspaceAgentDirectory(root.HostPath, false);
            directory.CheckEntry(name);
            var profile = ReadAgent(directory.Read(name), canonical);
            return profile.ProfileId == id ? profile : null;
        }
        catch (Exception error) when (FileError(error)) { return null; }
    }

    internal AgentProfileRecord ApproveWorkspaceProfile(string id)
    {
        lock (_workspaceAgentWrites)
        try
        {
            var (root, canonical, name) = Locate(id);
            using var directory = new WorkspaceAgentDirectory(root.HostPath, false);
            directory.CheckEntry(name);
            if (!WorkspaceProfileId.IsReview(id) || ReadAgent(directory.Read(name), canonical).ProfileId != id)
                throw new InvalidDataException();
            var stamp = Approval(canonical);
            Directory.CreateDirectory(Path.GetDirectoryName(stamp)!);
            ResetWorkspaceAccess(canonical, stamp);
            File.WriteAllText(stamp, id[(canonical.Length + 1)..]);
            var approved = ReadAgent(directory.Read(name), canonical);
            return approved.ProfileId == canonical ? approved : throw new InvalidDataException();
        }
        catch (Exception error) when (FileError(error))
        {
            throw new AgentProfileOperationException("Could not enable this file. Refresh Agents and review the current version.");
        }
    }

    internal string NewWorkspaceProfileId(string workspaceId)
    {
        var workspace = GetWorkspace(workspaceId);
        if (AgentRoot(workspace) is not { } root || !WorkspaceProfiles(workspace, true, default).CanCreate)
            throw new AgentProfileOperationException("Choose a workspace with a writable default folder and fewer than 32 agents.");
        return Prefix(root) + Guid.NewGuid().ToString("N");
    }

    internal void WriteWorkspaceProfile(string id, AgentProfileRecord? profile, bool create = false)
    {
        lock (_workspaceAgentWrites)
        try
        {
            var (root, canonical, name) = Locate(id);
            using var directory = new WorkspaceAgentDirectory(root.HostPath, create);
            directory.CheckEntry(name, create);
            var original = create ? null : directory.Read(name);
            if (original is null ? id != canonical : ReadAgent(original, canonical).ProfileId != id)
                throw new AgentProfileOperationException("This file changed. Refresh Agents and review it before saving.");
            var stamp = Approval(canonical);
            if (profile is null)
            {
                directory.Delete(name);
                ResetWorkspaceAccess(canonical, stamp);
                return;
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
            // Saving a reviewed draft may enable only the user's edited bytes.
            if (!create && (id != canonical || File.ReadAllText(stamp) != hash)) ResetWorkspaceAccess(canonical, stamp);
            directory.Write(name, bytes, create, original);
            Directory.CreateDirectory(Path.GetDirectoryName(stamp)!);
            File.WriteAllText(stamp, hash);
        }
        catch (Exception error) when (FileError(error))
        {
            throw new AgentProfileOperationException("Cannot update this workspace agent. Check the folder and refresh Agents.");
        }
    }

    // Invalidate the old approval under the database writer before publishing a
    // new one. No grant or queued package request can carry over to new bytes.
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
