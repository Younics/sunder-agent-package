using System.Net.Http;
using System.Net.Sockets;
using Sunder.Package.Agent.Contracts.Models;

namespace Sunder.Package.Agent.Services.BehaviorLoops;

internal static class AgentProviderResilience
{
    public const int MaxTransientRetryAttempts = 10;

    public static bool IsTransient(Exception exception, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return false;
        if (exception is AgentChatProviderException rawProviderException)
        {
            var providerException = AgentProviderFailureClassifier.Normalize(rawProviderException);
            if (AgentProviderFailureClassifier.IsRecoveryBlocked(providerException.ErrorCode)) return false;
            return AgentProviderFailureClassifier.IsTransient(providerException.FailureKind)
                || providerException.FailureKind == AgentChatProviderFailureKind.Unknown
                    && providerException.InnerException is { } inner && IsTransient(inner, cancellationToken);
        }

        if (AgentProviderFailureClassifier.RpcRecoveryBlock(exception) is not null
            || AgentProviderFailureClassifier.FindRejection(exception) is not null) return false;

        if (exception is HttpRequestException request)
        {
            return request.StatusCode is not { } status
                   || AgentProviderFailureClassifier.IsTransient(AgentProviderFailureClassifier.Classify(null, (int)status));
        }

        if (exception is IOException or SocketException or TimeoutException)
        {
            return true;
        }

        if (exception is TaskCanceledException or OperationCanceledException)
        {
            return !cancellationToken.IsCancellationRequested;
        }

        if (exception is AggregateException aggregate)
            return aggregate.InnerExceptions.Any(inner => IsTransient(inner, cancellationToken));
        var kind = AgentProviderFailureClassifier.Classify(exception.Message);
        if (AgentProviderFailureClassifier.IsTerminal(kind)) return false;
        return AgentProviderFailureClassifier.IsTransient(kind) || IsTransientByTypeName(exception)
            || exception.InnerException is not null && IsTransient(exception.InnerException, cancellationToken);
    }

    private static bool IsTransientByTypeName(Exception exception)
    {
        var typeName = exception.GetType().Name;
        return typeName.Contains("HttpIOException", StringComparison.OrdinalIgnoreCase)
               || typeName.Contains("SocketException", StringComparison.OrdinalIgnoreCase)
               || typeName.Contains("Timeout", StringComparison.OrdinalIgnoreCase)
               || typeName.Contains("Connection", StringComparison.OrdinalIgnoreCase);
    }
}

// One instance per logical step, shared across partial-response continuations.
// Merely receiving output must never replenish an exhausted recovery allowance.
internal sealed class AgentProviderRetryState(TimeProvider? timeProvider = null, Func<double>? random = null)
{
    internal TimeProvider Clock { get; } = timeProvider ?? TimeProvider.System;
    private int _retries;
    private int _timeouts;
    internal int RetryCount => _retries;

    internal AgentRunRetryState? TrySchedule(Exception error, bool continuation, CancellationToken token)
    {
        if (!AgentProviderResilience.IsTransient(error, token) || _retries >= AgentProviderResilience.MaxTransientRetryAttempts) return null;
        var provider = error is AgentChatProviderException value ? AgentProviderFailureClassifier.Normalize(value) : null;
        var kind = provider?.FailureKind ?? AgentProviderFailureClassifier.Classify(error.Message);
        if ((kind == AgentChatProviderFailureKind.Timeout || error is TimeoutException or OperationCanceledException) && ++_timeouts > 3) return null;
        var jitter = 0.8 + 0.4 * Math.Clamp((random ?? Random.Shared.NextDouble)(), 0, 1);
        var baseMs = Math.Min(2_000L << Math.Min(_retries, 3), 10_000L);
        var delayMs = Math.Max(Math.Round(baseMs * jitter), Math.Clamp(provider?.RetryAfterMilliseconds ?? 0, 0, 900_000));
        var reason = kind switch
        {
            AgentChatProviderFailureKind.Overloaded => "Servers overloaded",
            AgentChatProviderFailureKind.RateLimited => "Provider rate limit reached",
            AgentChatProviderFailureKind.Timeout => "Provider request timed out",
            _ => "Provider connection interrupted",
        };
        return new(++_retries + 1, Clock.GetUtcNow().AddMilliseconds(delayMs), reason, continuation);
    }
}

internal interface IAgentProviderRetrySink
{
    void ReportProviderRetry(AgentRunRetryState retry);
}
