namespace Sunder.Package.Agent.Provider.OpenAI;

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
internal sealed record OpenAiAuthOperationResult(
    bool IsConnected,
    bool HasCachedSession,
    DateTimeOffset? ExpiresAtUtc,
    string? ErrorMessage = null,
    string? ActiveClientId = null,
    IReadOnlyList<OpenAiChatGptAccountOption>? Accounts = null,
    IReadOnlyList<OpenAiPlanModelOption>? PlanModels = null);

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
public sealed record OpenAiChatGptAccountOption(
    string ClientId, string Label, bool HasSession = false, bool CanUsePlan = false, string? Nickname = null,
    bool NeedsCheck = false, bool CheckUnavailable = false)
{
    // A colon is not allowed in ChatGPT-issued registration IDs.
    internal const string LegacyId = "legacy:codex";
}

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
internal sealed record OpenAiPlanModelOption(string ModelId, string Label);
