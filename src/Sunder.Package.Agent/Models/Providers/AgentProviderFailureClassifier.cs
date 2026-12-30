using System.Globalization;
using System.Net.Http;
using Sunder.Package.Agent.Provider.Shared;
using Sunder.Sdk.Rpc;

namespace Sunder.Package.Agent.Contracts.Models;

// Shared by the owner and provider adapters. Typed status/codes take precedence
// over human-readable fallback text; never inspect tool output for retry advice.
internal static class AgentProviderFailureClassifier
{
    internal const string StreamQueueLimitErrorCode = "rpc.worker.stream-queue-limit";
    internal const string UnsafeRpcFailureErrorCode = "rpc.worker.unsafe-dispatch";

    internal static bool IsRecoveryBlocked(string? code)
        => code is StreamQueueLimitErrorCode or UnsafeRpcFailureErrorCode;

    internal static bool IsTransient(AgentChatProviderFailureKind kind)
        => kind is AgentChatProviderFailureKind.Transient or AgentChatProviderFailureKind.Overloaded
            or AgentChatProviderFailureKind.RateLimited or AgentChatProviderFailureKind.Timeout;

    internal static IEnumerable<Exception> Causes(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        var pending = new Stack<Exception>();
        pending.Push(error);
        while (pending.TryPop(out var current))
        {
            yield return current;
            if (current is AggregateException aggregate)
                for (var index = aggregate.InnerExceptions.Count - 1; index >= 0; index--)
                    pending.Push(aggregate.InnerExceptions[index]);
            else if (current.InnerException is { } nested) pending.Push(nested);
        }
    }

    // An RPC in the exception tree may describe a different operation. Its
    // public default flags can never authorize another model request. Preserve
    // the same veto through both chat streams, including on older receivers.
    internal static string? RpcRecoveryBlock(Exception error)
    {
        var explicitRecovery = error is AgentChatProviderException failure && IsTransient(failure.FailureKind);
        var blocked = false;
        foreach (var current in Causes(error))
        {
            // The original exception may have been removed by an adapter
            // sanitizing a transport error, or by a previous stream projection.
            if (current is AgentChatProviderException provider)
            {
                if (provider.ErrorCode == StreamQueueLimitErrorCode) return StreamQueueLimitErrorCode;
                blocked |= provider.ErrorCode == UnsafeRpcFailureErrorCode;
            }
            else if (current is SunderRpcException rpc)
            {
                if (rpc.Error.Code == StreamQueueLimitErrorCode) return StreamQueueLimitErrorCode;
                blocked |= !explicitRecovery || rpc.Error.Code == UnsafeRpcFailureErrorCode
                    || rpc.IsHandlerFailure || rpc.IsBindingRetired || rpc.IsAppStopping
                    || rpc.Error.DispatchState != SunderRpcDispatchState.NotDispatched
                    || rpc.Error.RetrySafety != SunderRpcRetrySafety.Safe
                    || rpc.Error.Kind is not (SunderRpcErrorKind.Unavailable or SunderRpcErrorKind.DeadlineExceeded);
            }
        }
        return blocked ? UnsafeRpcFailureErrorCode : null;
    }

    public static AgentChatProviderFailureKind Classify(string? diagnostic, int? status = null, bool contextWindowExceeded = false)
        => ClassifyDiagnostic(ProviderErrorDiagnosticExtractor.Extract(diagnostic) ?? string.Empty, status, contextWindowExceeded);

    // Error fields are already extracted. Reparsing a message containing JSON
    // here could discard the adjacent typed authentication or quota code.
    internal static AgentChatProviderFailureKind ClassifyDiagnostic(string text, int? status = null, bool contextWindowExceeded = false)
    {
        bool Has(params string[] values) => values.Any(value => text.Contains(value, StringComparison.OrdinalIgnoreCase));
        if (status == 402 || Has("insufficient_quota", "quota exceeded", "quota_exceeded", "billing_error", "insufficient balance"))
            return AgentChatProviderFailureKind.QuotaExceeded;
        if (status is 401 or 403 || Has("missing-api-key", "auth-required", "authentication_error", "invalid_api_key"))
            return AgentChatProviderFailureKind.Authentication;
        if (Has("content_policy", "content-filter", "safety policy", "SAFETY", "RECITATION"))
            return AgentChatProviderFailureKind.ContentPolicy;
        // A context hint can cause a second send after compaction. Only accept
        // it on a stream or a compatible rejection, after checking hard denials.
        if (contextWindowExceeded && status is (null or >= 200 and < 300 or 400 or 413 or 422))
            return AgentChatProviderFailureKind.ContextWindowExceeded;
        // An adapter may already have recovered from a specific conflict
        // (e.g. an invalid continuation). Do not repeat an unresolved 409.
        if (status is >= 400 and < 500 and not (408 or 425 or 429))
            return AgentChatProviderFailureKind.InvalidRequest;
        if (status == 429 || Has("rate_limit", "rate limit", "too many requests"))
            return AgentChatProviderFailureKind.RateLimited;
        if (Has("invalid_request", "invalid request", "unsupported", "malformed", "client-init", "multiple-tool-calls"))
            return AgentChatProviderFailureKind.InvalidRequest;
        if (status is 503 or 529 || Has("overloaded", "overload_error", "at capacity", "server is busy"))
            return AgentChatProviderFailureKind.Overloaded;
        if (Has("timeout", "timed out")) return AgentChatProviderFailureKind.Timeout;
        if (status is 408 or 425 or >= 500 || Has("server_error", "server error", "internal_error", "internal error",
                "temporarily unavailable", "service unavailable", "connection", "socket", "ResponseEnded", "premature", "incomplete-stream", "incomplete-response"))
            return AgentChatProviderFailureKind.Transient;
        return AgentChatProviderFailureKind.Unknown;
    }

    public static AgentChatProviderException Normalize(AgentChatProviderException error, long? retryAfterMilliseconds = null)
    {
        // Decide before inferring a category from text. Repeated normalization
        // must never turn a diagnostic containing "timeout" into retry authority.
        var block = RpcRecoveryBlock(error);
        var rejection = error.InnerException is null ? null : FindRejection(error);
        var diagnostic = rejection?.Provider ?? error;
        var status = rejection?.Status ?? ResponseStatus(diagnostic);
        return new(diagnostic.Message, diagnostic.Content, block ?? diagnostic.ErrorCode, error.InnerException)
        {
            FailureKind = rejection?.Kind ?? ClassifyProvider(error, status),
            StatusCode = status,
            RetryAfterMilliseconds = (error.RetryAfterMilliseconds ?? retryAfterMilliseconds) is { } delay
                ? Math.Clamp(delay, 0, 900_000) : null,
        };
    }

    private static int? ResponseStatus(AgentChatProviderException error)
        => error.StatusCode ?? (int?)UnderlyingResponse(error)?.StatusCode;

    private static HttpRequestException? UnderlyingResponse(AgentChatProviderException error)
    {
        // Don't choose one arbitrary sibling of an aggregate, or borrow a
        // different provider's response. FindRejection evaluates those separately.
        for (var cause = error.InnerException; cause is not null and not (AggregateException or AgentChatProviderException);
             cause = cause.InnerException)
            if (cause is HttpRequestException { StatusCode: not null } response) return response;
        return null;
    }

    // Preserve the same rejection when a stream discards the exception tree.
    internal static (AgentChatProviderException? Provider, AgentChatProviderFailureKind Kind, int? Status)?
        FindRejection(Exception error)
    {
        // Overflow permits compaction. Check sibling failures before allowing
        // it, while retaining the ordinary bad-request status of an overflow.
        AgentChatProviderException? overflow = null;
        foreach (var current in Causes(error))
        {
            if (current is AgentChatProviderException provider)
            {
                var response = ResponseStatus(provider);
                var kind = ClassifyProvider(provider, response);
                if (kind == AgentChatProviderFailureKind.ContextWindowExceeded) overflow ??= provider;
                else if (IsTerminal(kind)) return (provider, kind, response);
            }
            else if (current is HttpRequestException { StatusCode: { } status })
            {
                if (overflow is not null && (int)status is 400 or 413 or 422 && current == UnderlyingResponse(overflow)) continue;
                var kind = Classify(null, (int)status);
                if (IsTerminal(kind)) return (null, kind, (int)status);
            }
        }
        return overflow is null ? null : (overflow, overflow.FailureKind, ResponseStatus(overflow));
    }

    private static AgentChatProviderFailureKind ClassifyProvider(AgentChatProviderException error, int? status)
    {
        var overflow = error.FailureKind == AgentChatProviderFailureKind.ContextWindowExceeded;
        if (!overflow && IsTerminal(error.FailureKind)) return error.FailureKind;
        var fromStatus = Classify(null, status, overflow);
        if (IsTerminal(fromStatus) && fromStatus != AgentChatProviderFailureKind.ContextWindowExceeded) return fromStatus;
        if (error.ErrorCode is { } code)
        {
            var fromCode = Classify(code);
            if (IsTerminal(fromCode)) return fromCode;
            if (code.Contains("invalid", StringComparison.OrdinalIgnoreCase))
                return AgentChatProviderFailureKind.InvalidRequest;
        }
        if (overflow) return fromStatus;
        return error.FailureKind == AgentChatProviderFailureKind.Unknown
            ? ClassifyDiagnostic($"{error.ErrorCode}: {ProviderErrorDiagnosticExtractor.Extract(error.Message)}\n{ProviderErrorDiagnosticExtractor.Extract(error.Content)}", status)
            : error.FailureKind;
    }

    internal static bool IsTerminal(AgentChatProviderFailureKind kind)
        => kind is AgentChatProviderFailureKind.Authentication or AgentChatProviderFailureKind.QuotaExceeded
            or AgentChatProviderFailureKind.InvalidRequest or AgentChatProviderFailureKind.ContentPolicy
            or AgentChatProviderFailureKind.ContextWindowExceeded;

    public static long? RetryAfter(string? milliseconds, string? retryAfter, DateTimeOffset now)
    {
        static long Clamp(double value) => (long)Math.Clamp(Math.Ceiling(value), 0, 900_000);
        if (double.TryParse(milliseconds, NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) && double.IsFinite(ms))
            return Clamp(ms);
        if (double.TryParse(retryAfter, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && double.IsFinite(seconds))
            return Clamp(seconds * 1000);
        return DateTimeOffset.TryParse(retryAfter, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? Clamp((date - now).TotalMilliseconds) : null;
    }
}
