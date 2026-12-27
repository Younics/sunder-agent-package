using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Subagents.Models;
using Sunder.Package.Agent.Subagents.Runtime;
using System.Runtime.InteropServices;

namespace Sunder.Package.Agent.Subagents.Services;

public sealed class SubagentService(SubagentStore store)
{
    private readonly SubagentStore _store = store;

    public event Action? SubagentsChanged;

    public IReadOnlyList<SubagentRecord> ListSubagents() => _store.List();

    internal SubagentProjection WorkspaceSubagents(AgentWorkspaceRecord? workspace, bool editor, CancellationToken token)
        => _store.ListWorkspace(workspace, editor, token);

    internal SubagentRecord? ChangeWorkspaceSubagent(AgentWorkspaceRecord? workspace, WorkspaceSubagentChange change)
    {
        var saved = _store.ChangeWorkspace(workspace, change);
        NotifySubagentsChanged();
        return saved;
    }

    public IReadOnlyList<SubagentRecord> ListUsableSubagents()
        => _store.List().Where(IsUsable).ToArray();

    public SubagentRecord? GetSubagent(string subagentId) => _store.Get(subagentId);

    public SubagentRecord CreateSubagent(string displayName)
    {
        var record = NewRecord(Guid.NewGuid().ToString("N"), displayName);
        _store.Save(record);
        NotifySubagentsChanged();
        return record;
    }

    internal static SubagentRecord NewRecord(string id, string displayName)
    {
        var now = DateTimeOffset.UtcNow;
        return new SubagentRecord(
            id,
            string.IsNullOrWhiteSpace(displayName) ? "New Subagent" : displayName.Trim(),
            null,
            "You are a focused specialist. Complete the delegated task and return only the final result to the parent agent.",
            null,
            null,
            [],
            now,
            now);
    }

    public SubagentRecord SaveSubagent(
        string subagentId,
        string displayName,
        string? description,
        string? instructions,
        string? chatProviderId,
        string? chatModelId,
        IReadOnlyList<AgentProfileSelectableCapabilityAssignmentRecord>? selectableCapabilityAssignments,
        string? chatModelSettingsJson = null)
    {
        var existing = _store.Get(subagentId)
            ?? throw new SubagentOwnerOperationException($"Subagent '{subagentId}' was not found.");
        var saved = Apply(existing, new(subagentId, displayName, description, instructions, chatProviderId,
            chatModelId, selectableCapabilityAssignments, chatModelSettingsJson));
        _store.Save(saved);
        NotifySubagentsChanged();
        return saved;
    }

    internal static SubagentRecord Apply(SubagentRecord existing, SubagentSaveRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Description))
            throw new SubagentOwnerOperationException("Subagent description is required before the subagent can be saved or used.");
        var normalizedProviderId = Normalize(request.ChatProviderId);
        return existing with
        {
            DisplayName = string.IsNullOrWhiteSpace(request.DisplayName) ? "Unnamed Subagent" : request.DisplayName.Trim(),
            Description = Normalize(request.Description),
            Instructions = Normalize(request.Instructions),
            ChatProviderId = normalizedProviderId,
            ChatModelId = normalizedProviderId is null ? null : Normalize(request.ChatModelId),
            ChatModelSettingsJson = normalizedProviderId is null ? null : Normalize(request.ChatModelSettingsJson),
            SelectableCapabilityAssignments = request.Assignments ?? [],
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        };
    }

    public void DeleteSubagent(string subagentId)
    {
        _store.Delete(subagentId);
        NotifySubagentsChanged();
    }

    public SubagentRecord ImportSubagent(SubagentRecord record)
        => ImportSubagents([record])[0];

    public IReadOnlyList<SubagentRecord> ImportSubagents(IReadOnlyList<SubagentRecord> records)
    {
        if (records.Count == 0)
        {
            return [];
        }

        var existingById = _store.List().ToDictionary(record => record.SubagentId, StringComparer.OrdinalIgnoreCase);
        var now = DateTimeOffset.UtcNow;
        var saved = records.Select(record => record with
        {
            CreatedAtUtc = existingById.GetValueOrDefault(record.SubagentId)?.CreatedAtUtc ?? now,
            UpdatedAtUtc = now,
        })
            .ToArray();
        _store.SaveMany(saved);
        NotifySubagentsChanged();
        return saved;
    }

    public void NotifySubagentsImported()
        => NotifySubagentsChanged();

    private void NotifySubagentsChanged()
    {
        var handlers = SubagentsChanged;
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
            catch (Exception exception) when (!IsFatal(exception))
            {
                // A listener cannot invalidate an already persisted Subagent mutation.
            }
        }
    }

    private static bool IsFatal(Exception exception)
    {
        if (exception is OutOfMemoryException
            or StackOverflowException
            or AccessViolationException
            or SEHException)
        {
            return true;
        }

        if (exception is AggregateException aggregate
            && aggregate.InnerExceptions.Any(IsFatal))
        {
            return true;
        }

        return exception.InnerException is { } inner && IsFatal(inner);
    }

    private static string? Normalize(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public static bool IsUsable(SubagentRecord subagent)
        => subagent.ReviewText is null && !string.IsNullOrWhiteSpace(subagent.Description);
}
