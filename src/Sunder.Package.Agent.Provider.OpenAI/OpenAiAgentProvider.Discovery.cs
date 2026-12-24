using Sunder.Generated.Packages.Younics_Ai_Agent_Models;
using Sunder.Package.Agent.Provider.OpenAI.Auth;
using Sunder.Sdk.Logging;
using AgentChatProviderException = Sunder.Package.Agent.Contracts.Models.AgentChatProviderException;
using FailureKind = Sunder.Package.Agent.Contracts.Models.AgentChatProviderFailureKind;

namespace Sunder.Package.Agent.Provider.OpenAI;

public sealed partial class OpenAiAgentProvider
{
    private sealed record PlanDiscovery(AgentProviderReadiness Readiness, IReadOnlyList<AgentModelDescriptor> Models);

    // The chat-provider contract declares no unary domain errors. Report an
    // operational failure through readiness, with no models offered for selection.
    // A configured plan never falls through to the legacy Codex catalog.
    private async Task<PlanDiscovery?> DiscoverPlanAsync(CancellationToken token)
    {
        PlanDiscovery Result(AgentProviderReadinessStatus status, string message,
            IReadOnlyList<AgentModelDescriptor>? models = null)
            => new(new() { ProviderId = Descriptor.ProviderId, Status = status, Message = message }, models ?? []);

        var operation = "authorization";
        try
        {
            var registrations = await _chatGpt.RefreshActiveAsync(token);
            if (registrations is null || registrations.UsesLegacy) return null;
            if (registrations.Find(registrations.ActiveClientId) is not { Tokens.CanUsePlan: true } account)
                return Result(AgentProviderReadinessStatus.NeedsConfiguration,
                    "Sign in to the selected account in OpenAI settings and enable plan usage.");

            operation = "models";
            var models = await _planTransport.DiscoverModelsAsync(account, registrations.AuthorizationRevision, token);
            // Billing may have changed while the GET was outstanding. Do not
            // offer another account's options, even to the original caller.
            if (!await _chatGpt.IsCurrentPlanAsync(account, token))
                return Result(AgentProviderReadinessStatus.Failed, "The selected OpenAI connection changed. Try again.");
            return models.Count == 0
                ? Result(AgentProviderReadinessStatus.Failed, "ChatGPT listed no visible models. Check this account’s model access.")
                : Result(AgentProviderReadinessStatus.Ready, "ChatGPT plan billing is active.", models);
        }
        catch (AgentChatProviderException error)
        {
            token.ThrowIfCancellationRequested();
            var message = error.FailureKind switch
            {
                FailureKind.Authentication => "ChatGPT denied access. Check the selected account and plan permissions in OpenAI settings.",
                FailureKind.QuotaExceeded => "The ChatGPT plan usage limit was reached. Check usage in ChatGPT settings.",
                FailureKind.RateLimited => "ChatGPT is rate limiting requests. Wait a moment and try again.",
                FailureKind.ContentPolicy => "ChatGPT denied access to this plan. Check your workspace policy.",
                FailureKind.Timeout => "The connection to ChatGPT timed out. Check your connection and try again.",
                _ when operation == "authorization" => "ChatGPT could not refresh the saved connection. Try again later.",
                _ => "Could not load the ChatGPT model list. Try again in a moment.",
            };
            await new CodexAuthTelemetry(_packageContext, OpenAiAuthMode.CodexConnected).WriteAsync(
                PackageLogLevel.Warning, "openai.plan.discovery.failed", message,
                attributes: new Dictionary<string, object?>
                {
                    ["operation"] = operation, ["failure.kind"] = error.FailureKind.ToString(),
                    ["http.status"] = error.StatusCode,
                });
            token.ThrowIfCancellationRequested();
            return Result(error.FailureKind == FailureKind.Authentication
                ? AgentProviderReadinessStatus.NeedsConfiguration : AgentProviderReadinessStatus.Failed, message);
        }
    }
}
