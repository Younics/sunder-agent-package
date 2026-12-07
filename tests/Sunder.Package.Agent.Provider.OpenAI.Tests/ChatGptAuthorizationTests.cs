using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Sunder.Package.Agent.Provider.OpenAI.Auth;
using Sunder.Package.Agent.Provider.TestSupport;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Callbacks;
using Xunit;

namespace Sunder.Package.Agent.Provider.OpenAI.Tests;

public sealed class ChatGptAuthorizationTests
{
    private static readonly Uri Redirect = new("http://127.0.0.1:54321/auth/callback");
    private const string ProviderId = "younics.ai.agent.provider.openai";

    [Fact]
    public async Task RegistersAndReauthorizesWithIssuedIdentityAndExactCallback()
    {
        var context = new ProviderTestPackageContext(ProviderId);
        using var issuer = new TestIssuer();
        var auth = issuer.CreateAuthorization(context);
        var first = await auth.StartAsync("first", Redirect, null, null, default);
        var parameters = HttpUtility.ParseQueryString(new Uri(first).Query);
        Assert.Equal("https://auth.openai.com/api/accounts/authorize", first.Split('?')[0]);
        Assert.Equal("dynamic_agent_client", parameters["client_id"]);
        Assert.Equal("Sunder Agent", parameters["agent_name_hint"]);
        Assert.Equal(Redirect.AbsoluteUri, parameters["redirect_uri"]);
        Assert.Equal(ChatGptOAuthClient.RequestedScopes, parameters["scope"]);
        Assert.Equal("S256", parameters["code_challenge_method"]);
        Assert.StartsWith("urn:uuid:", parameters["ext_agent_host_id"]);
        Assert.StartsWith("first.", parameters["state"]);
        Assert.Null(parameters["id_token_hint"]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => auth.CompleteAsync("first",
            new Dictionary<string, string?> { ["state"] = "mismatched" }, default));
        Assert.Equal(0, issuer.Exchanges);
        var firstAccount = await issuer.Complete(auth, first, "issued_first", "subject-one", usePlan: true);
        Assert.Null(await auth.GetActiveAsync(default));
        await auth.SelectAccountAsync(firstAccount.ClientId, default);
        Assert.Equal(firstAccount.ClientId, (await auth.GetActiveAsync(default))?.ClientId);

        var reopened = issuer.CreateAuthorization(context);
        var returningRedirect = new Uri("http://127.0.0.1:1457/auth/callback");
        var returning = await reopened.StartAsync("returning", returningRedirect, firstAccount.ClientId, null, default);
        var next = HttpUtility.ParseQueryString(new Uri(returning).Query);
        Assert.Equal(parameters["ext_agent_host_id"], next["ext_agent_host_id"]);
        Assert.NotEqual(parameters["code_challenge"], next["code_challenge"]);
        Assert.NotEqual(parameters["nonce"], next["nonce"]);
        Assert.NotEqual(parameters["state"], next["state"]);
        Assert.Equal(firstAccount.ClientId, next["client_id"]);
        Assert.Null(next["agent_name_hint"]);
        Assert.Null(next["prompt"]);
        Assert.Equal(firstAccount.Email, next["login_hint"]);
        Assert.Equal(firstAccount.Tokens!.IdToken, next["id_token_hint"]);
        var returned = await issuer.Complete(reopened, returning, firstAccount.ClientId, firstAccount.Subject,
            usePlan: true, omitCallbackClient: true);
        Assert.Equal(returned.ClientId, Assert.Single((await reopened.ReadAsync(default))!.Accounts).ClientId);
        Assert.NotEqual(firstAccount.Tokens.AccessToken, returned.Tokens!.AccessToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.CompleteAsync("returning",
            new Dictionary<string, string?> { ["state"] = next["state"] }, default));
        Assert.Equal(2, issuer.Exchanges);
    }

    [Fact]
    public async Task IdentityOnlyAndCancelledAttemptsKeepOtherRegistrationsAndBilling()
    {
        var context = new ProviderTestPackageContext(ProviderId);
        await context.Settings.SetValueAsync(OpenAiAuthMode.ConfigurationKey, OpenAiAuthMode.ApiKey);
        await context.Secrets.SetSecretAsync(OpenAiProviderConfiguration.ApiKeySecretKey, "embeddings-key");
        using var issuer = new TestIssuer();
        var auth = issuer.CreateAuthorization(context);
        using var legacy = new CodexConnectedAuthStrategy(context);
        IPackageCallbackHandler callback = new OpenAiPackageAuthHandler(context, legacy, auth);
        var first = await issuer.Complete(auth, await auth.StartAsync("one", Redirect, null, null, default),
            "issued_one", "subject", usePlan: true);
        await auth.SelectAccountAsync(first.ClientId, default);
        var originalHost = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ((OpenAiPackageAuthHandler)callback).StartAuthorizationAsync(new("lost-parameters", Redirect)));
        Assert.Contains("Update Sunder Runtime Host", originalHost.Message);
        Assert.False(auth.IsPending("lost-parameters"));
        var started = await callback.StartCallbackAsync(new("two", Redirect, parameters: new Dictionary<string, string>
        {
            ["sunder.callbackHost"] = "127.0.0.1", ["agentName"] = "My workstation",
        }));
        Assert.NotNull(started);
        var startQuery = HttpUtility.ParseQueryString(new Uri(started.LaunchUrl).Query);
        Assert.Equal("My workstation", startQuery["agent_name_hint"]);
        Assert.Equal(ChatGptOAuthClient.BootstrapClientId, startQuery["client_id"]);
        var limited = await callback.CompleteCallbackAsync(issuer.Callback(started.LaunchUrl, "issued_two", "subject", usePlan: false));
        Assert.Equal(PackageCallbackCompletionState.Failed, limited.State);
        var second = (await auth.ReadAsync(default))!.Find("issued_two")!;
        Assert.Equal(first.Email, second.Email);
        Assert.False(second.Tokens!.CanUsePlan);
        Assert.Equal(first.ClientId, (await auth.GetActiveAsync(default))?.ClientId);
        var consent = await auth.StartAsync("consent", Redirect, second.ClientId, null, default);
        var query = HttpUtility.ParseQueryString(new Uri(consent).Query);
        Assert.Equal("consent", query["prompt"]);
        Assert.Equal(ChatGptOAuthClient.RequestedScopes, query["scope"]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => auth.CompleteAsync("consent",
            new Dictionary<string, string?> { ["state"] = query["state"], ["error"] = "access_denied" }, default));
        var cancel = await auth.StartAsync("cancel", Redirect, second.ClientId, null, default);
        auth.Cancel("cancel");
        await Assert.ThrowsAsync<InvalidOperationException>(() => issuer.Complete(auth, cancel, second.ClientId, second.Subject, usePlan: true));
        var mismatched = await auth.StartAsync("mismatch", Redirect, second.ClientId, null, default);
        await Assert.ThrowsAsync<InvalidDataException>(() => issuer.Complete(auth, mismatched, second.ClientId, "other-subject", usePlan: true));
        Assert.Equal(first.ClientId, (await auth.GetActiveAsync(default))?.ClientId);
        Assert.Equal(second.Tokens.AccessToken, (await auth.ReadAsync(default))!.Find(second.ClientId)?.Tokens?.AccessToken);

        var switching = await callback.StartCallbackAsync(new("switch", Redirect, parameters: new Dictionary<string, string>
        {
            ["sunder.callbackHost"] = "127.0.0.1", ["clientId"] = second.ClientId,
        }));
        Assert.NotNull(switching);
        Assert.Equal(second.ClientId, HttpUtility.ParseQueryString(new Uri(switching.LaunchUrl).Query)["client_id"]);
        var completed = await callback.CompleteCallbackAsync(issuer.Callback(switching.LaunchUrl, second.ClientId, second.Subject, usePlan: true));
        Assert.Equal(PackageCallbackCompletionState.Completed, completed.State);
        Assert.Equal(first.ClientId, (await auth.GetActiveAsync(default))?.ClientId);
        var exchanges = issuer.Exchanges;
        var operations = new OpenAiAuthOperationHandler(legacy, auth, new(() => throw new InvalidOperationException("Unexpected model request")));
        var choices = await operations.GetStatusAsync(refresh: false);
        Assert.Equal(2, choices.Accounts!.Select(a => a.Label).Distinct().Count());
        Assert.All(choices.Accounts!, a => Assert.DoesNotContain("registration", a.Label));
        await operations.RenameAccountAsync(second.ClientId, "Work", default);
        var selected = await operations.SelectAccountAsync(second.ClientId, default);
        Assert.Equal("Work · shared@example.test", selected.Accounts!.Single(a => a.ClientId == second.ClientId).Label);
        Assert.Equal(exchanges, issuer.Exchanges);
        var success = await auth.GetActiveAsync(default);
        Assert.NotNull(success);
        Assert.Equal(second.ClientId, success.ClientId);
        Assert.True(await auth.DisconnectAsync(first.ClientId, default));
        Assert.Equal((first.ClientId, first.Tokens!.RefreshToken), issuer.Revocation);
        var saved = (await auth.ReadAsync(default))!;
        Assert.Null(saved.Find(first.ClientId));
        Assert.Equal(success.Tokens!.AccessToken, saved.Find(success.ClientId)?.Tokens?.AccessToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => auth.StartAsync("again", Redirect, first.ClientId, null, default));
        await auth.DisconnectAsync(second.ClientId, default);
        Assert.Empty((await auth.ReadAsync(default))!.Accounts);
        Assert.False((await auth.ReadAsync(default))!.UsesLegacy);
        Assert.Equal(OpenAiAuthMode.ApiKey, await context.Settings.GetStoredValueAsync(OpenAiAuthMode.ConfigurationKey));
        Assert.Equal("embeddings-key", await context.Secrets.GetSecretAsync(OpenAiProviderConfiguration.ApiKeySecretKey));
    }

    [Theory]
    [InlineData("nonce")]
    [InlineData("audience")]
    [InlineData("expiry")]
    public async Task UnvalidatedIdentityCannotReplaceTheActiveConnection(string invalidClaim)
    {
        using var issuer = new TestIssuer();
        var auth = issuer.CreateAuthorization(new ProviderTestPackageContext(ProviderId));
        var existing = await issuer.Complete(auth, await auth.StartAsync("active", Redirect, null, null, default),
            "issued_active", "verified", usePlan: true);
        await auth.SelectAccountAsync(existing.ClientId, default);
        var attempt = await auth.StartAsync("new", Redirect, null, null, default);
        await Assert.ThrowsAsync<InvalidDataException>(() => issuer.Complete(auth, attempt, "issued_new", "new-subject",
            usePlan: true, invalidClaim: invalidClaim));
        var saved = (await auth.ReadAsync(default))!;
        Assert.Equal(existing.ClientId, Assert.Single(saved.Accounts).ClientId);
        Assert.Equal(existing.Tokens!.AccessToken, saved.Find(saved.ActiveClientId)?.Tokens?.AccessToken);
    }

    [Fact]
    public async Task RemovingThePayerDoesNotSubstituteAnotherRegistrationOrAnOlderCodexConnection()
    {
        var context = new ProviderTestPackageContext(ProviderId);
        await new CodexSessionStore(context.Secrets).SaveAsync(new("legacy-token", "legacy-refresh", DateTimeOffset.UtcNow.AddHours(1), "legacy-account"));
        using var issuer = new TestIssuer();
        using var legacy = new CodexConnectedAuthStrategy(context);
        var auth = issuer.CreateAuthorization(context);
        var operations = new OpenAiAuthOperationHandler(legacy, auth, new(() => throw new InvalidOperationException("Unexpected discovery")));
        var first = await issuer.Complete(auth, await auth.StartAsync("one", Redirect, null, "Laptop", default), "first", "one", true);
        var second = await issuer.Complete(auth, await auth.StartAsync("two", Redirect, null, "Office", default), "second", "two", true);
        Assert.Equal(OpenAiChatGptAccountOption.LegacyId, (await operations.GetStatusAsync(refresh: false)).ActiveClientId);
        await operations.SelectAccountAsync(first.ClientId, default);
        await operations.DisconnectAsync(first.ClientId);
        var saved = await operations.GetStatusAsync(refresh: false);
        Assert.Null(saved.ActiveClientId);
        Assert.False(saved.IsConnected);
        Assert.Equal([second.ClientId, OpenAiChatGptAccountOption.LegacyId], saved.Accounts!.Select(a => a.ClientId));
        using var http = new HttpClient(issuer, false);
        var provider = new OpenAiAgentProvider(new(context), legacy, new(legacy, http), new(), context);
        Assert.Empty(await provider.ListModelsAsync());
        Assert.Equal("openai-codex-auth-required", (await Assert.ThrowsAsync<Contracts.Models.AgentChatProviderException>(
            () => provider.CreateChatClientAsync(new("openai", "openai/gpt-5.6-luna")).AsTask())).ErrorCode);
        Assert.True((await operations.SelectAccountAsync(OpenAiChatGptAccountOption.LegacyId, default)).IsConnected);
    }

    [Fact]
    public async Task SwitchingPayerCompletesWhileAnotherWorkerRotatesThePreviousPayer()
    {
        var context = new ProviderTestPackageContext(ProviderId);
        using var issuer = new TestIssuer();
        var auth = issuer.CreateAuthorization(context);
        var second = await issuer.Complete(auth, await auth.StartAsync("two", Redirect, null, "Office", default), "second", "two", true);
        issuer.Now -= TimeSpan.FromHours(1);
        var first = await issuer.Complete(auth, await auth.StartAsync("one", Redirect, null, "Laptop", default), "first", "one", true);
        await auth.SelectAccountAsync(first.ClientId, default);
        issuer.Now += TimeSpan.FromHours(1);
        var rotation = auth.RefreshActiveAsync(default);
        await issuer.ReceivedRefresh.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var settings = issuer.CreateAuthorization(context);
            await settings.SelectAccountAsync(second.ClientId, default).WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally { issuer.ReleaseRefresh.TrySetResult(); }
        await rotation;
        var saved = await auth.ReadAsync(default);
        Assert.Equal(second.ClientId, saved!.ActiveClientId);
        Assert.Equal("rotated-access", saved.Find(first.ClientId)?.Tokens?.AccessToken);
    }

    [Fact]
    public async Task ConcurrentWorkersRotateOnceAndPersistReplacementAfterCallerCancellation()
    {
        var context = new ProviderTestPackageContext(ProviderId);
        using var issuer = new TestIssuer();
        var auth = issuer.CreateAuthorization(context);
        var original = await issuer.Complete(auth, await auth.StartAsync("rotate", Redirect, null, null, default),
            "issued_rotate", "subject", usePlan: true);
        await auth.SelectAccountAsync(original.ClientId, default);
        issuer.Now += TimeSpan.FromHours(1);
        using var cancelled = new CancellationTokenSource();
        var rotation = auth.GetActiveAsync(cancelled.Token);
        await issuer.ReceivedRefresh.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var secondWorker = issuer.CreateAuthorization(context);
        await secondWorker.RenameAccountAsync(original.ClientId, "Office", default).WaitAsync(TimeSpan.FromSeconds(2));
        var reader = secondWorker.GetActiveAsync(default);
        await cancelled.CancelAsync();
        issuer.ReleaseRefresh.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rotation);
        var updated = await reader.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, issuer.Refreshes);
        Assert.Equal(original.ClientId, updated?.ClientId);
        Assert.Equal(original.Tokens!.IdToken, updated!.Tokens!.IdToken);
        Assert.Equal("rotated-refresh", updated.Tokens.RefreshToken);
        Assert.Equal("Office", updated.Nickname);
        Assert.Equal("rotated-access", (await auth.GetActiveAsync(default))?.Tokens?.AccessToken);
    }

    private sealed class TestIssuer : HttpMessageHandler
    {
        private readonly RSA _key = RSA.Create(2048);
        private object? _tokenResponse;
        private string? _client, _redirect, _challenge;
        public int Exchanges { get; private set; }
        public int Refreshes { get; private set; }
        public (string?, string?) Revocation { get; private set; }
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public TaskCompletionSource ReceivedRefresh { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseRefresh { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ChatGptAuthorization CreateAuthorization(ProviderTestPackageContext context)
            => new(context, () => new HttpClient(this, disposeHandler: false), new Clock(this));

        public Task<ChatGptRegistration> Complete(ChatGptAuthorization auth, string launchUrl, string client,
            string subject, bool usePlan, bool omitCallbackClient = false, string? invalidClaim = null)
        {
            var callback = Callback(launchUrl, client, subject, usePlan, omitCallbackClient, invalidClaim);
            return auth.CompleteAsync(callback.CallbackSessionId, callback.QueryValues, default);
        }

        public PackageCallbackCompletionContext Callback(string launchUrl, string client, string subject,
            bool usePlan, bool omitCallbackClient = false, string? invalidClaim = null)
        {
            var query = HttpUtility.ParseQueryString(new Uri(launchUrl).Query);
            _client = client;
            _redirect = query["redirect_uri"];
            _challenge = query["code_challenge"];
            var issuedAt = DateTimeOffset.UtcNow;
            var identity = new
            {
                iss = ChatGptOAuthClient.Issuer, sub = subject, email = "shared@example.test",
                aud = invalidClaim == "audience" ? "other" : client,
                exp = issuedAt.AddMinutes(invalidClaim == "expiry" ? -5 : 20).ToUnixTimeSeconds(),
                nonce = invalidClaim == "nonce" ? "different" : query["nonce"],
            };
            var signed = Base64Url.EncodeToString("""{"alg":"RS256","kid":"fixture"}"""u8) + "."
                + Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(identity));
            _tokenResponse = new
            {
                token_type = "Bearer", access_token = "access-" + query["nonce"], refresh_token = "refresh-" + client,
                expires_in = 3600, scope = usePlan ? ChatGptOAuthClient.RequestedScopes : "openid profile email",
                id_token = signed + "." + Base64Url.EncodeToString(_key.SignData(Encoding.ASCII.GetBytes(signed),
                    HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)),
            };
            var values = new Dictionary<string, string?>
            {
                ["code"] = "fixture-code", ["state"] = query["state"], ["scope"] = ChatGptOAuthClient.RequestedScopes,
            };
            if (!omitCallbackClient) values["client_id"] = client;
            return new(query["state"]!.Split('.')[0], values);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("https://auth.openai.com", request.RequestUri!.GetLeftPart(UriPartial.Authority));
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal("/.well-known/jwks.json", request.RequestUri.AbsolutePath);
                var key = _key.ExportParameters(false);
                return Json(new { keys = new[] { new { kty = "RSA", kid = "fixture", use = "sig",
                    n = Base64Url.EncodeToString(key.Modulus!), e = Base64Url.EncodeToString(key.Exponent!) } } });
            }
            Assert.Equal(HttpMethod.Post, request.Method);
            var form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(token));
            if (request.RequestUri.AbsolutePath == "/api/accounts/oauth/revoke")
            {
                Assert.Equal("refresh_token", form["token_type_hint"]);
                Revocation = (form["client_id"], form["token"]);
                return new(HttpStatusCode.OK);
            }
            Assert.Equal("/api/accounts/oauth/token", request.RequestUri.AbsolutePath);
            Assert.Equal(_client, form["client_id"]);
            Assert.Equal(ChatGptOAuthClient.Resource, form["resource"]);
            Assert.Null(form["client_secret"]);
            if (form["grant_type"] == "refresh_token")
            {
                Assert.Equal("refresh-" + _client, form["refresh_token"]);
                Assert.Null(form["scope"]);
                Refreshes++;
                ReceivedRefresh.TrySetResult();
                await ReleaseRefresh.Task.WaitAsync(token);
                return Json(new { token_type = "Bearer", access_token = "rotated-access",
                    refresh_token = "rotated-refresh", expires_in = 3600 });
            }
            Assert.Equal("authorization_code", form["grant_type"]);
            Assert.Equal(_redirect, form["redirect_uri"]);
            Assert.Equal(_challenge, Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"]!))));
            Exchanges++;
            return Json(_tokenResponse!);
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
        protected override void Dispose(bool disposing)
        {
            if (disposing) _key.Dispose();
            base.Dispose(disposing);
        }
        private sealed class Clock(TestIssuer issuer) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => issuer.Now;
        }
    }
}
