using System.Net;
using System.Text.Json;
using Sunder.Package.Agent.Provider.OpenAI.Auth;
using Sunder.Package.Agent.Provider.Shared;

namespace Sunder.Package.Agent.Provider.OpenAI.Transport;

internal sealed class CodexAttemptPolicy(OpenAiCodexSession session)
{
    private bool _authenticationRefreshAttempted;
    private bool _continuationFallbackAttempted;

    public OpenAiCodexSession Session { get; private set; } = session;

    public bool DisableContinuation => _continuationFallbackAttempted;

    public CodexAttemptAction Decide(
        CodexResponsesRequest request,
        HttpStatusCode statusCode,
        CodexHttpError error)
    {
        if (!_continuationFallbackAttempted
            && request.HasPreviousResponseId
            && statusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Conflict
            && error.RejectedContinuation)
        {
            _continuationFallbackAttempted = true;
            return CodexAttemptAction.RetryWithoutContinuation;
        }

        if (statusCode == HttpStatusCode.Unauthorized || statusCode == HttpStatusCode.Forbidden && error.RejectedToken)
        {
            if (_authenticationRefreshAttempted)
            {
                return CodexAttemptAction.AuthenticationRequired;
            }

            _authenticationRefreshAttempted = true;
            return CodexAttemptAction.RefreshAuthentication;
        }

        return CodexAttemptAction.ThrowHttpFailure;
    }

    public void ApplyRefreshedSession(OpenAiCodexSession session) => Session = session;

    public string BuildFailureTitle(bool toolAware)
    {
        var requestKind = toolAware ? "Codex-connected tool request" : "Codex-connected request";
        if (_continuationFallbackAttempted && _authenticationRefreshAttempted)
        {
            return $"{requestKind} failed after auth refresh and continuation fallback";
        }

        if (_continuationFallbackAttempted)
        {
            return $"{requestKind} failed after continuation fallback";
        }

        return _authenticationRefreshAttempted
            ? $"{requestKind} failed after auth refresh"
            : $"{requestKind} failed";
    }
}

// Only explicit error fields can authorize a second request. A response may
// also contain echoed user input, model output or unrelated token limits.
internal readonly record struct CodexHttpError(string? Code, string? Type, string? Parameter, string? Message)
{
    internal bool RejectedContinuation
        => Type is (null or "invalid_request_error" or "not_found_error")
            && Parameter is (null or "previous_response_id")
            && (Code is "previous_response_not_found" or "previous_response_id_not_found" or "invalid_previous_response_id"
                || Parameter == "previous_response_id" && Code is (null or "invalid_request_error" or "invalid_value" or "unsupported_parameter"));

    internal bool RejectedToken
        => Type is (null or "authentication_error")
            && (Code is "token_expired" or "invalid_token" or "access_token_expired" or "invalid_access_token" or "authentication_error"
                || Code is null && Type == "authentication_error");

    internal bool ModelUnavailable
        => Parameter == "model" || Message?.Contains("model not found", StringComparison.OrdinalIgnoreCase) == true;

    internal string Diagnostic => $"{Code}: {Type}: {ProviderErrorDiagnosticExtractor.Extract(Message)}";

    internal static CodexHttpError Parse(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload, ProviderErrorDiagnosticExtractor.ErrorOptions);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return default;
            var fields = root.TryGetProperty("error", out var error) ? error : root;
            if (fields.ValueKind == JsonValueKind.String) return new(null, null, null, fields.GetString());
            if (fields.ValueKind != JsonValueKind.Object) return default;
            // A malformed code or type must invalidate the decision, not look
            // like a missing optional field next to a matching parameter.
            string? Field(string name) => fields.TryGetProperty(name, out var field) ? field.GetString() : null;
            return new(Field("code"), Field("type"), Field("param"), Field("message") ?? Field("detail"));
        }
        catch (JsonException)
        {
            // Do not try to recover instructions from truncated structured data.
            return new(null, null, null, ProviderErrorDiagnosticExtractor.Extract(payload));
        }
        catch (InvalidOperationException)
        {
            // Non-string fields and invalid Unicode cannot supply fallback evidence.
            return default;
        }
    }
}

internal enum CodexAttemptAction
{
    RetryWithoutContinuation,
    RefreshAuthentication,
    AuthenticationRequired,
    ThrowHttpFailure,
}
