using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Shared.Storage;
using Sunder.Package.Agent.Subagents.Models;
using Sunder.Package.Agent.Subagents.Runtime;
using static Sunder.Package.Agent.Shared.Storage.WorkspaceAgentDirectory;

namespace Sunder.Package.Agent.Subagents.Services;

public sealed partial class SubagentStore
{
    // Checkout files cannot specify an identity, activation, parent, grants,
    // behavior loop or internal flags. Approval stays in private Worker storage.
    private sealed record Capability(string Kind, string CapabilityId, string? SourceId);
    private sealed record WorkspaceFile(string DisplayName, string? Description, string? Instructions,
        string? ChatProviderId, string? ChatModelId, string? ChatModelSettingsJson,
        Capability[]? Capabilities);

    private static readonly JsonSerializerOptions WorkspaceJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, MaxDepth = 8, WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static (string HostPath, string Scope)? Location(AgentWorkspaceRecord? workspace)
    {
        if (workspace is null || string.IsNullOrWhiteSpace(workspace.WorkspaceId) || workspace.WorkspaceId.Contains(':')
            || workspace.Paths?.OrderByDescending(p => p.IsDefault).ThenBy(p => p.SortOrder).FirstOrDefault() is not { } root
            || root.WorkspaceId != workspace.WorkspaceId || !Path.IsPathFullyQualified(root.HostPath)) return null;
        return (root.HostPath, Prefix(root.WorkspaceId, root.PathId, root.HostPath));
    }

    private string Approvals => Path.Combine(Path.GetDirectoryName(_filePath)!, "workspace-subagents");
    private string Approval(string id) => Path.Combine(Approvals, Digest(Encoding.UTF8.GetBytes(id)));
    private static bool FileError(Exception e) => e is JsonException or IOException or InvalidDataException
        or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private static WorkspaceFile Parse(byte[] bytes)
    {
        if (bytes.Length > 65536) throw new InvalidDataException();
        var file = JsonSerializer.Deserialize<WorkspaceFile>(bytes, WorkspaceJson);
        if (file is null || string.IsNullOrWhiteSpace(file.DisplayName) || file.DisplayName.Length > 128
            || file.DisplayName.Any(char.IsControl) || file.Description is { Length: > 2048 }
            || string.IsNullOrWhiteSpace(file.ChatProviderId) && (file.ChatModelId is not null || file.ChatModelSettingsJson is not null)
            || file.Capabilities is { Length: > 128 }
            || file.Capabilities?.Any(c => c is null || string.IsNullOrWhiteSpace(c.Kind)
                || string.IsNullOrWhiteSpace(c.CapabilityId)
                || string.Equals(c.Kind, AgentProfileSelectableCapabilityKinds.Subagent, StringComparison.OrdinalIgnoreCase)) == true
            || file.ChatModelSettingsJson is { } json && JsonSerializer.Deserialize<JsonElement>(json, WorkspaceJson).ValueKind != JsonValueKind.Object)
            throw new InvalidDataException();
        return file;
    }

    private SubagentRecord ReadWorkspace(string id, byte[] bytes)
    {
        var file = Parse(bytes);
        var stamp = Approval(id);
        var digest = Digest(bytes);
        var approved = File.Exists(stamp) && File.ReadAllText(stamp) == digest;
        var time = approved ? new DateTimeOffset(File.GetLastWriteTimeUtc(stamp)) : DateTimeOffset.MinValue;
        var assignments = file.Capabilities?.Select(c => new AgentProfileSelectableCapabilityAssignmentRecord
            { Kind = c.Kind, CapabilityId = c.CapabilityId, SourceId = c.SourceId }).ToArray();
        return new SubagentRecord(approved ? id : $"{id}:{digest}", file.DisplayName, file.Description,
            file.Instructions, file.ChatProviderId, file.ChatModelId, assignments ?? [], time, time, file.ChatModelSettingsJson)
        {
            WorkspaceDigest = digest,
            ReviewText = approved ? null : JsonSerializer.Serialize(file, WorkspaceJson),
        };
    }

    internal SubagentProjection ListWorkspace(AgentWorkspaceRecord? workspace, bool editor, CancellationToken token)
    {
        if (Location(workspace) is not { } location) return new(Subagents: []);
        EnsureInitialized();
        if (!editor && !Directory.Exists(Approvals)) return new(Subagents: []);
        var rows = new List<SubagentRecord>();
        string? warning = null;
        try
        {
            token.ThrowIfCancellationRequested();
            using var directory = new WorkspaceAgentDirectory(location.HostPath, false, subagents: true);
            var names = directory.Names().ToArray();
            var files = names.Where(n => n.EndsWith(".json", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
            if (names.Length > 256 || files.Length > 32)
                return new(Subagents: [], WorkspaceWarning: "Use at most 32 subagents and 256 entries in .sunder/subagents.");
            foreach (var name in files)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var slug = name[..^5];
                    if (!ValidSlug(slug)) throw new InvalidDataException();
                    var id = location.Scope + slug;
                    if (!editor && !File.Exists(Approval(id))) continue;
                    var row = ReadWorkspace(id, directory.Read(name));
                    if (editor || row.ReviewText is null) rows.Add(row);
                }
                catch (Exception error) when (FileError(error))
                {
                    warning = "Check .sunder/subagents for invalid names, links, oversized files or invalid settings.";
                }
            }
            return new(Subagents: rows.OrderBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray(),
                CreationScope: names.Length < 256 && files.Length < 32 ? location.Scope : null, WorkspaceWarning: warning);
        }
        catch (FileNotFoundException) { return new(Subagents: [], CreationScope: location.Scope); }
        catch (Exception error) when (FileError(error))
        {
            return new(Subagents: [], WorkspaceWarning: "Could not open .sunder/subagents safely.");
        }
    }

    internal SubagentRecord? ChangeWorkspace(AgentWorkspaceRecord? workspace, WorkspaceSubagentChange change)
    {
        if (Location(workspace) is not { } location || !change.ScopeOrId.StartsWith(location.Scope, StringComparison.Ordinal))
            throw new SubagentOwnerOperationException("The selected workspace changed. Refresh Subagents.");
        try
        {
            using var transaction = EnterTransaction();
            var create = change.Operation == WorkspaceSubagentOperation.Create;
            var slug = create ? Guid.NewGuid().ToString("N") : change.ScopeOrId[location.Scope.Length..].Split(':')[0];
            if (!ValidSlug(slug) || create && change.ScopeOrId != location.Scope) throw new InvalidDataException();
            var id = location.Scope + slug;
            var name = slug + ".json";
            var stamp = Approval(id);
            using var directory = new WorkspaceAgentDirectory(location.HostPath, create, subagents: true);
            directory.CheckEntry(name, create);
            var original = create ? null : directory.Read(name);
            var row = original is null ? SubagentService.NewRecord(id, "New Subagent") : ReadWorkspace(id, original);
            if (!create && (row.SubagentId != change.ScopeOrId || row.WorkspaceDigest != change.ExpectedDigest))
                throw new SubagentOwnerOperationException("This file changed. Refresh Subagents and review it before saving.");
            if (change.Operation == WorkspaceSubagentOperation.Delete)
            {
                directory.Delete(name);
                File.Delete(stamp);
                return null;
            }
            byte[] bytes;
            if (change.Operation == WorkspaceSubagentOperation.Approve)
            {
                if (row.ReviewText is null || !row.HasRequiredDescription) throw new InvalidDataException();
                bytes = original!;
            }
            else
            {
                if (!create)
                {
                    if (change.Operation != WorkspaceSubagentOperation.Save || change.Settings is not { } settings
                        || settings.SubagentId != row.SubagentId) throw new InvalidDataException();
                    row = SubagentService.Apply(row, settings);
                }
                var capabilities = row.SelectableCapabilityAssignments?
                    .Select(c => new Capability(c.Kind, c.CapabilityId, c.SourceId)).ToArray();
                bytes = JsonSerializer.SerializeToUtf8Bytes(new WorkspaceFile(row.DisplayName, row.Description, row.Instructions,
                    row.ChatProviderId, row.ChatModelId, row.ChatModelSettingsJson, capabilities), WorkspaceJson);
                Parse(bytes);
                directory.Write(name, bytes, create, original);
            }
            Directory.CreateDirectory(Approvals);
            File.WriteAllText(stamp, Digest(bytes));
            var current = ReadWorkspace(id, directory.Read(name));
            return current.ReviewText is null ? current : throw new InvalidDataException();
        }
        catch (Exception error) when (FileError(error))
        {
            throw new SubagentOwnerOperationException(
                "Cannot update .sunder/subagents. Check the folder, name (128 characters), description (2048 characters) and file size (64 KiB), then refresh.");
        }
    }
}
