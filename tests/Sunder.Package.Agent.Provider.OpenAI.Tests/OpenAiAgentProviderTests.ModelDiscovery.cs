using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Provider.OpenAI.Auth;
using Sunder.Package.Agent.Provider.OpenAI.Transport;
using Sunder.Package.Agent.Provider.TestSupport;
using Sunder.Package.Agent.TestSupport;
using Sunder.Sdk.Rpc;
using Xunit;
using Wire = Sunder.Generated.Packages.Younics_Ai_Agent_Models;

namespace Sunder.Package.Agent.Provider.OpenAI.Tests;

public sealed partial class OpenAiAgentProviderTests
{
    [Fact]
    public async Task ModelDiscovery_SecondTurnRecoversFromCatalogTimeoutWithoutReplayingChat()
    {
        var interrupt = false;
        using var fixture = new PlanDiscoveryFixture(request =>
        {
            if (request.Method == HttpMethod.Post)
                return new(HttpStatusCode.OK) { Content = new StringContent("""
                    data: {"type":"response.output_text.delta","delta":"Done"}
                    data: {"type":"response.completed","response":{"id":"turn","status":"completed"}}
                    """) };
            if (interrupt)
            {
                interrupt = false;
                throw new TaskCanceledException("private connection detail", new TimeoutException());
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(PlanCatalog) };
        });
        await fixture.ConnectAsync();

        async Task SendAsync(string text)
        {
            Assert.Equal("ready", (await fixture.CallAsync("get-readiness")).GetProperty("status").GetString());
            var models = await fixture.CallAsync("list-models");
            Assert.Equal("openai/account-model", models[0].GetProperty("modelId").GetString());
            using var chat = await fixture.Provider.CreateChatClientAsync(new("openai", "openai/account-model"));
            var reply = await chat.GetResponseAsync([new(ChatRole.User, text)]);
            Assert.Equal("Done", reply.Text);
        }

        await SendAsync("First");
        fixture.Clock.Advance(TimeSpan.FromMinutes(5));
        interrupt = true;
        await SendAsync("Second");
        Assert.False(interrupt);
        Assert.Equal(2, fixture.Http.Requests.Count(request => request.Uri.AbsolutePath == "/v1/responses"));
        Assert.Equal(5, fixture.Http.Requests.Count(request => request.Uri.AbsolutePath == "/v1/models"));
    }

    [Theory]
    [InlineData(503, "failed", 2)]
    [InlineData(401, "needs-configuration", 1)]
    [InlineData(429, "failed", 1)]
    [InlineData(200, "failed", 1)]
    public async Task ModelDiscovery_OutageStaysInsideGeneratedHandlerAndNextLookupRecovers(
        int status, string expectedReadiness, int attempts)
    {
        var available = false;
        using var fixture = new PlanDiscoveryFixture(_ => available
            ? new(HttpStatusCode.OK) { Content = new StringContent(PlanCatalog) }
            : new((HttpStatusCode)status) { Content = new StringContent("private upstream payload") });
        await fixture.ConnectAsync();
        var result = await fixture.CallAsync("list-models");
        Assert.Empty(result.EnumerateArray());
        Assert.Equal(attempts, fixture.Http.Requests.Count);
        var readiness = await fixture.CallAsync("get-readiness");
        Assert.Equal(expectedReadiness, readiness.GetProperty("status").GetString());
        Assert.DoesNotContain("private", readiness.GetRawText());
        Assert.Equal(JsonValueKind.Null, (await fixture.CallAsync("resolve-utility-model")).ValueKind);
        Assert.All(fixture.Http.Requests, request => Assert.Equal("/v1/models", request.Uri.AbsolutePath));
        var events = fixture.Logging.RecordingEvents.Events;
        Assert.NotEmpty(events);
        Assert.All(events, item =>
        {
            Assert.Equal("openai.plan.discovery.failed", item.EventName);
            Assert.Null(item.Exception);
            Assert.Equal("models", item.Attributes["operation"]);
            Assert.Equal(status == 200 ? (int?)null : status, item.Attributes["http.status"]);
            Assert.DoesNotContain("private", JsonSerializer.Serialize(item));
            Assert.DoesNotContain("access-work", JsonSerializer.Serialize(item));
        });
        available = true;
        Assert.Equal("ready", (await fixture.CallAsync("get-readiness")).GetProperty("status").GetString());
        Assert.Equal(2, (await fixture.CallAsync("list-models")).GetArrayLength());
        Assert.Equal("openai/account-model", (await fixture.CallAsync("resolve-utility-model")).GetString());
    }

    [Theory]
    [InlineData("oversize")]
    [InlineData("bad-unicode")]
    [InlineData("backoff")]
    [InlineData("backoff-disconnect")]
    [InlineData("error-oversize")]
    [InlineData("empty")]
    public async Task ModelDiscovery_UnusableResponsesCannotTriggerReplayOrFallback(string problem)
    {
        using var fixture = new PlanDiscoveryFixture(_ =>
        {
            var response = new HttpResponseMessage(problem switch
            {
                "backoff" or "backoff-disconnect" => HttpStatusCode.ServiceUnavailable,
                "error-oversize" => HttpStatusCode.Forbidden,
                _ => HttpStatusCode.OK,
            })
            {
                Content = problem == "backoff-disconnect" ? new StreamContent(new DisconnectingStream()) : new StringContent(problem switch
                {
                    "bad-unicode" => """{"models":[{"visibility":"list","slug":"ok","display_name":"\ud800"}]}""",
                    "empty" => """{"models":[]}""",
                    "backoff" => """{"error":{"code":"\ud800"}}""",
                    _ => new string('x', 1024 * 1024 + 1),
                }),
            };
            if (problem is "backoff" or "backoff-disconnect") response.Headers.Add("Retry-After", "60");
            return response;
        });
        await fixture.ConnectAsync();
        Assert.Equal(problem == "error-oversize" ? "needs-configuration" : "failed",
            (await fixture.CallAsync("get-readiness")).GetProperty("status").GetString());
        Assert.Single(fixture.Http.Requests);
        Assert.Empty((await fixture.CallAsync("list-models")).EnumerateArray());
    }

    [Theory]
    [InlineData("survivor")]
    [InlineData("stop")]
    [InlineData("deadline")]
    [InlineData("stalled")]
    public async Task ModelDiscovery_SharedLookupRespectsEachReaderAndOneDeadline(string mode)
    {
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fixture = new PlanDiscoveryFixture(async (_, token) =>
        {
            if (started.TrySetResult(token))
            {
                if (mode == "stalled")
                {
                    await complete.Task; // The transport ignores cancellation and fails during cleanup.
                    throw new ObjectDisposedException("late transport failure");
                }
                await complete.Task.WaitAsync(token);
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(PlanCatalog) };
        });
        await fixture.ConnectAsync();
        using var stop = new CancellationTokenSource();
        var first = fixture.Provider.ListModelsAsync(stop.Token).AsTask();
        var pending = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var other = mode == "stop" ? null : fixture.Provider.GetReadinessAsync().AsTask();
        stop.Cancel();
        Assert.Equal(stop.Token, (await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first)).CancellationToken);
        Assert.Equal(mode == "stop", pending.IsCancellationRequested);
        try
        {
            if (mode is "deadline" or "stalled")
            {
                fixture.Clock.Advance(TimeSpan.FromSeconds(30));
                Assert.True(pending.IsCancellationRequested);
                var failure = await other!.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(Wire.AgentProviderReadinessStatus.Failed, failure.Status);
                Assert.Contains("timed out", failure.Message);
            }
            if (mode == "survivor")
            {
                complete.SetResult();
                Assert.Equal(Wire.AgentProviderReadinessStatus.Ready, (await other!).Status);
            }
            Assert.Single(fixture.Http.Requests);
            // A new caller can recover even while the first GET is still unwinding.
            var next = await fixture.Provider.ListModelsAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, next.Count);
            Assert.Equal(mode == "survivor" ? 1 : 2, fixture.Http.Requests.Count);
        }
        finally { complete.TrySetResult(); }
    }

    [Theory]
    [InlineData(false, "token")]
    [InlineData(true, "token")]
    [InlineData(false, "payer")]
    [InlineData(true, "mode")]
    public async Task ModelDiscovery_ChangedGrantCannotPublishOldCatalogOrSendChat(bool streaming, string change)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fixture = new PlanDiscoveryFixture(async (request, token) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            entered.TrySetResult();
            await gate.Task.WaitAsync(token);
            var catalog = request.Headers.Authorization?.Parameter is "replacement" or "access-personal"
                ? PlanCatalog.Replace("account-model", "new-model") : PlanCatalog;
            return new(HttpStatusCode.OK) { Content = new StringContent(catalog) };
        });
        await fixture.ConnectAsync();
        using var chat = await fixture.Provider.CreateChatClientAsync(new("openai", "openai/account-model"));
        var sending = streaming ? chat.GetResponseAsync([new(ChatRole.User, "private")]) : null;
        var listing = streaming ? null : fixture.Provider.ListModelsAsync().AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var account = PlanAccount("work");
        if (change == "mode")
            await fixture.Context.Settings.SetValueAsync(OpenAiAuthMode.ConfigurationKey, OpenAiAuthMode.ApiKey);
        else
        {
            var replacement = change == "payer" ? PlanAccount("personal")
                : account with { Tokens = account.Tokens! with { AccessToken = "replacement" } };
            await new ChatGptRegistrationStore(fixture.Context).SaveAsync(new("test", replacement.ClientId, 1, [replacement]), default);
        }
        gate.SetResult();
        if (streaming)
            Assert.Equal("openai-auth-required", (await Assert.ThrowsAsync<AgentChatProviderException>(() => sending!)).ErrorCode);
        else Assert.Empty(await listing!);
        if (change == "mode") Assert.Equal(OpenAiModelCatalog.Models, await fixture.Provider.ListModelsAsync());
        else Assert.Equal("openai/new-model", (await fixture.Provider.ListModelsAsync())[0].ModelId);
        Assert.Equal(change == "mode" ? 1 : 2, fixture.Http.Requests.Count);
    }

    [Theory]
    [InlineData("outage")]
    [InlineData("disconnect")]
    [InlineData("invalid-json")]
    [InlineData("invalid-duration")]
    [InlineData("revoked")]
    public async Task ModelDiscovery_RefreshFailureKeepsCredentialsUnlessExplicitlyRevoked(string condition)
    {
        var recovered = false;
        using var fixture = new PlanDiscoveryFixture(request =>
        {
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal("rotated", request.Headers.Authorization?.Parameter);
                return new(HttpStatusCode.OK) { Content = new StringContent(PlanCatalog) };
            }
            Assert.Equal("/api/accounts/oauth/token", request.RequestUri!.AbsolutePath);
            if (recovered) return new(HttpStatusCode.OK) { Content = new StringContent("""
                {"token_type":"Bearer","access_token":"rotated","expires_in":3600,"refresh_token":"rotated-refresh"}
                """) };
            return condition switch
            {
                "disconnect" => throw new HttpRequestException(HttpRequestError.ConnectionError, "private network"),
                "revoked" => new(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":"invalid_grant"}""") },
                "outage" => new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("private upstream error") },
                "invalid-duration" => new(HttpStatusCode.OK) { Content = new StringContent("""
                    {"token_type":"Bearer","access_token":"private","expires_in":"wrong"}
                    """) },
                _ => new(HttpStatusCode.OK) { Content = new StringContent("private invalid response") },
            };
        });
        await fixture.ConnectAsync();
        fixture.Clock.Advance(TimeSpan.FromHours(2));
        var status = await fixture.CallAsync("get-readiness");
        Assert.Equal(condition == "revoked" ? "needs-configuration" : "failed", status.GetProperty("status").GetString());
        Assert.DoesNotContain("private", status.GetRawText());
        Assert.Single(fixture.Http.Requests);
        var stored = await new ChatGptRegistrationStore(fixture.Context).ReadAsync(default);
        Assert.Equal(condition == "revoked" ? null : "refresh-work", stored!.Find("work")!.Tokens?.RefreshToken);
        if (condition == "revoked")
        {
            Assert.Empty((await fixture.CallAsync("list-models")).EnumerateArray());
            Assert.Single(fixture.Http.Requests);
        }
        else
        {
            Assert.Equal("authorization", Assert.Single(fixture.Logging.RecordingEvents.Events).Attributes["operation"]);
            recovered = true;
            Assert.Equal(2, (await fixture.CallAsync("list-models")).GetArrayLength());
        }
    }

    [Fact]
    public async Task ModelDiscovery_UnexpectedLocalFailureRemainsVisible()
    {
        using var fixture = new PlanDiscoveryFixture(_ => throw new InvalidOperationException("local failure"));
        await fixture.ConnectAsync();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.CallAsync("list-models").AsTask());
        Assert.Equal("local failure", error.Message);
        Assert.Single(fixture.Http.Requests);
        Assert.Empty(fixture.Logging.RecordingEvents.Events);
    }

    private sealed class PlanDiscoveryFixture : IDisposable
    {
        private readonly CodexConnectedAuthStrategy _legacy;
        private readonly CodexConnectedTransport _codex;
        private readonly ISunderRpcServiceHandler _handler;
        private readonly SunderRpcProviderSnapshot _activation;
        internal ManualTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);
        internal RecordingPackageLogging Logging { get; } = new();
        internal ProviderTestPackageContext Context { get; }
        internal CapturingHttpMessageHandler Http { get; }
        internal OpenAiAgentProvider Provider { get; }

        internal PlanDiscoveryFixture(Func<HttpRequestMessage, HttpResponseMessage> respond)
            : this((request, _) => Task.FromResult(respond(request))) { }

        internal PlanDiscoveryFixture(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        {
            Context = new("younics.ai.agent.provider.openai", logging: Logging);
            Http = new(respond);
            HttpClient Client() => new(Http, disposeHandler: false);
            _legacy = new(Context);
            _codex = new(_legacy);
            Provider = new(new(Context), _legacy, _codex, new(), Context, new(Context, Client, Clock), new(Client, Clock));
            var registration = Provider.CreateSunderRpcProviderRegistration();
            _handler = registration.Handler;
            _activation = new(Context.PackageId, Context.Version, registration.ProviderId, registration.ContractId,
                registration.ContractVersion, registration.DescriptorSha256, registration.AbiSha256,
                Guid.NewGuid(), 1, 1, new("catalog-test"), 1, SunderRpcProviderState.Active);
        }

        internal async Task ConnectAsync()
        {
            await Context.Settings.SetValueAsync(OpenAiProviderConfiguration.UtilityModelKey, "openai/account-model");
            await new ChatGptRegistrationStore(Context).SaveAsync(new("test", "work", 1, [PlanAccount("work")]), default);
        }

        internal ValueTask<JsonElement> CallAsync(string method, CancellationToken token = default)
        {
            // The generated chat handler requires a per-call context even for a Unit request.
            var invocation = (SunderRpcInvocationContext)Activator.CreateInstance(typeof(SunderRpcInvocationContext),
                BindingFlags.NonPublic | BindingFlags.Instance, null,
                ["younics.ai.agent", "2.4.1", _activation, DateTimeOffset.UtcNow.AddMinutes(1), 1, token, null], null)!;
            return _handler.InvokeUnaryAsync(invocation, "chat-provider", method, JsonSerializer.SerializeToElement(new { }), token);
        }

        public void Dispose()
        {
            _codex.Dispose();
            _legacy.Dispose();
            Http.Dispose();
        }
    }
}
