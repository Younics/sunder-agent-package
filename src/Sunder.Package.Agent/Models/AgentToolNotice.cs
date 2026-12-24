using Sunder.Package.Agent.Contracts.Models;

namespace Sunder.Package.Agent.Models;

// A transcript-only update to a tool invocation that has already returned its result.
internal sealed record AgentToolNotice(Guid Id, AgentDurableRunKey Run, string CallId, string ToolId,
    string OwnerPackageId, string ExecutionTargetOwnerPackageId)
{
    internal const string Presentation = """{"kind":"tool-notice"}""";

    internal static bool IsNotice(AgentTurnRecord turn)
        => turn.Role == AgentMessageRole.System && turn.Items is [{ PresentationPayloadJson: Presentation }];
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
