using System.Net;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Provider.OpenAI.Auth;
using Sunder.Package.Agent.Provider.OpenAI.Transport;
using Sunder.Package.Agent.Provider.TestSupport;
using Sunder.Sdk.Rpc;
using Xunit;

namespace Sunder.Package.Agent.Provider.OpenAI.Tests;

public sealed partial class OpenAiAgentProviderTests
{
    private const string PlanCatalog = """
        {"models":[
          {"visibility":"hide","slug":"preview","display_name":"Hidden"},
          {"visibility":"list","slug":"account-model","display_name":"Workspace model",
           "supported_reasoning_levels":[{"effort":"low"},{"effort":"max"}],"default_reasoning_level":"max","context_window":64000},
          {"visibility":"list","slug":"gpt-6.2-astra","display_name":"Astra on this account",
           "supported_reasoning_levels":["none","high"],"default_reasoning_level":"none"},
          {"visibility":"list","slug":"account-model","display_name":"Duplicate"}]}
        """;

    [Fact]
    public async Task ChatGptPlan_RefreshesAccountCatalogAndKeepsUtilityAndApiKeySelectionsIndependent()
    {
        var context = new ProviderTestPackageContext("younics.ai.agent.provider.openai");
        var store = new ChatGptRegistrationStore(context);
        var first = PlanAccount("first");
        var second = PlanAccount("second");
        var registrations = new ChatGptRegistrations("urn:uuid:" + Guid.NewGuid(), first.ClientId, 1, [first, second]);
        await store.SaveAsync(registrations, default);
        using var handler = new CapturingHttpMessageHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://api.openai.com/v1/models", request.RequestUri?.AbsoluteUri);
            var catalog = request.Headers.Authorization?.Parameter == first.Tokens!.AccessToken ? PlanCatalog
                : """{"models":[{"visibility":"list","slug":"other-model","display_name":"Second account"}]}""";
            return new(HttpStatusCode.OK) { Content = new StringContent(catalog) };
        });
        using var legacy = new CodexConnectedAuthStrategy(context);
        using var http = new HttpClient(handler, disposeHandler: false);
        var provider = new OpenAiAgentProvider(new(context), legacy, new(legacy, http), new(), context,
            new ChatGptAuthorization(context), new(() => new HttpClient(handler, disposeHandler: false)));
        await context.Settings.SetValueAsync(OpenAiAuthMode.ConfigurationKey, OpenAiAuthMode.CodexConnected);
        await context.Settings.SetValueAsync(OpenAiProviderConfiguration.UtilityModelKey, " OpenAI/Account-Model ");
        await context.Secrets.SetSecretAsync(OpenAiProviderConfiguration.ApiKeySecretKey, "separate-test-key");

        var models = await provider.ListModelsAsync();
        Assert.Equal(["openai/account-model", "openai/gpt-6.2-astra"], models.Select(m => m.ModelId));
        Assert.Equal(["Workspace model", "Astra on this account"], models.Select(m => m.DisplayName));
        Assert.Equal(["low", "max"], models[0].Variants!.Select(v => v.VariantId));
        Assert.Equal("max", models[0].DefaultReasoningVariantId);
        Assert.Equal(64000, models[0].ContextWindow);
        Assert.Equal(["high"], models[1].Variants!.Select(v => v.VariantId));
        Assert.Null(models[1].DefaultReasoningVariantId);
        Assert.Equal("openai/account-model", await provider.ResolveUtilityModelAsync());
        using var previousClient = await provider.CreateChatClientAsync(new("openai", "openai/account-model"));

        await store.SaveAsync(registrations with { ActiveClientId = second.ClientId, AuthorizationRevision = 2 }, default);
        Assert.Equal("openai/other-model", Assert.Single(await provider.ListModelsAsync()).ModelId);
        Assert.Null(await provider.ResolveUtilityModelAsync());
        var oldClientError = await Assert.ThrowsAsync<AgentChatProviderException>(() => DrainAsync(previousClient.GetStreamingResponseAsync([])));
        Assert.Equal("openai-auth-required", oldClientError.ErrorCode);
        Assert.Equal("Bearer access-second", handler.Requests[^1].Headers["Authorization"]);

        var requestCount = handler.Requests.Count;
        await context.Settings.SetValueAsync(OpenAiAuthMode.ConfigurationKey, OpenAiAuthMode.ApiKey);
        Assert.Equal(OpenAiModelCatalog.Models, await provider.ListModelsAsync());
        Assert.Equal(requestCount, handler.Requests.Count);
        Assert.Equal(" OpenAI/Account-Model ", await context.Settings.GetStoredValueAsync(OpenAiProviderConfiguration.UtilityModelKey));
        Assert.Equal("separate-test-key", await context.Secrets.GetSecretAsync(OpenAiProviderConfiguration.ApiKeySecretKey));
    }

    [Fact]
    public async Task ChatGptPlan_StreamsFullHistoryFunctionCallsAndUsageWithTheSelectedAccessToken()
    {
        var account = PlanAccount("stream");
        using var handler = new CapturingHttpMessageHandler(request => request.Method == HttpMethod.Get
            ? new(HttpStatusCode.OK) { Content = new StringContent(PlanCatalog) }
            : new(HttpStatusCode.OK) { Content = new StringContent("""
                data: {"type":"response.output_text.delta","delta":"Checking"}
                data: {"type":"response.output_item.added","output_index":0,"item":{"type":"function_call","id":"item","call_id":"next","name":"lookup","arguments":""}}
                data: {"type":"response.function_call_arguments.done","output_index":0,"arguments":"{}"}
                data: {"type":"response.completed","response":{"id":"resp","status":"completed","usage":{"input_tokens":12,"output_tokens":3,"total_tokens":15}}}
                """) });
        var transport = new ChatGptPlanTransport(() => new HttpClient(handler, disposeHandler: false));
        ChatMessage[] history = [new(ChatRole.System, "Policy"), new(ChatRole.User, "First question"),
            new(ChatRole.Assistant, [new FunctionCallContent("prior", "lookup", new Dictionary<string, object?>())]),
            new(ChatRole.Tool, [new FunctionResultContent("prior", "Prior result")]), new(ChatRole.User, "Second question")];
        var options = new ChatOptions
        {
            ModelId = "openai/account-model", Instructions = "Be brief", ConversationId = "local-only",
            MaxOutputTokens = 128, Temperature = 0.8f, TopP = 0.9f,
            Tools = [AIFunctionFactory.CreateDeclaration("lookup", "Look up a value",
                JsonSerializer.SerializeToElement(new { type = "object", properties = new { } }))],
            AdditionalProperties = new() { [AgentChatModelOptionKeys.ReasoningVariantId] = "max" },
        };
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in transport.StreamAsync(account, await PlanAuthorizationAsync(account),
                           new("openai", options.ModelId), history, options, default))
            updates.Add(update);

        Assert.Equal(["https://api.openai.com/v1/models", "https://api.openai.com/v1/responses"], handler.Requests.Select(r => r.Uri.AbsoluteUri));
        Assert.All(handler.Requests, r => Assert.Equal("Bearer access-stream", r.Headers["Authorization"]));
        var sent = handler.Requests[^1];
        Assert.Equal("text/event-stream", sent.Headers["Accept"]);
        using var json = JsonDocument.Parse(sent.Body);
        var body = json.RootElement;
        Assert.False(body.GetProperty("store").GetBoolean());
        Assert.True(body.GetProperty("stream").GetBoolean());
        Assert.Equal("account-model", body.GetProperty("model").GetString());
        Assert.Equal("Be brief", body.GetProperty("instructions").GetString());
        Assert.Equal("max", body.GetProperty("reasoning").GetProperty("effort").GetString());
        foreach (var unsupported in new[] { "tools", "previous_response_id", "conversation", "max_output_tokens", "temperature", "top_p", "service_tier" })
            Assert.False(body.TryGetProperty(unsupported, out _), unsupported);
        var input = body.GetProperty("input").EnumerateArray().ToArray();
        Assert.Equal(6, input.Length);
        Assert.Equal("additional_tools", input[0].GetProperty("type").GetString());
        Assert.Equal("lookup", Assert.Single(input[0].GetProperty("tools").EnumerateArray()).GetProperty("name").GetString());
        Assert.Equal("developer", input[1].GetProperty("role").GetString());
        Assert.Equal("First question", input[2].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("prior", input[3].GetProperty("call_id").GetString());
        Assert.Equal("Prior result", input[4].GetProperty("output").GetString());
        Assert.Equal("Second question", input[5].GetProperty("content")[0].GetProperty("text").GetString());
        var contents = updates.SelectMany(u => u.Contents).ToArray();
        Assert.Equal("Checking", Assert.Single(contents.OfType<TextContent>()).Text);
        Assert.Equal("next", Assert.Single(contents.OfType<FunctionCallContent>()).CallId);
        Assert.Equal(15, Assert.Single(contents.OfType<UsageContent>()).Details.TotalTokenCount);
        Assert.Equal(ChatFinishReason.ToolCalls, updates[^1].FinishReason);
    }

    [Theory]
    [InlineData(null, "gpt-5.6-luna")]
    [InlineData("openai/gpt-6-luna", "gpt-6-luna")]
    public async Task SubscriptionTitleUsesTheConfiguredUtilityModelAndThePayingAccount(string? configured, string expected)
    {
        var context = new ProviderTestPackageContext("younics.ai.agent.provider.openai");
        var account = PlanAccount("work");
        await new ChatGptRegistrationStore(context).SaveAsync(new("test-host", "work", 1, [account]), default);
        if (configured is not null) await context.Settings.SetValueAsync(OpenAiProviderConfiguration.UtilityModelKey, configured);
        using var handler = new CapturingHttpMessageHandler(request => new(HttpStatusCode.OK)
        {
            Content = new StringContent(request.Method == HttpMethod.Get
                ? """{"models":[{"slug":"gpt-5.6-luna","display_name":"GPT-5.6 Luna","visibility":"list"},{"slug":"gpt-6-luna","display_name":"GPT-6 Luna","visibility":"list"}]}"""
                : """
                  data: {"type":"response.output_text.delta","delta":"Orchid Care"}
                  data: {"type":"response.completed","response":{"id":"title","status":"completed"}}
                  """),
        });
        using var legacy = new CodexConnectedAuthStrategy(context);
        using var http = new HttpClient(handler, false);
        var provider = new OpenAiAgentProvider(new(context), legacy, new(legacy, http), new(), context,
            new(context), new(() => new HttpClient(handler, false)));
        var model = await provider.ResolveUtilityModelAsync();
        Assert.Equal("openai/" + expected, model);
        using var client = await provider.CreateChatClientAsync(new("openai", model!));
        var result = await client.GetResponseAsync([new(ChatRole.User, "First user message:\nCare for orchids")],
            new() { ModelId = model, ToolMode = ChatToolMode.None, AdditionalProperties = new() { ["utility.task"] = "session-title" } });
        Assert.Equal("Orchid Care", result.Text);
        var sent = handler.Requests[^1];
        using var body = JsonDocument.Parse(sent.Body);
        Assert.Equal(expected, body.RootElement.GetProperty("model").GetString());
        Assert.Equal("Bearer access-work", sent.Headers["Authorization"]);
        Assert.Equal(configured, await context.Settings.GetStoredValueAsync(OpenAiProviderConfiguration.UtilityModelKey));
    }

    [Theory]
    [InlineData(429, """{"error":{"code":"subscription_sharing_usage_limit_exceeded"}}""", "subscription_sharing_usage_limit_exceeded", "chatgpt.com/settings/usage", AgentChatProviderFailureKind.QuotaExceeded)]
    [InlineData(400, """{"error":{"code":"subscription_sharing_unsupported_capability","param":"tools[0]"}}""", "subscription_sharing_unsupported_capability", "tools[0]", AgentChatProviderFailureKind.InvalidRequest)]
    [InlineData(400, """{"error":{"code":"context_length_exceeded"}}""", "context_length_exceeded", "context window", AgentChatProviderFailureKind.ContextWindowExceeded)]
    [InlineData(400, """{"error":{"type":"authentication_error","code":"context_length_exceeded"}}""", "context_length_exceeded", "registration", AgentChatProviderFailureKind.Authentication)]
    [InlineData(400, """{"error":{"code":"invalid_api_key","code":"context_length_exceeded"}}""", "openai-plan-error", "request option", AgentChatProviderFailureKind.InvalidRequest)]
    [InlineData(200, """data: {"type":"response.failed","response":{"error":{"code":"\uD800"}}}""", "openai-plan-error", "workspace policy", AgentChatProviderFailureKind.Unknown)]
    [InlineData(403, """{"error":{"code":"subscription_sharing_usage_unavailable"}}""", "subscription_sharing_usage_unavailable", "registration", AgentChatProviderFailureKind.Authentication)]
    [InlineData(503, """{"detail":"private upstream diagnostic"}""", "openai-plan-error", "detail", AgentChatProviderFailureKind.Overloaded)]
    [InlineData(200, """data: {"type":"response.failed","response":{"error":{"code":"subscription_sharing_user_not_eligible"}}}""", "subscription_sharing_user_not_eligible", "workspace policy", AgentChatProviderFailureKind.ContentPolicy)]
    public async Task ChatGptPlan_ReportsRequestFailuresWithoutReplay(int status, string payload, string code, string hint, AgentChatProviderFailureKind kind)
    {
        using var handler = new CapturingHttpMessageHandler(request =>
        {
            if (request.Method == HttpMethod.Get) return new(HttpStatusCode.OK) { Content = new StringContent(PlanCatalog) };
            var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(payload) };
            response.Headers.Add("x-request-id", "req-fixture");
            return response;
        });
        var transport = new ChatGptPlanTransport(() => new HttpClient(handler, disposeHandler: false));
        var account = PlanAccount("error");
        var auth = await PlanAuthorizationAsync(account);
        var error = await Assert.ThrowsAsync<AgentChatProviderException>(() => DrainAsync(transport.StreamAsync(
            account, auth, new("openai", "openai/account-model"), [new(ChatRole.User, "Hello")], null, default)));
        Assert.Equal(code, error.ErrorCode);
        Assert.Equal(status, error.StatusCode);
        Assert.Equal(kind, error.FailureKind);
        Assert.Contains(hint, error.Content);
        Assert.Contains("req-fixture", error.Content);
        Assert.DoesNotContain("private upstream diagnostic", error.Content);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData("catalog")]
    [InlineData("send")]
    [InlineData("stream")]
    [InlineData("error-body")]
    [InlineData("rejected-body")]
    [InlineData("stop")]
    public async Task ChatGptPlan_ConnectionLossIsTypedAndStopWins(string stage)
    {
        using var stop = new CancellationTokenSource();
        using var handler = new CapturingHttpMessageHandler(request =>
        {
            if (request.Method == HttpMethod.Get && stage != "catalog")
                return new(HttpStatusCode.OK) { Content = new StringContent(PlanCatalog) };
            if (stage == "stream") return new(HttpStatusCode.OK) { Content = new StreamContent(new DisconnectingStream()) };
            if (stage is "error-body" or "rejected-body")
            {
                Exception failure = stage == "rejected-body"
                    ? new HttpRequestException("private failure", null, HttpStatusCode.Unauthorized)
                    : new SunderRpcException(new(SunderRpcErrorKind.Unavailable, "rpc.provider.handler-fault", "private failure",
                        SunderRpcDispatchState.PossiblyDispatched, SunderRpcRetrySafety.Unsafe));
                var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    { Content = new StreamContent(new DisconnectingStream(failure)) };
                response.Headers.TryAddWithoutValidation("retry-after-ms", "12000");
                return response;
            }
            if (stage == "stop") stop.Cancel();
            throw new HttpRequestException(HttpRequestError.ConnectionError, "private address");
        });
        var transport = new ChatGptPlanTransport(() => new HttpClient(handler, disposeHandler: false));
        var account = PlanAccount("disconnect");
        var stream = transport.StreamAsync(account, await PlanAuthorizationAsync(account), new("openai", "openai/account-model"),
            [new(ChatRole.User, "Hello")], null, stop.Token);
        if (stage == "stop")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DrainAsync(stream));
        else
        {
            var error = await Assert.ThrowsAsync<AgentChatProviderException>(() => DrainAsync(stream));
            if (stage is "error-body" or "rejected-body")
            {
                Assert.Equal(stage == "rejected-body" ? AgentChatProviderFailureKind.Authentication : AgentChatProviderFailureKind.Overloaded,
                    error.FailureKind);
                Assert.Equal(503, error.StatusCode);
                Assert.Equal(12_000, error.RetryAfterMilliseconds);
                Assert.Equal(stage == "rejected-body" ? "openai-plan-error" : "rpc.worker.unsafe-dispatch", error.ErrorCode);
                Assert.Null(error.InnerException);
            }
            else
            {
                Assert.Equal(AgentChatProviderFailureKind.Transient, error.FailureKind);
                Assert.Equal("openai-connection-interrupted", error.ErrorCode);
            }
            Assert.DoesNotContain("private", error.Content);
        }
        Assert.Equal(stage == "catalog" ? 1 : 2, handler.Requests.Count);
    }

    private static async Task<ChatGptAuthorization> PlanAuthorizationAsync(ChatGptRegistration account)
    {
        var context = new ProviderTestPackageContext("younics.ai.agent.provider.openai");
        await new ChatGptRegistrationStore(context).SaveAsync(new("test", account.ClientId, 1, [account]), default);
        return new(context);
    }

    private static ChatGptRegistration PlanAccount(string client)
        => new(client, "subject-" + client, null, new("id-" + client, "access-" + client, "refresh-" + client,
            ChatGptOAuthClient.RequestedScopes.Split(' '), DateTimeOffset.UtcNow.AddHours(1), null));
}
