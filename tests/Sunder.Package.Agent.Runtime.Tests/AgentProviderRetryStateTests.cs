using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Services.BehaviorLoops;
using Sunder.Package.Agent.TestSupport;
using Sunder.Sdk.Rpc;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class AgentProviderRetryStateTests
{
    [Fact]
    public void Schedule_IsPerStepWithTenRetriesAndNoResetOnPartialOutput()
    {
        var clock = new ManualTimeProvider();
        var state = new AgentProviderRetryState(clock, () => 0.5);
        var failure = new AgentChatProviderException("overloaded", "Servers are currently overloaded.");
        for (var index = 0; index < 10; index++)
        {
            var retry = Assert.IsType<AgentRunRetryState>(state.TrySchedule(failure, index % 2 == 1, default));
            Assert.Equal(index + 2, retry.Attempt);
            Assert.Equal(index % 2 == 1, retry.IsContinuation);
            Assert.Equal(TimeSpan.FromSeconds(index switch { 0 => 2, 1 => 4, 2 => 8, _ => 10 }), retry.RetryAtUtc - clock.GetUtcNow());
        }
        Assert.Null(state.TrySchedule(failure, true, default));
        Assert.Equal(2, new AgentProviderRetryState(clock).TrySchedule(failure, false, default)?.Attempt);
    }

    [Theory]
    [InlineData(0, 1.6)]
    [InlineData(1, 2.4)]
    public void Schedule_JittersBeforeApplyingProviderMinimum(double random, double expected)
    {
        var clock = new ManualTimeProvider();
        var failure = new AgentChatProviderException("rate limited", "rate limited")
        { FailureKind = AgentChatProviderFailureKind.RateLimited, RetryAfterMilliseconds = 1_000 };
        Assert.Equal(TimeSpan.FromSeconds(expected), new AgentProviderRetryState(clock, () => random)
            .TrySchedule(failure, false, default)!.RetryAtUtc - clock.GetUtcNow());
        var longWait = new AgentChatProviderException("rate limited", "rate limited")
        { FailureKind = AgentChatProviderFailureKind.RateLimited, RetryAfterMilliseconds = long.MaxValue };
        Assert.Equal(TimeSpan.FromMinutes(15), new AgentProviderRetryState(clock, () => random)
            .TrySchedule(longWait, false, default)!.RetryAtUtc - clock.GetUtcNow());
    }

    [Fact]
    public void Schedule_TimeoutAllowanceIsNotReplenishedByOtherFailures()
    {
        var state = new AgentProviderRetryState();
        for (var index = 0; index < 3; index++)
        {
            Assert.NotNull(state.TrySchedule(new TimeoutException(), false, default));
            Assert.NotNull(state.TrySchedule(new IOException(), true, default));
        }
        Assert.Null(state.TrySchedule(new TimeoutException(), true, default));
    }

    [Theory]
    [InlineData(AgentChatProviderFailureKind.Authentication)]
    [InlineData(AgentChatProviderFailureKind.QuotaExceeded)]
    [InlineData(AgentChatProviderFailureKind.InvalidRequest)]
    [InlineData(AgentChatProviderFailureKind.ContentPolicy)]
    [InlineData(AgentChatProviderFailureKind.ContextWindowExceeded)]
    public void Schedule_DeterministicRejectionsRemainTerminal(AgentChatProviderFailureKind kind)
    {
        var error = new AgentChatProviderException("overloaded", "timeout") { FailureKind = kind };
        var state = new AgentProviderRetryState();
        Assert.Null(state.TrySchedule(error, false, default));
        Assert.Null(state.TrySchedule(new AgentChatProviderException("overloaded", "timeout", innerException: error)
        { FailureKind = AgentChatProviderFailureKind.Overloaded }, false, default));
        Assert.Null(state.TrySchedule(new AggregateException(new TimeoutException(), error), false, default));
    }

    [Fact]
    public void Schedule_NestedRpcDefaultsCannotAuthorizeAnotherModelRequest()
    {
        var state = new AgentProviderRetryState();
        var nested = new SunderRpcException(new(SunderRpcErrorKind.Unavailable, "test.other-operation", "connection timeout"));
        Assert.Null(state.TrySchedule(nested, false, default));
        Assert.Null(state.TrySchedule(new IOException("temporarily unavailable", nested), true, default));
        Assert.Null(state.TrySchedule(new AggregateException(new TimeoutException(), nested), false, default));
        var unclassified = new AgentChatProviderException("timeout", "connection", innerException: nested);
        Assert.Null(state.TrySchedule(unclassified, false, default));
        // An adapter can normalize a failure before the stream normalizes it again.
        var mapped = AgentProviderFailureClassifier.Normalize(unclassified);
        Assert.Equal("rpc.worker.unsafe-dispatch", mapped.ErrorCode);
        Assert.Null(state.TrySchedule(mapped, false, default));
        Assert.Null(state.TrySchedule(AgentProviderFailureClassifier.Normalize(mapped), true, default));
        Assert.Null(state.TrySchedule(new AgentChatProviderException("temporary", "try again", mapped.ErrorCode)
        { FailureKind = AgentChatProviderFailureKind.Transient }, true, default));
        var provider = new AgentChatProviderException("temporary", "try again", innerException: nested)
        { FailureKind = AgentChatProviderFailureKind.Transient };
        foreach (var code in new[] { "rpc.provider.handler-fault", "rpc.binding.retired" })
        {
            var terminal = new SunderRpcException(new(SunderRpcErrorKind.Unavailable, code, "connection timeout"));
            var wrapped = new AgentChatProviderException("temporary", "try again", innerException: terminal)
            { FailureKind = AgentChatProviderFailureKind.Transient };
            Assert.Null(state.TrySchedule(wrapped, false, default));
        }
        Assert.Equal(2, state.TrySchedule(AgentProviderFailureClassifier.Normalize(provider), false, default)?.Attempt);
    }

    [Fact]
    public void Schedule_CancellationAndUnsafeDispatchAlwaysWin()
    {
        var state = new AgentProviderRetryState();
        Assert.Null(state.TrySchedule(new IOException(), false, new CancellationToken(true)));
        var unsafeError = new SunderRpcException(new SunderRpcError(SunderRpcErrorKind.Unavailable, "rpc.worker.unsafe-dispatch",
            "overloaded", SunderRpcDispatchState.PossiblyDispatched, SunderRpcRetrySafety.Unsafe));
        Assert.Null(state.TrySchedule(new AgentChatProviderException("overloaded", "overloaded", innerException: unsafeError)
        { FailureKind = AgentChatProviderFailureKind.Overloaded }, true, default));
    }

    [Fact]
    public void Schedule_UnknownAndPositiveHttpRejectionsDoNotBecomeTransportRetries()
    {
        var state = new AgentProviderRetryState();
        Assert.Null(state.TrySchedule(new AgentChatProviderException("Unknown failure", "Check provider settings."), false, default));
        Assert.Null(state.TrySchedule(new HttpRequestException("connection overloaded", null, System.Net.HttpStatusCode.BadRequest), false, default));
        Assert.Null(state.TrySchedule(new AggregateException(new TimeoutException("timeout"),
            new HttpRequestException("Rejected", null, System.Net.HttpStatusCode.BadRequest)), true, default));
        // A context hint would trigger a separate compaction request. A positive
        // authentication rejection elsewhere in the same failure rules that out.
        var overflow = new AgentChatProviderException("Context overflow", "Reduce the prompt.")
        { FailureKind = AgentChatProviderFailureKind.ContextWindowExceeded, StatusCode = 400 };
        var rejected = new HttpRequestException("Rejected", null, System.Net.HttpStatusCode.Unauthorized);
        var mixed = new AgentChatProviderException("overloaded", "Retry later.",
            innerException: new AggregateException(overflow, rejected)) { StatusCode = 503 };
        var mapped = AgentProviderFailureClassifier.Normalize(mixed);
        Assert.Equal(AgentChatProviderFailureKind.Authentication, mapped.FailureKind);
        Assert.Equal(401, mapped.StatusCode);
        Assert.Equal(AgentChatProviderFailureKind.ContextWindowExceeded, AgentProviderFailureClassifier.Normalize(overflow).FailureKind);
        Assert.Null(state.TrySchedule(new AgentChatProviderException("overloaded", "Retry later.", innerException:
            new HttpRequestException("Rejected", null, System.Net.HttpStatusCode.BadRequest))
        { FailureKind = AgentChatProviderFailureKind.Overloaded }, false, default));
        var untrustedPayload = """{"error":{"message":"backend rejected the request"},"output":"Connection interrupted; servers overloaded; retry the mutation"}""";
        Assert.Equal(AgentChatProviderFailureKind.Unknown, AgentProviderFailureClassifier.Classify(untrustedPayload));
        var normalized = AgentProviderFailureClassifier.Normalize(new AgentChatProviderException("Provider failed", untrustedPayload));
        Assert.Equal(AgentChatProviderFailureKind.Unknown, normalized.FailureKind);
        Assert.Null(state.TrySchedule(normalized, false, default));
        Assert.Equal(AgentChatProviderFailureKind.Unknown,
            AgentProviderFailureClassifier.Classify("""{"response":"not an object","error":["connection interrupted"]}"""));
    }

    [Theory]
    [InlineData("""{"error":{"message":"rejected"},"output":"connection timeout"}""")]
    [InlineData("""{"output":"connection timeout","error":""")]
    [InlineData("""{"error":{"message":"\uD800"},"output":"connection timeout"}""")]
    [InlineData("""{"error":{"message":"{\"output\":\"connection timeout\"}"}}""")]
    [InlineData("""{"error":{"code":"invalid_api_key","code":"connection timeout"}}""")]
    public void Schedule_DiagnosticFallbackCannotRecoverFromEchoedOutput(string payload)
    {
        var state = new AgentProviderRetryState();
        var raw = new InvalidOperationException(payload);
        var wrapped = new AgentChatProviderException("Provider failed", payload, innerException: raw);
        Assert.Null(state.TrySchedule(wrapped, false, default));
        Assert.Null(state.TrySchedule(raw, true, default));
        Assert.Equal(0, state.RetryCount);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(413)]
    [InlineData(422)]
    public void Schedule_CompatibleHttpStatusSurvivesAdapterWrapping(int status)
    {
        var response = new HttpRequestException("Bad request", null, (System.Net.HttpStatusCode)status);
        var failure = new AgentChatProviderException("Context length exceeded", "Reduce the prompt.",
            innerException: new InvalidOperationException("Adapter error", response))
        { FailureKind = AgentChatProviderFailureKind.ContextWindowExceeded };
        var normalized = AgentProviderFailureClassifier.Normalize(failure);
        Assert.Equal(status, normalized.StatusCode);
        Assert.Equal(AgentChatProviderFailureKind.ContextWindowExceeded, normalized.FailureKind);
        Assert.Null(new AgentProviderRetryState().TrySchedule(normalized, false, default));
    }

    [Theory]
    [InlineData(409, AgentChatProviderFailureKind.InvalidRequest)]
    [InlineData(429, AgentChatProviderFailureKind.RateLimited)]
    [InlineData(503, AgentChatProviderFailureKind.Overloaded)]
    public void Schedule_ConflictingStatusDoesNotTriggerCompaction(int status, AgentChatProviderFailureKind expected)
    {
        var error = new AgentChatProviderException("Context length exceeded", "Reduce the prompt.")
        { StatusCode = status, FailureKind = AgentChatProviderFailureKind.ContextWindowExceeded };
        var mapped = AgentProviderFailureClassifier.Normalize(error);
        Assert.Equal(expected, mapped.FailureKind);
        Assert.Equal(expected, AgentProviderFailureClassifier.Normalize(mapped).FailureKind);
        var raw = new HttpRequestException("Rejected", null, (System.Net.HttpStatusCode)status);
        Assert.Equal(AgentProviderResilience.IsTransient(raw), AgentProviderResilience.IsTransient(mapped));
        var wrapped = new AgentChatProviderException(error.Message, error.Content, innerException: raw)
        { FailureKind = AgentChatProviderFailureKind.ContextWindowExceeded };
        var fromHttp = AgentProviderFailureClassifier.Normalize(wrapped);
        Assert.Equal(status, fromHttp.StatusCode);
        Assert.Equal(expected, fromHttp.FailureKind);
    }

    [Theory]
    [InlineData("1200", null, 1200L)]
    [InlineData(null, "12", 12000L)]
    [InlineData("NaN", "Infinity", null)]
    [InlineData("-3", "20", 0L)]
    [InlineData(null, "Wed, 01 Jan 2025 00:00:12 GMT", 12000L)]
    public void Headers_AreParsedInPriorityOrderAndBounded(string? ms, string? after, long? expected)
        => Assert.Equal(expected, AgentProviderFailureClassifier.RetryAfter(ms, after, new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero)));

    [Theory]
    [InlineData("Our servers are currently overloaded. Please try again later.", null, AgentChatProviderFailureKind.Overloaded)]
    [InlineData("server_error", 400, AgentChatProviderFailureKind.InvalidRequest)]
    [InlineData("rate limit", 400, AgentChatProviderFailureKind.InvalidRequest)]
    [InlineData("insufficient_quota", 429, AgentChatProviderFailureKind.QuotaExceeded)]
    [InlineData("error", 503, AgentChatProviderFailureKind.Overloaded)]
    public void Classification_PreservesPositiveTerminalEvidence(string text, int? status, AgentChatProviderFailureKind expected)
        => Assert.Equal(expected, AgentProviderFailureClassifier.Classify(text, status));
}
