using Sunder.Package.Agent.Contracts.Models;

namespace Sunder.Package.Agent.Models;

// A transcript-only update to a tool invocation that has already returned its result.
internal sealed record AgentToolNotice(Guid Id, AgentDurableRunKey Run, string CallId, string ToolId,
    string OwnerPackageId, string ExecutionTargetOwnerPackageId)
{
    // Previously published versions wrote separate System turns.
    internal const string Presentation = """{"kind":"tool-notice"}""";

    internal static bool IsNotice(AgentTurnRecord turn)
        => turn.Role == AgentMessageRole.System && turn.Items is [{ PresentationPayloadJson: Presentation }];
}

// Never substitute a later observation for the tool result returned to the model.
internal sealed record ShellObservation(string State, string Summary, string Output, bool Truncated, string? Error)
{
    [System.Text.Json.Serialization.JsonPropertyOrder(-1)]
    public string Kind => "shell-observation";
    internal static bool IsObservation(string? json) =>
        json?.StartsWith("{\"Kind\":\"shell-observation\",", StringComparison.Ordinal) == true;

    internal static string? OriginalPresentation(string? json) => IsObservation(json) ? null : json;
    internal bool Active => State is "Queued" or "Running" or "Unconfirmed";
    internal int IndexState => Active ? 0 : Error is null ? 1 : 2;
    internal string Header(string? command) => Shared.Presentation.FileToolHeaderHint.BoundPath($"shell:{State} · {command ?? "Command"}")!;

    internal static ShellObservation? Receipt(AgentTurnItemRecord item)
    {
        if (item is not { ToolId: "shell", Kind: AgentTurnItemKind.ToolResult,
                ToolOwnerPackageId: "younics.ai.agent.tools.shell", StructuredPayloadJson: { } payload }) return null;
        var state = ReceiptState(payload);
        return state is null ? null : new(state, item.ResultSummary ?? state, item.TextContent ?? "", false, null);
    }

    internal static string? ReceiptState(string payload)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object
                || !root.TryGetProperty("commandId", out var id) || id.ValueKind != System.Text.Json.JsonValueKind.String
                || !id.TryGetGuid(out _) || !root.TryGetProperty("state", out var value)
                || value.ValueKind != System.Text.Json.JsonValueKind.String) return null;
            return value.GetString() switch
            {
                "queued" => "Queued", "running" => "Running", "unconfirmed" => "Unconfirmed", _ => null,
            };
        }
        catch (System.Text.Json.JsonException) { return null; }
    }
}

internal static class AgentTranscriptNotice
{
    internal const string RunErrorCode = "agent-run-notice";

    // A model can quote a notice verbatim. Only the host marks presentation turns.
    internal static bool IsNotice(AgentTurnRecord turn)
        => AgentToolNotice.IsNotice(turn) || turn is
        {
            Role: AgentMessageRole.Assistant,
            Items: [{ Kind: AgentTurnItemKind.Text, IsError: true, ErrorCode: RunErrorCode }]
        };

    internal static IReadOnlyList<AgentTurnRecord> ExcludeFromPrompt(IReadOnlyList<AgentTurnRecord> turns)
        => turns.Any(IsNotice) ? turns.Where(turn => !IsNotice(turn)).ToArray() : turns;
}
