using System.Text.Json;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Services;

[SunderServiceProvider(typeof(Rpc.Public.ToolSourceService), ProviderId = "agent.questions")]
internal sealed partial class AgentQuestionToolSource : Rpc.Public.ToolSourceService
{
    internal const string ToolId = "question";
    internal const string Owner = "younics.ai.agent";
    internal const string WaitingSummary = "Waiting for your answer.";
    internal const string AnsweredCode = "question-answered";
    internal const int MaximumAnswerLength = 8_192;
    internal const string SourceId = "agent.questions";
    private static readonly AgentToolDescriptor Descriptor = new(ToolId, "Ask a question",
        "Ask the user for a decision or clarification and wait for their answer before continuing this run.",
        ArgumentsJsonSchema: """
            {"type":"object","properties":{"question":{"type":"string","minLength":1,"maxLength":2048},"options":{"type":"array","maxItems":8,"uniqueItems":true,"items":{"type":"string","minLength":1,"maxLength":160}}},"required":["question"],"additionalProperties":false}
            """,
        SourceKind: "agent", SourceId: SourceId, SourceDisplayName: "Agent questions",
        RuntimeInstructions: "Answers provide information for the current task. A question cannot grant permission to run a tool.");

    public ValueTask<AgentToolSourceDescriptor> DescribeAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromResult(new AgentToolSourceDescriptor(SourceId, "Agent questions", "agent"));

    public ValueTask<IReadOnlyList<AgentToolDescriptor>> ListToolsAsync(AgentToolSourceContext context, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<AgentToolDescriptor>>([Descriptor]);

    public ValueTask<AgentToolReadiness?> GetReadinessAsync(string toolId, AgentToolSourceContext context, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<AgentToolReadiness?>(toolId == ToolId
            ? new(ToolId, AgentToolReadinessStatus.Ready, "Answers are collected in Agent chat.") : null);

    internal static bool TryReadQuestion(string? json, out string question, out IReadOnlyList<string> options)
    {
        question = string.Empty;
        options = [];
        if (json is null || json.Length > 24_576
            || !AgentToolArgumentObject.TryParse(json, out var args, out _)
            || !args!.TryReadRequiredString("question", out var text, out _)
            || string.IsNullOrWhiteSpace(text) || text.Length > 2_048) return false;
        question = text;
        if (!args.TryGetProperty("options", out var values)) return true;
        if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() > 8) return false;
        var choices = new List<string>();
        foreach (var element in values.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String || element.GetString() is not { } option
                || string.IsNullOrWhiteSpace(option) || option.Length > 160 || choices.Contains(option, StringComparer.Ordinal)) return false;
            choices.Add(option);
        }
        options = choices;
        return true;
    }

    public ValueTask<AgentToolResult?> ValidateArgumentsAsync(AgentToolRequest request, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<AgentToolResult?>(TryReadQuestion(request.ArgumentsJson, out _, out _) ? null
            : new(ToolId, "Provide a nonblank question (up to 2048 characters) and up to eight distinct short options.",
                IsError: true, ErrorCode: "question-arguments-invalid"));

    public ValueTask<AgentToolResult?> PreflightAsync(AgentToolExecutionContext context, AgentToolRequest request, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<AgentToolResult?>(null);

    public ValueTask<AgentPermissionRequest?> PermissionAsync(AgentToolExecutionContext context, AgentToolRequest request, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<AgentPermissionRequest?>(null);

    // Only the run owner can park its exact prepared ledger entry. Calling the
    // discoverable tool-source RPC directly does not create an interactive request.
    public ValueTask<AgentToolResult> ExecuteAsync(AgentToolExecutionContext context, AgentToolRequest request, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(new AgentToolResult(ToolId, "A question must be asked from an active Agent run.",
            IsError: true, ErrorCode: "question-run-required"));

    public ValueTask<AgentToolPresentation?> PresentationAsync(AgentToolPresentationRequest request, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<AgentToolPresentation?>(request.ToolId == ToolId && TryReadQuestion(request.ArgumentsJson, out var question, out _)
            ? new(HeaderText: question, OutputText: request.TextContent) : null);
}
