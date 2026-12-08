using System.Text.Json;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;

namespace Sunder.Package.Agent.Services;

internal static class AgentToolSuspensionCompatibility
{
    public static bool TryCreateChildJoin(
        AgentToolCallRequest toolCall,
        AgentToolResult toolResult,
        Guid userTurnId,
        out AgentChildJoinRunSuspension? suspension)
    {
        suspension = null;
        if (!IsChildWait(toolResult.ErrorCode))
        {
            return false;
        }

        var outstanding = new List<AgentChildJoinTask>();
        var completed = new List<AgentChildJoinTaskResult>();
        if (!string.IsNullOrWhiteSpace(toolResult.StructuredPayloadJson))
        {
            try
            {
                using var document = JsonDocument.Parse(toolResult.StructuredPayloadJson);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }
                if (document.RootElement.TryGetProperty("tasks", out var tasks)
                    && tasks.ValueKind == JsonValueKind.Array)
                {
                    foreach (var task in tasks.EnumerateArray())
                    {
                        AddTask(task, toolCall.CallId, outstanding, completed);
                    }
                }
                else
                {
                    AddTask(document.RootElement, toolCall.CallId, outstanding, completed);
                }
            }
            catch (JsonException)
            {
                return false;
            }
        }

        if (outstanding.Count == 0)
        {
            return false;
        }

        suspension = new AgentChildJoinRunSuspension(
            userTurnId,
            toolCall.ToolId,
            toolCall.ArgumentsJson,
            outstanding,
            completed);
        return true;
    }

    internal static bool IsChildWait(string? code)
        => string.Equals(code, AgentToolResultErrorCodes.ChildWaitingForApproval, StringComparison.OrdinalIgnoreCase)
           || code == AgentToolResultErrorCodes.ChildAdmitted;

    private static void AddTask(
        JsonElement task,
        string toolCallId,
        ICollection<AgentChildJoinTask> outstanding,
        ICollection<AgentChildJoinTaskResult> completed)
    {
        if (task.ValueKind != JsonValueKind.Object
            || !task.TryGetProperty("childSessionId", out var sessionIdElement)
            || sessionIdElement.ValueKind != JsonValueKind.String
            || !Guid.TryParse(sessionIdElement.GetString(), out var childSessionId)
            || childSessionId == Guid.Empty)
        {
            return;
        }

        var state = GetString(task, "state");
        var title = GetString(task, "childSessionTitle");
        if (state == "queued" && task.TryGetProperty("admissionSlot", out var slot)
            && slot.ValueKind == JsonValueKind.Number && slot.TryGetInt32(out var index) && index >= 0)
        {
            outstanding.Add(new(childSessionId, toolCallId, title, index));
            return;
        }
        if (string.Equals(state, "waiting", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(state))
        {
            outstanding.Add(new AgentChildJoinTask(childSessionId, toolCallId, title));
            return;
        }

        completed.Add(new AgentChildJoinTaskResult(
            childSessionId,
            toolCallId,
            ParseStatus(state),
            GetString(task, "resultSummary") ?? state,
            GetString(task, "resultContent"),
            title));
    }

    private static string? GetString(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var property)
           && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static AgentRunStatus ParseStatus(string state)
        => state.ToLowerInvariant() switch
        {
            "completed" => AgentRunStatus.Completed,
            "stopped" => AgentRunStatus.Stopped,
            "interrupted" => AgentRunStatus.Interrupted,
            _ => AgentRunStatus.Failed,
        };
}
