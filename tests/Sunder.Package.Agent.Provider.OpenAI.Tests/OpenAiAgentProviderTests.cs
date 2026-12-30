using System.Text;
using System.Text.Json;
using System.Net;
using System.ClientModel;
using System.ClientModel.Primitives;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenAI.Responses;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Provider.OpenAI.Auth;
using Sunder.Package.Agent.Provider.OpenAI.Transport;
using Sunder.Package.Agent.Provider.Shared;
using Sunder.Package.Agent.Provider.TestSupport;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Storage;
using Xunit;
using Wire = Sunder.Generated.Packages.Younics_Ai_Agent_Models;

namespace Sunder.Package.Agent.Provider.OpenAI.Tests;

#pragma warning disable OPENAI001, SCME0001

public sealed partial class OpenAiAgentProviderTests
{
    [Fact]
    public void AgentChatProviderException_ExistingConstructorDefaultsFailureKindToUnknown()
    {
        var exception = new AgentChatProviderException("diagnostic", "content", "code");

        Assert.Equal("content", exception.Content);
        Assert.Equal("code", exception.ErrorCode);
        Assert.Equal(AgentChatProviderFailureKind.Unknown, exception.FailureKind);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "server_error", AgentChatProviderFailureKind.Overloaded)]
    [InlineData(HttpStatusCode.Unauthorized, "context_length_exceeded", AgentChatProviderFailureKind.Authentication)]
    public async Task ApiKeyFailure_UsesOneSdkAttemptAndPreservesStatusAndRetryHeaders(
        HttpStatusCode status, string type, AgentChatProviderFailureKind kind)
    {
        var handler = new CapturingHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(status)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { error = new { type, message = "Our servers are currently overloaded. Private echo." } })),
            };
            response.Headers.TryAddWithoutValidation("retry-after-ms", "12000");
            response.Headers.TryAddWithoutValidation("retry-after", "30");
            return response;
        });
        using var http = new HttpClient(handler);
        var options = OpenAiAgentProvider.CreateChatClientOptions();
        options.Transport = new HttpClientPipelineTransport(http);
        var sdk = new global::OpenAI.OpenAIClient(new ApiKeyCredential("fixed-test-key"), options);
        using var client = new OpenAiModelOptionsChatClient(sdk.GetResponsesClient().AsIChatClient("gpt-6.1"));
        var error = await Assert.ThrowsAsync<AgentChatProviderException>(() => DrainAsync(client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "Test overload")])));
        Assert.Single(handler.Requests);
        Assert.Equal(kind, error.FailureKind);
        Assert.Equal((int)status, error.StatusCode);
        Assert.Equal(12_000, error.RetryAfterMilliseconds);
        Assert.DoesNotContain("Private echo", error.Content);
        Assert.DoesNotContain("Private echo", error.ToString());
    }

    [Theory]
    [InlineData("disconnect", "openai-connection-interrupted", AgentChatProviderFailureKind.Transient, null)]
    [InlineData("private-context", "openai-connection-interrupted", AgentChatProviderFailureKind.Transient, null)]
    [InlineData("handler", "rpc.worker.unsafe-dispatch", AgentChatProviderFailureKind.Transient, null)]
    [InlineData("rejection", "openai-request-rejected", AgentChatProviderFailureKind.Authentication, 401)]
    public async Task ApiKeyDisconnect_UsesOneSdkAttemptAndPreservesDispatchUncertainty(
        string cause, string code, AgentChatProviderFailureKind kind, int? status)
    {
        Exception? nested = cause switch
        {
            "handler" => new SunderRpcException(new(SunderRpcErrorKind.Unavailable, "rpc.provider.handler-fault",
                "private failure", SunderRpcDispatchState.PossiblyDispatched, SunderRpcRetrySafety.Unsafe)),
            "rejection" => new HttpRequestException("private failure", null, HttpStatusCode.Unauthorized),
            _ => null,
        };
        var address = cause == "private-context" ? "private upstream address/context_length_exceeded" : "private upstream address";
        var handler = new CapturingHttpMessageHandler(_ => throw new HttpRequestException(
            HttpRequestError.ConnectionError, address, nested));
        using var http = new HttpClient(handler);
        var options = OpenAiAgentProvider.CreateChatClientOptions();
        options.Transport = new HttpClientPipelineTransport(http);
        var sdk = new global::OpenAI.OpenAIClient(new ApiKeyCredential("fixed-test-key"), options);
        using var client = new OpenAiModelOptionsChatClient(sdk.GetResponsesClient().AsIChatClient("gpt-6.1"));
        var error = await Assert.ThrowsAsync<AgentChatProviderException>(() => DrainAsync(client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "Test disconnect")])));

        Assert.Single(handler.Requests);
        Assert.Equal(code, error.ErrorCode);
        Assert.Equal(kind, error.FailureKind);
        Assert.Equal(status, error.StatusCode);
        Assert.DoesNotContain("private", error.Content);
        Assert.DoesNotContain("private upstream address", error.ToString());
        Assert.DoesNotContain("private failure", error.ToString());
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task CodexOversizedErrorBodyCannotTriggerCompaction()
    {
        var body = """{"error":{"code":"context_length_exceeded"}}""" + new string(' ', CodexOAuthClient.MaximumTokenResponseBytes);
        var error = await SendCodexFailureAsync(body);
        Assert.Equal(400, error.StatusCode);
        Assert.Equal(AgentChatProviderFailureKind.InvalidRequest, error.FailureKind);
    }

    [Fact]
    public async Task CodexUnreadableRateLimit_PreservesMinimumRetryTiming()
    {
        var body = new string('x', CodexOAuthClient.MaximumTokenResponseBytes + 1);
        var error = await SendCodexFailureAsync(body, HttpStatusCode.TooManyRequests, "12");
        Assert.Equal(AgentChatProviderFailureKind.RateLimited, error.FailureKind);
        Assert.Equal(429, error.StatusCode);
        Assert.Equal(12_000, error.RetryAfterMilliseconds);
    }

    [Fact]
    public async Task CodexOverload_PreservesStatusAndMinimumRetryTiming()
    {
        var error = await SendCodexFailureAsync("""{"error":{"type":"server_error","message":"Servers overloaded"}}""",
            HttpStatusCode.ServiceUnavailable, "12");
        Assert.Equal(AgentChatProviderFailureKind.Overloaded, error.FailureKind);
        Assert.Equal(503, error.StatusCode);
        Assert.Equal(12_000, error.RetryAfterMilliseconds);
    }

    [Theory]
    [InlineData(400, """{"error":{"param":"previous_response_id","message":"Invalid reference"}}""", 2)]
    [InlineData(404, """{"error":{"code":"previous_response_not_found"}}""", 2)]
    [InlineData(409, """{"error":{"code":"previous_response_not_found"}}""", 2)]
    [InlineData(409, """{"error":{"message":"Conflicting request"},"output":"previous_response_id"}""", 1)]
    [InlineData(400, """{"error":{"message":"Invalid tool"},"output":"previous_response_id"}""", 1)]
    [InlineData(400, """{"error":{"param":{},"message":[]},"output":"previous_response_id"}""", 1)]
    [InlineData(400, """{"error":{"param":"previous_response_id","type":"authentication_error"}}""", 1)]
    [InlineData(400, """{"error":{"param":"previous_response_id","type":[]}}""", 1)]
    [InlineData(400, """{"error":{"param":"model","code":"previous_response_not_found"}}""", 1)]
    [InlineData(400, """{"error":{"code":"invalid_api_key","code":"previous_response_not_found"}}""", 1)]
    [InlineData(403, """{"error":{"code":"token_expired"}}""", 2)]
    [InlineData(403, """{"error":{"type":"authentication_error","code":"insufficient_quota"}}""", 1)]
    [InlineData(403, """{"error":{"type":"authentication_error","code":{}}}""", 1)]
    [InlineData(403, """{"error":{"message":"Token count exceeded for this plan."}}""", 1)]
    [InlineData(403, """{"error":{"message":"Access denied"},"output":"token_expired"}""", 1)]
    public async Task CodexFallback_RequiresEvidenceFromTheRejectedRequest(int status, string body, int attempts)
    {
        var current = new OpenAiCodexSession("new-access", "refresh", DateTimeOffset.UtcNow.AddHours(1), "account");
        using var auth = new CodexConnectedAuthStrategy(new TestPackageContext(
            new Dictionary<string, string> { ["auth.mode"] = OpenAiAuthMode.CodexConnected },
            new Dictionary<string, string> { ["auth.codex.session"] = JsonSerializer.Serialize(new CodexSessionDocument(
                CodexSessionStore.DocumentSchemaId, CodexSessionStore.DocumentSchemaVersion, current)) }));
        var handler = new CapturingHttpMessageHandler(_ => new HttpResponseMessage((HttpStatusCode)status)
            { Content = new StringContent(body) });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://chatgpt.com/backend-api/") };
        using var transport = new CodexConnectedTransport(auth, http);
        var context = new AgentChatClientContext("openai", "openai/gpt-5.5");
        var options = new ChatOptions { ConversationId = "conversation" };
        var first = new ChatMessage(ChatRole.User, "First.");
        var previous = CodexResponsesRequestBuilder.Build(context, [first], options, toolAware: false);
        var store = new CodexResponseContinuationStore();
        store.Save(new("conversation", previous.ShapeFingerprint, "previous", previous.ConversationItemFingerprints));

        var failure = await Assert.ThrowsAsync<AgentChatProviderException>(() => DrainAsync(transport.StreamResponseAsync(
            current with { AccessToken = "old-access" }, context, [first, new(ChatRole.User, "Second.")],
            options, store, "response-id", "message-id")));

        Assert.DoesNotContain(body, failure.Content);
        Assert.DoesNotContain(body, failure.ToString());
        Assert.Contains("previous_response_id", handler.Requests[0].Body);
        Assert.Equal(attempts, handler.Requests.Count);
        if (status == 409) Assert.Equal(AgentChatProviderFailureKind.InvalidRequest, failure.FailureKind);
        if (attempts == 2 && status == 403)
            Assert.Equal("Bearer new-access", handler.Requests[1].Headers["Authorization"]);
        Assert.Equal(attempts == 1 || status == 403, store.Get("conversation") is not null);
        if (attempts == 2 && status != 403)
            Assert.DoesNotContain("previous_response_id", handler.Requests[1].Body);
    }

    [Fact]
    public async Task CodexReadFailure_RetainsRejectionWhenResponseHeadersSuggestRetry()
    {
        var read = Task.FromException<string>(new HttpRequestException("private failure", null, HttpStatusCode.Unauthorized));
        var error = await Assert.ThrowsAsync<AgentChatProviderException>(() =>
            OpenAiExceptionMapper.ReadTransportAsync(read, default, "codex-timeout", HttpStatusCode.ServiceUnavailable));
        Assert.Equal(AgentChatProviderFailureKind.Authentication, error.FailureKind);
        Assert.Equal(503, error.StatusCode);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("private failure", error.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenAiModelOptionsChatClient_ClassifiesApiContextWindowFailures(bool streaming)
    {
        var client = new OpenAiModelOptionsChatClient(new ThrowingChatClient(
            new InvalidOperationException(
                "context_length_exceeded: Your input exceeds the context window of this model.")));

        var exception = streaming
            ? await Assert.ThrowsAsync<AgentChatProviderException>(() => DrainAsync(
                client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Continue.")])))
            : await Assert.ThrowsAsync<AgentChatProviderException>(() => client.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "Continue.")]));

        Assert.Equal(AgentChatProviderFailureKind.ContextWindowExceeded, exception.FailureKind);
        Assert.Equal("openai-context-window-exceeded", exception.ErrorCode);
    }

    [Fact]
    public void ExceptionMapper_SatisfiesCommonFailureConformance()
        => ProviderConformanceHarness.VerifyFailureClassification(new ProviderFailureConformanceAdapter(
            "OpenAI",
            exception =>
            {
                var error = OpenAiExceptionMapper.MapRequest(exception);
                return (error.FailureKind == AgentChatProviderFailureKind.ContextWindowExceeded, error.ErrorCode, error.Content + error);
            }));

    [Fact]
    public async Task Readiness_SatisfiesCommonLifecycleConformance()
    {
        var packageContext = new TestPackageContext(
            new Dictionary<string, string> { [OpenAiAuthMode.ConfigurationKey] = OpenAiAuthMode.ApiKey },
            new Dictionary<string, string>());
        var provider = CreateProvider(packageContext);
        var transitions = new List<string>
        {
            (await provider.GetReadinessAsync()).Status.ToString(),
        };

        await packageContext.Secrets.SetSecretAsync(
            OpenAiProviderConfiguration.ApiKeySecretKey,
            "sk-test");
        transitions.Add((await provider.GetReadinessAsync()).Status.ToString());

        ProviderConformanceHarness.VerifyReadinessTransitions("OpenAI", transitions);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OpenAiModelOptionsChatClient_ClassifiesReturnedContextWindowFailures(
        bool streaming,
        bool metadataOnly)
    {
        const string failure = "context_length_exceeded: Input exceeds the model context window.";
        var response = new ChatResponse();
        var update = new ChatResponseUpdate();
        if (metadataOnly)
        {
            response.AdditionalProperties = new AdditionalPropertiesDictionary { ["Error"] = failure };
            update.AdditionalProperties = new AdditionalPropertiesDictionary { ["response.failed"] = failure };
        }
        else
        {
            var error = new ErrorContent(failure) { ErrorCode = "context_length_exceeded" };
            response.Messages.Add(new ChatMessage(ChatRole.Assistant, [error]));
            update.Contents.Add(error);
        }

        var client = new OpenAiModelOptionsChatClient(new ReturningChatClient(response, update));

        var exception = streaming
            ? await Assert.ThrowsAsync<AgentChatProviderException>(() => DrainAsync(
                client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Continue.")])))
            : await Assert.ThrowsAsync<AgentChatProviderException>(() => client.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "Continue.")]));

        Assert.Equal(AgentChatProviderFailureKind.ContextWindowExceeded, exception.FailureKind);
        Assert.Equal("openai-context-window-exceeded", exception.ErrorCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenAiModelOptionsChatClient_KeepsRejectionCodeBesideStructuredMessage(bool streaming)
    {
        var error = new ErrorContent("""{"message":"context_length_exceeded","output":"private echo"}""")
            { ErrorCode = "invalid_api_key" };
        var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, [error]));
        var update = new ChatResponseUpdate { Contents = [error] };
        using var client = new OpenAiModelOptionsChatClient(new ReturningChatClient(response, update));
        var failure = streaming
            ? await Assert.ThrowsAsync<AgentChatProviderException>(() => DrainAsync(
                client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Continue.")])))
            : await Assert.ThrowsAsync<AgentChatProviderException>(() => client.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "Continue.")]));
        Assert.Equal(AgentChatProviderFailureKind.Authentication, failure.FailureKind);
        Assert.DoesNotContain("private echo", failure.Content);
        Assert.DoesNotContain("private echo", failure.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenAiModelOptionsChatClient_SurfacesUnrelatedReturnedErrors(bool streaming)
    {
        const string failure = "insufficient_quota: You exceeded your current quota.";
        var response = new ChatResponse
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["Error"] = failure },
        };
        var update = new ChatResponseUpdate
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["response.failed"] = failure },
        };
        var client = new OpenAiModelOptionsChatClient(new ReturningChatClient(response, update));

        var exception = streaming
            ? await Assert.ThrowsAsync<AgentChatProviderException>(() => DrainAsync(
                client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Continue.")])))
            : await Assert.ThrowsAsync<AgentChatProviderException>(() => client.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "Continue.")]));

        Assert.Equal(AgentChatProviderFailureKind.QuotaExceeded, exception.FailureKind);
        Assert.Equal("openai-response-failed", exception.ErrorCode);
        ProviderConformanceHarness.VerifyPrematureEof("OpenAI", exception.ErrorCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenAiModelOptionsChatClient_NormalizesOutputLimitForContinuation(bool streaming)
    {
        const string reason = "max_output_tokens";
        var response = new ChatResponse
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["response.incomplete"] = reason },
        };
        var update = new ChatResponseUpdate
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["response.incomplete"] = reason },
        };
        var client = new OpenAiModelOptionsChatClient(new ReturningChatClient(response, update));

        if (streaming)
        {
            await foreach (var item in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Continue.")]))
                Assert.Equal(ChatFinishReason.Length, item.FinishReason);
        }
        else
            Assert.Equal(ChatFinishReason.Length, (await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Continue.")])).FinishReason);
    }

    [Theory]
    [InlineData("OpenAI returned HTTP 400: bad request")]
    [InlineData("Response incomplete because max_output_tokens was reached")]
    [InlineData("The output length limit was reached")]
    [InlineData("Output token count exceeds the context window")]
    [InlineData("You exceeded your current quota")]
    [InlineData("Context window quota exceeded")]
    [InlineData("Request too large")]
    [InlineData("Request too large for the context window")]
    [InlineData("{\"error\":{\"message\":\"backend failed\"},\"output\":\"context_length_exceeded was mentioned by the user\"}")]
    [InlineData("\"{\\\"error\\\":{\\\"message\\\":\\\"backend failed\\\"},\\\"output\\\":\\\"context_length_exceeded was mentioned by the user\\\"}\"")]
    public void OpenAiExceptionMapper_DoesNotClassifyAmbiguousFailures(string message)
    {
        Assert.NotEqual(AgentChatProviderFailureKind.ContextWindowExceeded,
            OpenAiExceptionMapper.MapRequest(new InvalidOperationException(message)).FailureKind);
    }

    [Fact]
    public void OpenAiExceptionMapper_FailsClosedForOverDepthStructuredErrorWrapper()
    {
        const string payload = "{\"error\":{\"message\":\"backend failed\"},\"output\":\"context_length_exceeded was mentioned by the user\"}";
        var wrapped = JsonSerializer.Serialize(
            JsonSerializer.Serialize(
                JsonSerializer.Serialize(payload)));

        Assert.NotEqual(AgentChatProviderFailureKind.ContextWindowExceeded,
            OpenAiExceptionMapper.MapRequest(new InvalidOperationException(wrapped)).FailureKind);
    }

    [Fact]
    public async Task CreateChatClientAsync_ApiKeyMode_UsesResponsesOptionsWrapperEvenWhenCodexSessionExists()
    {
        var packageContext = new TestPackageContext(
            new Dictionary<string, string>
            {
                ["auth.mode"] = OpenAiAuthMode.ApiKey,
            },
            new Dictionary<string, string>
            {
                ["auth.apiKey"] = "sk-test",
                ["auth.codex.session"] = JsonSerializer.Serialize(new CodexSessionDocument(
                    CodexSessionStore.DocumentSchemaId, CodexSessionStore.DocumentSchemaVersion, new OpenAiCodexSession(
                    "access-token",
                    "refresh-token",
                    DateTimeOffset.UtcNow.AddHours(1),
                    "account-id"))),
            });
        var provider = CreateProvider(packageContext);

        var client = await provider.CreateChatClientAsync(new AgentChatClientContext("openai", "openai/gpt-5.5"));

        Assert.Contains("OpenAiModelOptionsChatClient", client.GetType().FullName, StringComparison.Ordinal);
        Assert.NotNull(client.GetService(typeof(Microsoft.Extensions.AI.ChatClientMetadata)));
    }

    [Fact]
    public async Task ListModelsAsync_ExposesGpt56ModesWithoutSyntheticModelRows()
    {
        var provider = CreateProvider(new TestPackageContext(
            new Dictionary<string, string> { ["auth.mode"] = OpenAiAuthMode.ApiKey },
            new Dictionary<string, string> { ["auth.apiKey"] = "sk-test" }));

        var models = await provider.ListModelsAsync();

        var sol = models.Single(model => model.ModelId == "openai/gpt-5.6-sol");
        Assert.Contains(sol.SpeedOptions ?? [], option => option.SpeedOptionId == "fast");
        Assert.Contains(sol.ModeOptions ?? [], option => option.ModeOptionId == "pro" && !option.DisablesReasoning);
        Assert.Equal(new DateOnly(2026, 7, 9), sol.ReleaseDate);
        Assert.All(models.Where(model => model.ModelId != "openai/codex-mini-latest"), model => Assert.NotNull(model.ReleaseDate));
        Assert.Null(models.Single(model => model.ModelId == "openai/codex-mini-latest").ReleaseDate);
        Assert.Contains(models, model => model.ModelId == "openai/gpt-5.6");
        Assert.DoesNotContain(models, model => model.ModelId == "openai/gpt-5.6-sol-fast");
        Assert.DoesNotContain(models, model => model.ModelId == "openai/gpt-5.6-sol-pro");
    }

    [Fact]
    public async Task ListModelsAsync_CodexMode_UsesCodexContextLimitsAndSolRecommendation()
    {
        var context = new TestPackageContext(
            new Dictionary<string, string> { ["auth.mode"] = OpenAiAuthMode.CodexConnected },
            new Dictionary<string, string>());
        var provider = CreateProvider(context);
        Assert.Empty(await provider.ListModelsAsync());
        await new CodexSessionStore(context.Secrets).SaveAsync(
            new("legacy-access", "legacy-refresh", DateTimeOffset.UtcNow.AddHours(1), "legacy-account"));

        var models = await provider.ListModelsAsync();

        var sol = models.Single(model => model.ModelId == "openai/gpt-5.6-sol");
        var luna = models.Single(model => model.ModelId == "openai/gpt-5.6-luna");
        Assert.True(sol.IsRecommended);
        Assert.False(luna.IsRecommended);
        Assert.Equal(500000, sol.ContextWindow);
        Assert.Equal(128000, sol.MaxOutputTokens);
        Assert.Equal(500000, luna.ContextWindow);
        Assert.Equal(128000, luna.MaxOutputTokens);
        Assert.DoesNotContain(models, model => model.ModelId == "openai/gpt-5.6");
    }

    [Fact]
    public async Task CodexConnectedTransport_Gpt56Luna_UsesStableResponsesLiteSessionContract()
    {
        var packageContext = new TestPackageContext(
            new Dictionary<string, string> { ["auth.mode"] = OpenAiAuthMode.CodexConnected },
            new Dictionary<string, string>());
        using var auth = new CodexConnectedAuthStrategy(packageContext);
        var handler = new CapturingHttpMessageHandler(_ => CreateCompletedResponse());
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://chatgpt.com/backend-api/") };
        var transport = new CodexConnectedTransport(auth, client);
        var continuationStore = new CodexResponseContinuationStore();
        var firstSessionId = Guid.NewGuid().ToString("N");
        var secondSessionId = Guid.NewGuid().ToString("N");

        await SendAsync(firstSessionId);
        await SendAsync(firstSessionId);
        await SendAsync(secondSessionId);

        Assert.Equal(3, handler.Requests.Count);
        var firstProviderSessionId = AssertResponsesLiteRequest(handler.Requests[0]);
        var repeatedProviderSessionId = AssertResponsesLiteRequest(handler.Requests[1]);
        var secondProviderSessionId = AssertResponsesLiteRequest(handler.Requests[2]);
        Assert.Equal(firstProviderSessionId, repeatedProviderSessionId);
        Assert.NotEqual(firstProviderSessionId, secondProviderSessionId);

        async Task SendAsync(string conversationId)
            => await DrainAsync(transport.StreamResponseAsync(
                new OpenAiCodexSession("access-token", "refresh-token", DateTimeOffset.UtcNow.AddHours(1), "account-id"),
                new AgentChatClientContext("openai", "openai/gpt-5.6-luna"),
                [new ChatMessage(ChatRole.User, "Hello")],
                new ChatOptions { ConversationId = conversationId },
                continuationStore,
                "response-id",
                "message-id"));

        static string AssertResponsesLiteRequest(CapturedHttpRequest request)
        {
            Assert.Equal("https://chatgpt.com/backend-api/codex/responses", request.Uri.ToString());
            Assert.Equal("sunder", request.Headers["originator"]);
            Assert.Equal("0.144.0", request.Headers["version"]);
            Assert.StartsWith("sunder/", request.Headers["User-Agent"], StringComparison.Ordinal);
            Assert.Equal("true", request.Headers["x-openai-internal-codex-responses-lite"]);
            Assert.DoesNotContain("session_id", request.Headers.Keys, StringComparer.OrdinalIgnoreCase);

            var providerSessionId = request.Headers["session-id"];
            Assert.True(Guid.TryParse(providerSessionId, out var parsedSessionId));
            Assert.Equal(7, parsedSessionId.Version);
            Assert.Equal(providerSessionId, request.Headers["thread-id"]);
            Assert.Equal(providerSessionId, request.Headers["x-client-request-id"]);
            Assert.Equal(providerSessionId, request.Headers["x-session-affinity"]);

            using var body = JsonDocument.Parse(request.Body);
            Assert.Equal("gpt-5.6-luna", body.RootElement.GetProperty("model").GetString());
            Assert.Equal(providerSessionId, body.RootElement.GetProperty("prompt_cache_key").GetString());
            Assert.False(body.RootElement.TryGetProperty("previous_response_id", out _));
            return providerSessionId;
        }
    }

    [Fact]
    public async Task CodexChatClient_ProviderCancellationSatisfiesCommonTimeoutConformance()
    {
        var packageContext = new TestPackageContext(
            new Dictionary<string, string> { [OpenAiAuthMode.ConfigurationKey] = OpenAiAuthMode.CodexConnected },
            new Dictionary<string, string>());
        using var auth = new CodexConnectedAuthStrategy(packageContext);
        var handler = new CapturingHttpMessageHandler(_ =>
            throw new OperationCanceledException("The provider canceled the request."));
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://chatgpt.com/backend-api/") };
        var transport = new CodexConnectedTransport(auth, httpClient);
        using var client = new OpenAiCodexChatClient(
            new AgentChatClientContext("openai", "openai/gpt-5.5"),
            "OpenAI",
            transport,
            new CodexResponseContinuationStore(),
            new OpenAiCodexSession(
                "access-token",
                "refresh-token",
                DateTimeOffset.UtcNow.AddHours(1),
                "account-id"));

        var exception = await Assert.ThrowsAsync<AgentChatProviderException>(() => DrainAsync(
            client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Wait.")])));

        Assert.Equal("codex-timeout", exception.ErrorCode);
        ProviderConformanceHarness.VerifyProviderTimeout("OpenAI", exception.ErrorCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CodexConnectionDropIsDeliveredAsARetryableChatEvent(bool afterText)
    {
        using var auth = new CodexConnectedAuthStrategy(new TestPackageContext(new Dictionary<string, string>(), new Dictionary<string, string>()));
        using var http = new HttpClient(new CapturingHttpMessageHandler(_ => afterText
            ? new(HttpStatusCode.OK) { Content = new StreamContent(new DisconnectingStream()) }
            : throw new HttpRequestException(HttpRequestError.NameResolutionError, "private upstream address")))
            { BaseAddress = new Uri("https://chatgpt.com/backend-api/") };
        using var transport = new CodexConnectedTransport(auth, http);
        var request = new Wire.AgentChatStreamRequest
        {
            ProviderId = "openai", ModelId = "openai/gpt-5.5", Messages = [],
            Options = new()
            {
                Instructions = null, ConversationId = null, ModelId = null, Temperature = null, MaxOutputTokens = null,
                TopP = null, TopK = null, FrequencyPenalty = null, PresencePenalty = null, Seed = null,
                AllowMultipleToolCalls = null, ReasoningEffort = null, Tools = [], AdditionalProperties = null, ContinuationHandle = null,
            },
        };
        var stream = ProviderChatStream.ReadAsync((context, _) =>
            ValueTask.FromResult<IChatClient>(new OpenAiCodexChatClient(context, "OpenAI", transport, new(),
                new("access", "refresh", DateTimeOffset.UtcNow.AddHours(1), "account"))), request, default);
        var events = await stream.ToListAsync();
        var error = Assert.IsType<Wire.AgentChatErrorEvent>(events[^1]);
        Assert.Equal("openai-connection-interrupted", error.ErrorCode);
        Assert.Equal("Transient", error.ErrorFailureKind.ToString());
        Assert.DoesNotContain("private", error.ErrorContent);
        Assert.Equal(afterText, events.OfType<Wire.AgentChatUpdateEvent>()
            .Any(update => update.ContentItems?.Any(item => item.Text == "Hello") == true));
    }

    private sealed class DisconnectingStream(Exception? cause = null) : MemoryStream(
        Encoding.UTF8.GetBytes("data: {\"type\":\"response.output_text.delta\",\"delta\":\"Hello\"}\n"))
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
            => Position == Length ? ValueTask.FromException<int>(new IOException("private socket detail", cause)) : base.ReadAsync(buffer, token);
    }

    [Fact]
    public async Task RealProviderAdapter_SatisfiesUnifiedConformanceContract()
        => await ProviderConformanceHarness.VerifyAsync(new ProviderConformanceAdapter(
            "OpenAI",
            () =>
            {
                ExceptionMapper_SatisfiesCommonFailureConformance();
                return Task.CompletedTask;
            },
            () => OpenAiModelOptionsChatClient_SurfacesUnrelatedReturnedErrors(streaming: true),
            () => new AgentChatClientContextLoggingTests().LogProviderEventAsync_PropagatesAsynchronousCancellation(),
            CodexChatClient_ProviderCancellationSatisfiesCommonTimeoutConformance,
            Readiness_SatisfiesCommonLifecycleConformance,
            () => new CodexResponsesStreamParserTests().ParseAsync_PreservesCommonMixedTextAndToolOrdering(),
            () => new AgentChatClientContextLoggingTests().ProviderStreamTelemetry_SatisfiesCommonLifecycleAndRedactionConformance()));

    [Fact]
    public async Task CodexResponseContinuationStore_DeleteSessionAsync_ClearsResponsesLiteSessionId()
    {
        var store = new CodexResponseContinuationStore();
        var sessionId = Guid.NewGuid();
        var conversationId = sessionId.ToString("N");

        var first = store.GetOrCreateResponsesLiteSessionId(conversationId);
        Assert.Equal(first, store.GetOrCreateResponsesLiteSessionId(conversationId));

        await store.DeleteSessionAsync(sessionId);

        Assert.NotEqual(first, store.GetOrCreateResponsesLiteSessionId(conversationId));
    }

    [Fact]
    public async Task CodexConnectedTransport_Gpt56Luna_RequiresConversationId()
    {
        var packageContext = new TestPackageContext(
            new Dictionary<string, string> { ["auth.mode"] = OpenAiAuthMode.CodexConnected },
            new Dictionary<string, string>());
        using var auth = new CodexConnectedAuthStrategy(packageContext);
        var handler = new CapturingHttpMessageHandler(_ => CreateCompletedResponse());
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://chatgpt.com/backend-api/") };
        var transport = new CodexConnectedTransport(auth, client);

        var exception = await Assert.ThrowsAsync<AgentChatProviderException>(() => DrainAsync(transport.StreamResponseAsync(
            new OpenAiCodexSession("access-token", "refresh-token", DateTimeOffset.UtcNow.AddHours(1), "account-id"),
            new AgentChatClientContext("openai", "openai/gpt-5.6-luna"),
            [new ChatMessage(ChatRole.User, "Hello")],
            new ChatOptions(),
            new CodexResponseContinuationStore(),
            "response-id",
            "message-id")));

        Assert.Equal("openai-responses-lite-session-required", exception.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task CodexConnectedTransport_ModelNotFound_IsClassifiedWithoutToolFailureLabel()
    {
        var packageContext = new TestPackageContext(
            new Dictionary<string, string> { ["auth.mode"] = OpenAiAuthMode.CodexConnected },
            new Dictionary<string, string>());
        using var auth = new CodexConnectedAuthStrategy(packageContext);
        var handler = new CapturingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("""{"error":{"message":"Model not found gpt-5.6-luna","type":"invalid_request_error","param":"model","code":null}}"""),
        });
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://chatgpt.com/backend-api/") };
        var transport = new CodexConnectedTransport(auth, client);

        var exception = await Assert.ThrowsAsync<AgentChatProviderException>(() => DrainAsync(transport.StreamResponseAsync(
            new OpenAiCodexSession("access-token", "refresh-token", DateTimeOffset.UtcNow.AddHours(1), "account-id"),
            new AgentChatClientContext("openai", "openai/gpt-5.6-luna"),
            [new ChatMessage(ChatRole.User, "Hello")],
            new ChatOptions { ConversationId = "session-123" },
            new CodexResponseContinuationStore(),
            "response-id",
            "message-id")));

        Assert.Equal("openai-model-unavailable", exception.ErrorCode);
        Assert.Contains("### OpenAI model unavailable", exception.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("tool request failed", exception.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(AgentChatProviderFailureKind.InvalidRequest, exception.FailureKind);
        Assert.Equal(404, exception.StatusCode);
    }

    [Theory]
    [InlineData(
        "{\"error\":{\"code\":\"context_length_exceeded\",\"message\":\"The prompt is too long.\"}}",
        AgentChatProviderFailureKind.ContextWindowExceeded)]
    [InlineData(
        "{\"detail\":\"Your input exceeds the context window of this model. Please adjust your input and try again.\"}",
        AgentChatProviderFailureKind.ContextWindowExceeded)]
    [InlineData("{\"error\":{\"message\":\"bad request\"}}", AgentChatProviderFailureKind.InvalidRequest)]
    [InlineData("{\"error\":{\"message\":\"max_output_tokens is too large\"}}", AgentChatProviderFailureKind.InvalidRequest)]
    [InlineData("{\"error\":{\"code\":\"insufficient_quota\",\"message\":\"quota exceeded\"}}", AgentChatProviderFailureKind.QuotaExceeded)]
    [InlineData("""{"error":{"code":"insufficient_quota","param":"model"}}""", AgentChatProviderFailureKind.QuotaExceeded)]
    [InlineData("{\"error\":{\"message\":\"request too large\"}}", AgentChatProviderFailureKind.InvalidRequest)]
    [InlineData(
        "{\"error\":{\"message\":\"backend failed\"},\"output\":\"context_length_exceeded was mentioned by the user\"}",
        AgentChatProviderFailureKind.InvalidRequest)]
    public async Task CodexConnectedTransport_ClassifiesFailuresWithoutFalseContextOverflow(
        string responseContent,
        AgentChatProviderFailureKind expectedKind)
    {
        var exception = await SendCodexFailureAsync(responseContent);

        Assert.Equal(expectedKind, exception.FailureKind);
    }

    [Fact]
    public async Task OpenAiModelOptionsChatClient_MapsFastAndProToRawResponsesOptions()
    {
        var inner = new CapturingChatClient();
        var client = new OpenAiModelOptionsChatClient(inner);
        var options = new ChatOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [AgentChatModelOptionKeys.SpeedOptionId] = "fast",
                [AgentChatModelOptionKeys.ModeOptionId] = "pro",
            },
            Reasoning = new ReasoningOptions
            {
                Effort = ReasoningEffort.ExtraHigh,
                Output = ReasoningOutput.Summary,
            },
            RawRepresentationFactory = _ => new CreateResponseOptions { MaxOutputTokenCount = 123 },
        };

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Say hi.")], options);

        var rawOptions = Assert.IsType<CreateResponseOptions>(inner.CapturedOptions?.RawRepresentationFactory?.Invoke(inner));
        Assert.Equal("priority", rawOptions.ServiceTier?.ToString());
        Assert.Equal(123, rawOptions.MaxOutputTokenCount);
        Assert.NotNull(rawOptions.ReasoningOptions);
        Assert.Equal("xhigh", rawOptions.ReasoningOptions.ReasoningEffortLevel?.ToString());
        Assert.Equal("concise", rawOptions.ReasoningOptions.ReasoningSummaryVerbosity?.ToString());
        Assert.True(rawOptions.ReasoningOptions.Patch.TryGetValue("$.mode"u8, out string? mode));
        Assert.Equal("pro", mode);
    }

    [Fact]
    public void UtilityModels_AreOrderedNewestFirstWithUndatedModelsLast()
    {
        var modelIds = OpenAiProviderConfiguration.UtilityModelOptions.Select(option => option.Value).ToArray();

        Assert.Equal(["openai/gpt-6.2-astra", "openai/gpt-6.2-sol", "openai/gpt-6.1-terra"], modelIds[..3]);
        Assert.Equal("openai/codex-mini-latest", modelIds[^1]);
        Assert.True(Array.IndexOf(modelIds, "openai/gpt-5.4-mini") < Array.IndexOf(modelIds, "openai/gpt-5.4"));
    }

    [Fact]
    public async Task CreateChatClientAsync_CodexMode_UsesCodexClientEvenWhenApiKeyExists()
    {
        var packageContext = new TestPackageContext(
            new Dictionary<string, string>
            {
                ["auth.mode"] = OpenAiAuthMode.CodexConnected,
            },
            new Dictionary<string, string>
            {
                ["auth.apiKey"] = "sk-test",
                ["auth.codex.session"] = JsonSerializer.Serialize(new CodexSessionDocument(
                    CodexSessionStore.DocumentSchemaId, CodexSessionStore.DocumentSchemaVersion, new OpenAiCodexSession(
                    "access-token",
                    "refresh-token",
                    DateTimeOffset.UtcNow.AddHours(1),
                    "account-id"))),
            });
        var provider = CreateProvider(packageContext);

        var client = await provider.CreateChatClientAsync(new AgentChatClientContext("openai", "openai/gpt-5.5"));

        Assert.IsType<OpenAiCodexChatClient>(client);
    }

    [Fact]
    public void ExtractChatGptAccountId_ReadsTopLevelClaim()
    {
        var jwt = CreateJwt(new Dictionary<string, object?>
        {
            ["chatgpt_account_id"] = "account-top-level",
        });

        Assert.Equal("account-top-level", CodexConnectedAuthStrategy.ExtractChatGptAccountId(jwt));
    }

    [Fact]
    public void ExtractChatGptAccountId_ReadsOpenAiAuthClaim()
    {
        var jwt = CreateJwt(new Dictionary<string, object?>
        {
            ["https://api.openai.com/auth"] = new Dictionary<string, object?>
            {
                ["chatgpt_account_id"] = "account-auth-claim",
            },
        });

        Assert.Equal("account-auth-claim", CodexConnectedAuthStrategy.ExtractChatGptAccountId(jwt));
    }

    [Fact]
    public void ExtractChatGptAccountId_FallsBackToFirstOrganizationId()
    {
        var jwt = CreateJwt(new Dictionary<string, object?>
        {
            ["organizations"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["id"] = "organization-id",
                },
            },
        });

        Assert.Equal("organization-id", CodexConnectedAuthStrategy.ExtractChatGptAccountId(jwt));
    }

    [Fact]
    public void ExtractChatGptAccountId_NonObjectAuthClaimReturnsNull()
    {
        var jwt = CreateJwt(new Dictionary<string, object?>
        {
            ["https://api.openai.com/auth"] = "not-an-object",
        });

        Assert.Null(CodexConnectedAuthStrategy.ExtractChatGptAccountId(jwt));
    }

    [Fact]
    public void ExtractChatGptAccountId_NonObjectOrganizationEntriesReturnNull()
    {
        var jwt = CreateJwt(new Dictionary<string, object?>
        {
            ["organizations"] = new object?[] { "not-an-object", null, 42 },
        });

        Assert.Null(CodexConnectedAuthStrategy.ExtractChatGptAccountId(jwt));
    }

    private static OpenAiAgentProvider CreateProvider(TestPackageContext packageContext)
    {
        var codexConnectedAuthStrategy = new CodexConnectedAuthStrategy(packageContext);
        var codexConnectedTransport = new CodexConnectedTransport(
            codexConnectedAuthStrategy,
            new HttpClient { BaseAddress = new Uri("https://chatgpt.com/backend-api/") });
        return new OpenAiAgentProvider(
            new ApiKeyAuthStrategy(packageContext),
            codexConnectedAuthStrategy,
            codexConnectedTransport,
            new CodexResponseContinuationStore(),
            packageContext);
    }

    private static async Task<AgentChatProviderException> SendCodexFailureAsync(string responseContent,
        HttpStatusCode status = HttpStatusCode.BadRequest, string? retryAfter = null)
    {
        var packageContext = new TestPackageContext(
            new Dictionary<string, string> { ["auth.mode"] = OpenAiAuthMode.CodexConnected },
            new Dictionary<string, string>());
        using var auth = new CodexConnectedAuthStrategy(packageContext);
        var handler = new CapturingHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(responseContent) };
            if (retryAfter is not null) response.Headers.TryAddWithoutValidation("retry-after", retryAfter);
            return response;
        });
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://chatgpt.com/backend-api/") };
        var transport = new CodexConnectedTransport(auth, client);

        return await Assert.ThrowsAsync<AgentChatProviderException>(() => DrainAsync(transport.StreamResponseAsync(
            new OpenAiCodexSession("access-token", "refresh-token", DateTimeOffset.UtcNow.AddHours(1), "account-id"),
            new AgentChatClientContext("openai", "openai/gpt-5.5"),
            [new ChatMessage(ChatRole.User, "Hello")],
            new ChatOptions(),
            new CodexResponseContinuationStore(),
            "response-id",
            "message-id")));
    }

    private static async Task DrainAsync(IAsyncEnumerable<ChatResponseUpdate> updates)
    {
        await foreach (var _ in updates)
        {
        }
    }

    private static HttpResponseMessage CreateCompletedResponse()
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                data: {"type":"response.completed","response":{"id":"response-id","status":"completed"}}

                """),
        };

    private static string CreateJwt(IReadOnlyDictionary<string, object?> claims)
        => Base64UrlEncode("{}") + "." + Base64UrlEncode(JsonSerializer.Serialize(claims)) + ".signature";

    private static string Base64UrlEncode(string value)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(value))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private sealed class TestPackageContext(
        IReadOnlyDictionary<string, string> configurationValues,
        IReadOnlyDictionary<string, string> secretValues) : IPackageContext
    {
        public string PackageId { get; } = "younics.ai.agent.provider.openai";

        public string Version { get; } = "1.0.0";

        public string ContentRootPath { get; } = AppContext.BaseDirectory;

        public IPackageStorageContext Storage { get; } = new TestPackageStorageContext();

        public IPackageSettings Settings { get; } = new TestPackageSettings(configurationValues);

        public IPackageSecrets Secrets { get; } = new TestPackageSecrets(secretValues);


        public Sunder.Sdk.Logging.IPackageLogging Logging { get; } = Sunder.Sdk.Logging.NullPackageLogging.Instance;
    }

    private sealed class CapturingChatClient : IChatClient
    {
        public ChatOptions? CapturedOptions { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            CapturedOptions = options;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class ThrowingChatClient(Exception exception) : IChatClient
    {
        public ChatClientMetadata Metadata { get; } = new("Throwing OpenAI client");

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromException<ChatResponse>(exception);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => ThrowAsync(exception);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }

        private static async IAsyncEnumerable<ChatResponseUpdate> ThrowAsync(Exception failure)
        {
            await Task.Yield();
            yield return await Task.FromException<ChatResponseUpdate>(failure);
        }
    }

    private sealed class ReturningChatClient(ChatResponse response, ChatResponseUpdate update) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(response);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => ReturnAsync(update);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }

        private static async IAsyncEnumerable<ChatResponseUpdate> ReturnAsync(ChatResponseUpdate item)
        {
            await Task.Yield();
            yield return item;
        }
    }

    private sealed class CapturingHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responseFactory)
        : HttpMessageHandler
    {
        public CapturingHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
            : this((request, _) => Task.FromResult(respond(request))) { }

        public List<CapturedHttpRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var headers = request.Headers.ToDictionary(
                header => header.Key,
                header => string.Join(",", header.Value),
                StringComparer.OrdinalIgnoreCase);
            Requests.Add(new CapturedHttpRequest(
                request.RequestUri!,
                headers,
                request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken)));
            return await responseFactory(request, cancellationToken);
        }
    }

    private sealed record CapturedHttpRequest(
        Uri Uri,
        IReadOnlyDictionary<string, string> Headers,
        string Body);

    private sealed class TestPackageSettings(IReadOnlyDictionary<string, string> values) : IPackageSettings
    {
        public Task<string?> GetValueAsync(string key, CancellationToken cancellationToken = default)
            => Task.FromResult(values.TryGetValue(key, out var value) ? value : null);
        public Task<string?> GetStoredValueAsync(string key, CancellationToken cancellationToken = default)
            => GetValueAsync(key, cancellationToken);
        public Task SetValueAsync(string key, string value, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task DeleteValueAsync(string key, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class TestPackageSecrets(IReadOnlyDictionary<string, string> values) : IPackageSecrets
    {
        private readonly Dictionary<string, string> _values = CreateValues(values);

        public Task<string?> GetSecretAsync(string key, CancellationToken cancellationToken = default)
        {
            ValidateKey(key);
            return Task.FromResult(_values.TryGetValue(key, out var value) ? value : null);
        }

        public Task SetSecretAsync(string key, string value, CancellationToken cancellationToken = default)
        {
            ValidateKey(key);
            ValidateValue(value);
            _values[key] = value;
            return Task.CompletedTask;
        }

        public Task DeleteSecretAsync(string key, CancellationToken cancellationToken = default)
        {
            ValidateKey(key);
            _values.Remove(key);
            return Task.CompletedTask;
        }

        private static Dictionary<string, string> CreateValues(IReadOnlyDictionary<string, string> values)
        {
            var result = new Dictionary<string, string>(values, StringComparer.Ordinal);
            foreach (var pair in result)
            {
                ValidateKey(pair.Key);
                ValidateValue(pair.Value);
            }
            return result;
        }

        private static void ValidateKey(string? key)
        {
            if (!PackageStorageValidation.IsValidKey(key))
            {
                throw new ArgumentException("Invalid test secret key.", nameof(key));
            }
        }

        private static void ValidateValue(string? value)
        {
            if (!PackageStorageValidation.IsValidValue(value))
            {
                throw new ArgumentException("Invalid test secret value.", nameof(value));
            }
        }
    }

    private sealed class TestPackageStorageContext : IPackageStorageContext
    {
        public IPackageFileStore Files => throw new NotSupportedException();

        public IPackageKeyValueStore State => throw new NotSupportedException();

        public IPackageRoleLocalWorkspace RoleLocalWorkspace => throw new NotSupportedException();
    }
}
