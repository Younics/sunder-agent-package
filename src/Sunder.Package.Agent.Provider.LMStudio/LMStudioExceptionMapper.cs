using System.ClientModel;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Provider.Shared;

namespace Sunder.Package.Agent.Provider.LMStudio;

internal static class LMStudioExceptionMapper
{
    public static AgentChatProviderException Map(Exception exception)
    {
        if (exception is AgentChatProviderException providerException)
        {
            return AgentProviderFailureClassifier.Normalize(providerException);
        }

        int? status = exception is ClientResultException { Status: > 0 } result ? result.Status : null;
        var kind = AgentProviderFailureClassifier.Classify(exception.Message, status, IsContextWindowExceeded(exception));
        return ProviderStreamFailureClassifier.RequestFailure("LM Studio", "lmstudio-sdk-error",
            kind, exception, status, ReadRetryAfter(exception));
    }

    private static long? ReadRetryAfter(Exception exception)
    {
        if (exception is not ClientResultException sdk || sdk.GetRawResponse() is not { } response) return null;
        response.Headers.TryGetValue("retry-after-ms", out var ms);
        response.Headers.TryGetValue("retry-after", out var after);
        return AgentProviderFailureClassifier.RetryAfter(ms, after, DateTimeOffset.UtcNow);
    }

    public static AgentChatProviderException InvalidConfiguration(string detail)
        => new(
            detail,
            $"### LM Studio base URL is invalid\n\n{detail}\n\nOpen **Settings -> Packages -> AI Agent - LM Studio** and enter a valid URL.",
            "lmstudio-base-url-invalid");

    public static AgentChatProviderException MultipleToolCalls()
        => new(
            "LM Studio requested multiple tool calls.",
            "### LM Studio requested multiple tool calls\n\nEnable multiple tool calls for this request or use a model that emits one call per turn.",
            "lmstudio-multiple-tool-calls");

    public static AgentChatProviderException MalformedToolCall(string detail)
        => new(
            detail,
            $"### LM Studio returned a malformed tool call\n\n{detail}",
            "lmstudio-malformed-tool-call");

    public static AgentChatProviderException IncompleteResponse(string detail)
        => new(
            detail,
            $"### LM Studio response did not complete\n\n{detail}",
            "lmstudio-incomplete-response");

    public static AgentChatProviderException ProviderTimeout(Exception exception)
        => ProviderStreamFailureClassifier.RequestFailure("LM Studio", "lmstudio-timeout",
            AgentChatProviderFailureKind.Timeout, exception);

    private static bool IsContextWindowExceeded(Exception exception)
    {
        if (ProviderContextWindowFailureClassifier.IsLmStudio(exception)) return true;
        foreach (var resultException in AgentProviderFailureClassifier.Causes(exception).OfType<ClientResultException>())
        {
            try
            {
                if (ProviderContextWindowFailureClassifier.IsLmStudio(
                        ProviderErrorDiagnosticExtractor.Extract(
                            resultException.GetRawResponse()?.Content.ToString())))
                {
                    return true;
                }
            }
            catch (InvalidOperationException)
            {
                // Streaming responses are not guaranteed to have buffered error content.
            }
        }

        return false;
    }
}
