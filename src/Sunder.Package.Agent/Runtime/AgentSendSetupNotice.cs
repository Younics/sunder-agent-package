using System.Text.Json;
using Sunder.Sdk.Packaging;

namespace Sunder.Package.Agent.Contracts.Models;

// Presentation metadata on the admitted user turn. Its text is never appended
// to the conversation used for inference, compaction, or session titles.
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentSendSetupNotice(
    string Message,
    string? ProfileId = null,
    string? ProfileName = null,
    string? ProviderPackageId = null,
    string? ProviderName = null)
{
    internal const string ErrorCode = "agent-send-setup";
    // System.Text.Json can escape one UTF-16 code unit as six ASCII characters.
    // This covers all five bounded fields, property names and punctuation.
    internal const int MaximumJsonLength = 8192;

    internal static AgentSendSetupNotice Create(string message, string? profileId = null, string? profileName = null,
        string? providerPackageId = null, string? providerName = null)
        => new(Shorten(string.IsNullOrWhiteSpace(message) ? "The selected agent could not start this message." : message, 512)!,
            profileId is { Length: <= 256 } ? profileId : null, Shorten(profileName, 96),
            providerPackageId is { Length: <= 256 } ? providerPackageId : null, Shorten(providerName, 96));

    private static string? Shorten(string? value, int limit)
    {
        if (value is null || value.Length <= limit) return value;
        var end = char.IsHighSurrogate(value[limit - 2]) ? limit - 2 : limit - 1;
        return value[..end] + "…";
    }

    internal static AgentSendSetupNotice? Read(AgentTurnRecord turn)
    {
        if (turn.Role != AgentMessageRole.User || turn.Kind != AgentTurnKind.Message
            || turn.Items.FirstOrDefault() is not { ErrorCode: ErrorCode,
                PresentationPayloadJson: { Length: <= MaximumJsonLength } json })
            return null;
        try
        {
            var notice = JsonSerializer.Deserialize<AgentSendSetupNotice>(json);
            return string.IsNullOrWhiteSpace(notice?.Message) ? null : notice;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
