using System.Diagnostics;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Sdk.Logging;

namespace Sunder.Package.Agent.Provider.Shared;

internal enum ProviderStreamFailureKind
{
    CallerCancellation,
    ProviderCancellation,
    Failure,
}

internal static class ProviderStreamFailureClassifier
{
    // Only a provider's explicit decision can allow recovery with a nested
    // RPC fault. An inferred category (e.g. "timeout") has no such authority.
    // Resolve the original tree before dropping all private SDK diagnostics.
    internal static AgentChatProviderException RequestFailure(
        string provider, string code, AgentChatProviderFailureKind kind, Exception? cause = null,
        int? status = null, long? retryAfterMilliseconds = null, string? contextCode = null)
    {
        if (cause is not null)
        {
            code = AgentProviderFailureClassifier.RpcRecoveryBlock(cause) ?? code;
            var resolved = AgentProviderFailureClassifier.Normalize(new("Provider request failed.", "", code, cause)
            {
                FailureKind = kind,
                StatusCode = status,
            });
            kind = resolved.FailureKind;
            status = resolved.StatusCode;
        }

        var overflow = kind == AgentChatProviderFailureKind.ContextWindowExceeded;
        var title = overflow ? $"{provider} context window exceeded" : $"{provider} request failed";
        if (status is not null) title += $" (HTTP {status})";
        if (overflow && contextCode is not null && !AgentProviderFailureClassifier.IsRecoveryBlocked(code))
            code = contextCode;
        return new(title, $"### {title}\n\n{RecoveryHint(kind)}", code)
        {
            FailureKind = kind,
            StatusCode = status,
            RetryAfterMilliseconds = retryAfterMilliseconds,
        };
    }

    internal static string RecoveryHint(AgentChatProviderFailureKind kind) => kind switch
    {
        AgentChatProviderFailureKind.Authentication => "Check your provider credentials and workspace access.",
        AgentChatProviderFailureKind.QuotaExceeded => "Check the usage limits for your account.",
        AgentChatProviderFailureKind.ContentPolicy => "Review the request against the provider's content policy.",
        AgentChatProviderFailureKind.InvalidRequest => "Check the model, input and selected options.",
        AgentChatProviderFailureKind.ContextWindowExceeded => "The request exceeded the selected model's context window.",
        AgentChatProviderFailureKind.RateLimited => "The request rate limit was reached.",
        AgentChatProviderFailureKind.Overloaded => "The provider is currently overloaded.",
        AgentChatProviderFailureKind.Timeout => "The request timed out.",
        AgentChatProviderFailureKind.Transient => "The provider request was interrupted.",
        _ => "The provider could not complete this request.",
    };

    public static ProviderStreamFailureKind Classify(
        Exception exception,
        CancellationToken cancellationToken,
        bool inspectInnerExceptions = false,
        bool includeTimeouts = false)
    {
        var containsCancellation = exception is OperationCanceledException
                                   || includeTimeouts && exception is TimeoutException
                                   || inspectInnerExceptions && exception.InnerException is not null
                                   && Classify(
                                       exception.InnerException,
                                       cancellationToken,
                                       inspectInnerExceptions,
                                       includeTimeouts)
                                       != ProviderStreamFailureKind.Failure;
        if (!containsCancellation)
        {
            return ProviderStreamFailureKind.Failure;
        }

        return cancellationToken.IsCancellationRequested
            ? ProviderStreamFailureKind.CallerCancellation
            : ProviderStreamFailureKind.ProviderCancellation;
    }
}

internal sealed class ProviderStreamTelemetry(AgentChatClientContext context)
{
    private string? _reportedProcessingTier;
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private bool _firstEventRecorded;

    public long ElapsedMilliseconds => _stopwatch.ElapsedMilliseconds;

    public async ValueTask RequestStartedAsync(
        string modelId,
        int messageCount,
        int toolCount,
        int systemPromptLength,
        CancellationToken cancellationToken)
    {
        _firstEventRecorded = false;
        var requestAttributes = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["model.id"] = modelId,
            ["prompt.turn_count"] = messageCount,
            ["tool.available_count"] = toolCount,
            ["system_prompt.length"] = systemPromptLength,
        };
        await WriteAsync(
            PackageLogLevel.Debug,
            "provider.request.start",
            "Provider request started.",
            attributes: requestAttributes,
            cancellationToken: cancellationToken);
        await WriteAsync(
            PackageLogLevel.Debug,
            "provider.stream.start",
            "Provider stream started.",
            attributes: new Dictionary<string, object?>(requestAttributes, StringComparer.Ordinal)
            {
                ["provider.id"] = context.ProviderId,
                ["tool.count"] = toolCount,
                ["message.count"] = messageCount,
            },
            cancellationToken: cancellationToken);
        _stopwatch.Restart();
    }

    public async ValueTask RecordFirstEventAsync(
        string eventKind,
        CancellationToken cancellationToken)
    {
        if (_firstEventRecorded)
        {
            return;
        }

        _firstEventRecorded = true;
        await WriteAsync(
            PackageLogLevel.Debug,
            "provider.stream.first_event",
            eventKind,
            ElapsedMilliseconds,
            cancellationToken: cancellationToken);
    }

    public ValueTask CompletedAsync(string emptyMessage, CancellationToken cancellationToken)
        => WriteAsync(
            PackageLogLevel.Debug,
            "provider.stream.completed",
            _firstEventRecorded ? null : emptyMessage,
            ElapsedMilliseconds,
            cancellationToken: cancellationToken);

    public ValueTask ProcessingTierAsync(string? actualTier, CancellationToken cancellationToken)
    {
        // Response metadata is untrusted, too. Never log arbitrary header/body
        // text, and never report the requested tier as proof of the actual tier.
        var tier = actualTier is { Length: <= 32 } ? actualTier.Trim().ToLowerInvariant() : null;
        if (tier is not ("default" or "standard" or "priority" or "fast" or "flex" or "scale" or "auto" or "batch")
            || tier == _reportedProcessingTier) return ValueTask.CompletedTask;
        _reportedProcessingTier = tier;
        return WriteAsync(PackageLogLevel.Debug, "provider.processing.tier", "Provider reported its effective processing tier.",
            attributes: new Dictionary<string, object?> { ["processing.effective_tier"] = tier }, cancellationToken: cancellationToken);
    }

    public ValueTask CanceledAsync()
        => WriteAsync(
            PackageLogLevel.Warning,
            "provider.stream.canceled",
            "Provider stream was canceled.",
            ElapsedMilliseconds,
            cancellationToken: CancellationToken.None);

    public ValueTask FailedAsync(Exception exception)
        => WriteAsync(
            PackageLogLevel.Error,
            "provider.stream.failed",
            "Provider stream failed.",
            ElapsedMilliseconds,
            new Dictionary<string, object?> { ["exception.type"] = exception.GetType().FullName },
            cancellationToken: CancellationToken.None);

    public ValueTask UnsupportedResponseAsync(
        string providerName,
        IReadOnlyList<string> contentKinds,
        CancellationToken cancellationToken)
        => WriteAsync(
            PackageLogLevel.Warning,
            "provider.response.unsupported_content",
            $"{providerName} returned unsupported response content: {string.Join(", ", contentKinds)}.",
            ElapsedMilliseconds,
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["content.kinds"] = string.Join(",", contentKinds),
                ["content.count"] = contentKinds.Count,
            },
            cancellationToken: cancellationToken);

    private ValueTask WriteAsync(
        PackageLogLevel level,
        string eventName,
        string? message = null,
        long? elapsedMilliseconds = null,
        IReadOnlyDictionary<string, object?>? attributes = null,
        CancellationToken cancellationToken = default)
        => context.LogProviderEventAsync(
            level,
            eventName,
            message ?? eventName,
            elapsedMilliseconds,
            attributes,
            cancellationToken: cancellationToken);
}
