using System.ClientModel;
using System.Net;
using System.Net.Sockets;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Provider.Shared;

namespace Sunder.Package.Agent.Provider.OpenAI;

internal static class OpenAiExceptionMapper
{
    // Only use at an outbound HTTP boundary. File, SDK and handler faults must
    // retain their own semantics; the Agent owns retry and partial-turn recovery.
    internal static async Task<T> ReadTransportAsync<T>(Task<T> read, CancellationToken caller,
        string timeoutCode = "openai-timeout", HttpStatusCode? responseStatus = null)
    {
        try { return await read.ConfigureAwait(false); }
        catch (Exception error) when (IsTransportFailure(error))
        {
            throw TransportFailure(error, caller, timeoutCode, responseStatus);
        }
    }

    internal static bool IsTransportFailure(Exception error)
        => error is HttpRequestException or IOException or SocketException or OperationCanceledException or TimeoutException;

    internal static AgentChatProviderFailureKind ClassifyUnreadableResponse(int status, Exception readError)
    {
        var kind = AgentProviderFailureClassifier.Classify(null, status);
        return AgentProviderFailureClassifier.IsTerminal(kind)
            ? kind
            : AgentProviderFailureClassifier.FindRejection(readError)?.Kind ?? kind;
    }

    internal static AgentChatProviderException TransportFailure(Exception error, CancellationToken caller, string timeoutCode,
        HttpStatusCode? responseStatus = null)
    {
        caller.ThrowIfCancellationRequested();
        // Discard the private transport exception but retain its retry restrictions.
        var block = AgentProviderFailureClassifier.RpcRecoveryBlock(error);
        var status = (int?)(responseStatus ?? (error as HttpRequestException)?.StatusCode);
        if (status >= 400)
            return new($"OpenAI returned HTTP {status}.", "The provider error response could not be read.", block ?? "openai-http-error")
            { StatusCode = status, FailureKind = ClassifyUnreadableResponse(status.Value, error) };
        if (AgentProviderFailureClassifier.FindRejection(error) is { } rejection)
            return new("The OpenAI request was rejected.", "Check the provider request and account settings.", block ?? "openai-request-rejected")
            { StatusCode = rejection.Status, FailureKind = rejection.Kind };
        if (error is OperationCanceledException or TimeoutException)
            return new("The OpenAI request timed out.", "The provider request timed out before it completed.", block ?? timeoutCode)
            { FailureKind = AgentChatProviderFailureKind.Timeout };

        var reason = error switch
        {
            HttpRequestException request => request.HttpRequestError,
            HttpIOException stream => stream.HttpRequestError,
            _ => HttpRequestError.Unknown,
        };
        if (reason is not (HttpRequestError.Unknown or HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
            or HttpRequestError.ResponseEnded or HttpRequestError.HttpProtocolError))
            return new("The OpenAI HTTP request failed.", $"Check the OpenAI connection settings ({reason}).", block ?? "openai-transport-error")
            { FailureKind = AgentChatProviderFailureKind.InvalidRequest };
        return new("The connection to OpenAI was interrupted.", "The provider connection closed before the response completed.", block ?? "openai-connection-interrupted")
        { FailureKind = AgentChatProviderFailureKind.Transient };
    }

    public static AgentChatProviderException MapRequest(Exception exception)
    {
        if (exception is AgentChatProviderException existing) return AgentProviderFailureClassifier.Normalize(existing);
        // A private address or transport message is never a provider response.
        if (exception is ClientResultException { Status: <= 0, InnerException: { } inner } && IsTransportFailure(inner))
            return TransportFailure(inner, CancellationToken.None, "openai-timeout");
        if (IsTransportFailure(exception))
            return TransportFailure(exception, CancellationToken.None, "openai-timeout");
        int? status = exception is ClientResultException { Status: > 0 } result ? result.Status : null;
        var kind = AgentProviderFailureClassifier.Classify(exception.Message, status, IsContextWindowExceeded(exception));
        string? milliseconds = null, retryAfter = null;
        if (exception is ClientResultException sdk && sdk.GetRawResponse() is { } response)
        {
            response.Headers.TryGetValue("retry-after-ms", out milliseconds);
            response.Headers.TryGetValue("retry-after", out retryAfter);
        }
        return ProviderStreamFailureClassifier.RequestFailure("OpenAI", "openai-request-error", kind, exception, status,
            AgentProviderFailureClassifier.RetryAfter(milliseconds, retryAfter, DateTimeOffset.UtcNow),
            contextCode: "openai-context-window-exceeded");
    }

    internal static AgentChatProviderException MapResponse(params string?[] fields)
    {
        // Extract each field separately: a JSON message cannot replace an
        // adjacent typed error code, nor can echoed output direct a retry.
        var diagnostic = string.Join(": ", fields.Select(ProviderErrorDiagnosticExtractor.Extract));
        var kind = AgentProviderFailureClassifier.ClassifyDiagnostic(diagnostic,
            contextWindowExceeded: ProviderContextWindowFailureClassifier.IsOpenAi(diagnostic));
        return ProviderStreamFailureClassifier.RequestFailure("OpenAI", "openai-response-failed", kind,
            contextCode: "openai-context-window-exceeded");
    }

    private static bool IsContextWindowExceeded(Exception exception)
    {
        if (ProviderContextWindowFailureClassifier.IsOpenAi(exception)) return true;
        foreach (var resultException in AgentProviderFailureClassifier.Causes(exception).OfType<ClientResultException>())
        {
            try
            {
                if (ProviderContextWindowFailureClassifier.IsOpenAi(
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
