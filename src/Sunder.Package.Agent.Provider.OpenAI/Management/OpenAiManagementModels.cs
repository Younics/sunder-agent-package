namespace Sunder.Package.Agent.Provider.OpenAI;

internal sealed record OpenAiAuthOperationResult(
    bool IsConnected,
    bool HasCachedSession,
    DateTimeOffset? ExpiresAtUtc,
    string? ErrorMessage = null,
    string? ActiveClientId = null,
    IReadOnlyList<OpenAiChatGptAccountOption>? Accounts = null,
    IReadOnlyList<OpenAiPlanModelOption>? PlanModels = null);

public sealed record OpenAiChatGptAccountOption(
    string ClientId, string Label, bool HasSession = false, bool CanUsePlan = false, string? Nickname = null,
    bool NeedsCheck = false, bool CheckUnavailable = false)
{
    // A colon is not allowed in ChatGPT-issued registration IDs.
    internal const string LegacyId = "legacy:codex";
}

internal sealed record OpenAiPlanModelOption(string ModelId, string Label);
