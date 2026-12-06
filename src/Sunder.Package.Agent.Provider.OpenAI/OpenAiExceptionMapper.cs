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

    internal static AgentChatProviderException TransportFailure(Exception error, CancellationToken caller, string timeoutCode,
        HttpStatusCode? responseStatus = null)
    {
        caller.ThrowIfCancellationRequested();
        var status = (int?)(responseStatus ?? (error as HttpRequestException)?.StatusCode);
        if (status >= 400)
            return new($"OpenAI returned HTTP {status}.", "The provider error response could not be read.", "openai-http-error")
            { StatusCode = status, FailureKind = AgentProviderFailureClassifier.Classify(null, status) };
        if (error is OperationCanceledException or TimeoutException)
            return new("The OpenAI request timed out.", "The provider request timed out before it completed.", timeoutCode)
            { FailureKind = AgentChatProviderFailureKind.Timeout };

        var reason = error switch
        {
            HttpRequestException request => request.HttpRequestError,
            HttpIOException stream => stream.HttpRequestError,
            _ => HttpRequestError.Unknown,
        };
        if (reason is not (HttpRequestError.Unknown or HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
            or HttpRequestError.ResponseEnded or HttpRequestError.HttpProtocolError))
            return new("The OpenAI HTTP request failed.", $"Check the OpenAI connection settings ({reason}).", "openai-transport-error")
            { FailureKind = AgentChatProviderFailureKind.InvalidRequest };
        return new("The connection to OpenAI was interrupted.", "The provider connection closed before the response completed.", "openai-connection-interrupted")
        { FailureKind = AgentChatProviderFailureKind.Transient };
    }

    public static AgentChatProviderException MapRequest(Exception exception)
    {
        if (TryMapContextWindowExceeded(exception, out var overflow)) return overflow;
        if (exception is AgentChatProviderException existing) return AgentProviderFailureClassifier.Normalize(existing);
        if (exception is ClientResultException { Status: <= 0, InnerException: { } inner } && IsTransportFailure(inner))
            return TransportFailure(inner, CancellationToken.None, "openai-timeout");
        if (IsTransportFailure(exception) && exception is not HttpRequestException { StatusCode: not null })
            return TransportFailure(exception, CancellationToken.None, "openai-timeout");
        var status = exception is ClientResultException { Status: > 0 } result ? (int?)result.Status
            : exception is HttpRequestException http && http.StatusCode is { } code ? (int)code : null;
        string? milliseconds = null, retryAfter = null;
        if (exception is ClientResultException sdk && sdk.GetRawResponse() is { } response)
        {
            response.Headers.TryGetValue("retry-after-ms", out milliseconds);
            response.Headers.TryGetValue("retry-after", out retryAfter);
        }
        return new(exception.Message, $"### OpenAI request failed\n\n{exception.Message}", "openai-request-error", exception)
        {
            StatusCode = status,
            FailureKind = exception is OperationCanceledException ? AgentChatProviderFailureKind.Timeout
                : AgentProviderFailureClassifier.Classify(ProviderErrorDiagnosticExtractor.Extract(exception.Message), status),
            RetryAfterMilliseconds = AgentProviderFailureClassifier.RetryAfter(milliseconds, retryAfter, DateTimeOffset.UtcNow),
        };
    }

    public static bool TryMapContextWindowExceeded(
        Exception exception,
        out AgentChatProviderException providerException)
    {
        if (exception is AgentChatProviderException
            {
                FailureKind: AgentChatProviderFailureKind.ContextWindowExceeded,
            } classifiedException)
        {
            providerException = classifiedException;
            return true;
        }

        if (!IsContextWindowExceeded(exception))
        {
            providerException = null!;
            return false;
        }

        providerException = new AgentChatProviderException(
            "The OpenAI request exceeded the model context window.",
            "### OpenAI context window exceeded\n\nThe request exceeded the selected model's context window.",
            "openai-context-window-exceeded",
            exception)
        {
            FailureKind = AgentChatProviderFailureKind.ContextWindowExceeded,
        };
        return true;
    }

    private static bool IsContextWindowExceeded(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (ProviderContextWindowFailureClassifier.IsOpenAi(
                    ProviderErrorDiagnosticExtractor.Extract(current.Message)))
            {
                return true;
            }

            if (current is not ClientResultException resultException)
            {
                continue;
            }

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
