extern alias WebWorker;

using System.Net;
using System.Text;
using System.Text.Json;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Logging;
using WebWorker::Sunder.Package.Agent.Tools.Web;
using WebWorker::Sunder.Package.Agent.Tools.Web.Backends;
using WebWorker::Sunder.Package.Agent.Tools.Web.Services;
using WebContext = WebWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Models.AgentToolExecutionContext;
using WebRequest = WebWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Models.AgentToolRequest;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class WebSearchServiceTests
{
    // These distinct chats start on Parallel in the five-provider pool.
    private static Guid ParallelChat(int number) => new(number * 20, 0, 0, new byte[8]);

    [Fact]
    public async Task AnonymousParallelSearchUsesStableSessionAndNormalizedBoundedResults()
    {
        using var fixture = new Fixture();
        var session = ParallelChat(1);
        fixture.Reply = (request, body) => Rpc(body, new
        {
            content = new[] { new { type = "text", text = "provider text is not the structured result" } },
            structuredContent = new { results = new[]
            {
                new { url = "https://example.test/a", title = "First", excerpts = new[] { "one", "two" } },
                new { url = "https://example.test/a", title = "Duplicate", excerpts = Array.Empty<string>() },
                new { url = "https://example.test/b", title = "Second", excerpts = new[] { "three" } },
            } },
        }, sse: true);

        var result = await fixture.Service.SearchAsync("current information", 1, session);
        await fixture.Service.SearchAsync("next query", 5, session);

        Assert.Equal("parallel", result.BackendId);
        var source = Assert.Single(result.Sources);
        Assert.Equal("First", source.Title);
        Assert.Equal("one\n\ntwo", source.Snippet);
        Assert.Contains("https://example.test/a", result.Content);
        Assert.DoesNotContain("provider text", result.Content);
        Assert.All(fixture.Requests, request =>
        {
            Assert.Equal("search.parallel.ai", request.Host);
            Assert.Null(request.Authorization);
            Assert.Equal("sunder-agent-web/1.0.0", request.UserAgent);
            Assert.Empty(request.Query);
        });
        Assert.Equal(2, fixture.Calls.Count);
        Assert.Equal(5, fixture.Requests.Count); // one handshake, discovery, two tools/call requests
        Assert.All(fixture.Calls, call => Assert.Equal(session.ToString("N"), call.Body.GetProperty("params").GetProperty("arguments").GetProperty("session_id").GetString()));
        var args = fixture.Calls[0].Body.GetProperty("params").GetProperty("arguments");
        Assert.Equal("current information", args.GetProperty("objective").GetString());
        Assert.Equal("current information", Assert.Single(args.GetProperty("search_queries").EnumerateArray()).GetString());
    }

    [Theory]
    [InlineData("auto", true, "exa")]
    [InlineData("exa", false, "exa")]
    [InlineData("parallel", true, "parallel")]
    [InlineData("invalid", false, "parallel")]
    public async Task SelectionHonorsPinnedProviderAndExistingExaCredentials(string selection, bool keyed, string expected)
    {
        using var fixture = new Fixture();
        fixture.Settings.Values["search.provider"] = selection;
        if (keyed) await fixture.Scope.Context.Secrets.SetSecretAsync("search.exa.apiKey", "exa-key");

        var result = await fixture.Service.SearchAsync("query", 5, null);

        Assert.Equal(expected, result.BackendId);
        Assert.Equal(expected, Assert.Single(fixture.Calls).Provider);
    }

    [Theory]
    [InlineData("seconds")]
    [InlineData("date")]
    [InlineData("invalid")]
    [InlineData("missing")]
    public async Task AutoFailsOverAndSharesCooldownUntilRetryAfterExpires(string header)
    {
        using var fixture = new Fixture();
        fixture.Reply = (request, body) => request.RequestUri!.Host == "search.parallel.ai"
            ? RateLimited(header switch
            {
                "seconds" => "120",
                "date" => fixture.Time.GetUtcNow().AddSeconds(120).ToString("R"),
                "invalid" => "not-a-period",
                _ => null,
            }) : Success(request, body);
        Assert.Equal("exa", (await fixture.Service.SearchAsync("first", 5, ParallelChat(1))).BackendId);
        Assert.Equal("exa", (await fixture.Service.SearchAsync("second", 5, ParallelChat(2))).BackendId);
        Assert.Equal(["parallel", "exa", "exa"], fixture.Calls.Select(call => call.Provider));

        fixture.Time.Advance(TimeSpan.FromSeconds(header is "seconds" or "date" ? 120 : 60));
        fixture.Reply = Success;
        Assert.Equal("exa", (await fixture.Service.SearchAsync("same chat after recovery", 5, ParallelChat(1))).BackendId);
        Assert.Equal("parallel", (await fixture.Service.SearchAsync("recovered", 5, null)).BackendId);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("false")]
    [InlineData("true")]
    [InlineData("rpc")]
    public async Task ExaQuotaGuidanceTriggersFailoverWithoutBecomingSuccessfulContent(string errorKind)
    {
        using var fixture = new Fixture();
        await fixture.Scope.Context.Secrets.SetSecretAsync("search.exa.apiKey", "exa-key");
        fixture.Reply = (request, body) =>
        {
            if (request.RequestUri!.Host != "mcp.exa.ai") return Success(request, body);
            const string quota = "You've hit Exa's free MCP rate limit. To continue using without limits, create your own Exa API key.";
            if (errorKind == "rpc") return Json(new { jsonrpc = "2.0", id = body.GetProperty("id").GetInt32(), error = new { code = -32000, message = quota } });
            var result = new Dictionary<string, object> { ["content"] = new[] { new { type = "text", text = quota } } };
            if (errorKind != "missing") result["isError"] = errorKind == "true";
            return Rpc(body, result);
        };

        var result = await fixture.Tool.ExecuteAsync(Context(ParallelChat(1)), Request());

        Assert.False(result.IsError);
        Assert.Equal("parallel", result.BackendId);
        Assert.DoesNotContain("free MCP rate limit", result.Content);
        Assert.Equal(["exa", "parallel"], fixture.Calls.Select(call => call.Provider));
    }

    [Fact]
    public async Task ConcurrentRateLimitResponsesCannotShortenSharedCooldown()
    {
        using var fixture = new Fixture();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        fixture.ReplyAsync = async (request, body, cancellationToken) =>
        {
            if (request.RequestUri!.Host != "search.parallel.ai") return Success(request, body);
            if (Interlocked.Increment(ref attempts) != 1) return RateLimited("120");
            firstStarted.TrySetResult();
            await releaseFirst.Task.WaitAsync(cancellationToken);
            return RateLimited("30");
        };
        var first = fixture.Service.SearchAsync("first session", 5, ParallelChat(1));
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("exa", (await fixture.Service.SearchAsync("second session", 5, ParallelChat(2))).BackendId);
        releaseFirst.TrySetResult();
        Assert.Equal("exa", (await first).BackendId);
        fixture.Time.Advance(TimeSpan.FromSeconds(45));
        Assert.Equal("exa", (await fixture.Service.SearchAsync("third session", 5, ParallelChat(3))).BackendId);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task ExhaustedProvidersFailClearlyAndDoNotRepeatRequestsDuringCooldown()
    {
        using var fixture = new Fixture();
        fixture.Reply = (request, _) => RateLimited(request.RequestUri!.Host == "mcp.firecrawl.dev" ? "25" : "180");
        var first = await fixture.Tool.ExecuteAsync(Context(), Request());
        var requestCount = fixture.Requests.Count;
        var second = await fixture.Tool.ExecuteAsync(Context(), Request());

        Assert.True(first.IsError);
        Assert.True(second.IsError);
        Assert.Equal("web-search-rate-limited", first.ErrorCode);
        Assert.Contains("All available web search providers", first.Content);
        Assert.Contains("00:00:25", first.Summary);
        Assert.Equal(first.Summary, second.Summary);
        Assert.Equal(requestCount, fixture.Requests.Count);
        Assert.Null(first.Sources);
        Assert.Equal(5, fixture.Calls.Count);
        Assert.Equal(5, fixture.Calls.Select(call => call.Provider).Distinct().Count());
    }

    [Fact]
    public async Task PinnedProviderDoesNotFailOverAndCredentialChangeRecoversImmediately()
    {
        using var fixture = new Fixture();
        fixture.Settings.Values["search.provider"] = "parallel";
        fixture.Reply = (_, _) => RateLimited("120");
        var limited = await fixture.Tool.ExecuteAsync(Context(), Request());
        Assert.True(limited.IsError);
        Assert.Equal("web-search-rate-limited", limited.ErrorCode);
        Assert.Equal("parallel", Assert.Single(fixture.Calls).Provider);

        const string key = "parallel-secret-canary";
        await fixture.Scope.Context.Secrets.SetSecretAsync("search.parallel.apiKey", key);
        fixture.Reply = Success;
        Assert.False((await fixture.Tool.ExecuteAsync(Context(), Request())).IsError);
        Assert.All(fixture.Requests.Skip(4), request => Assert.Equal("Bearer " + key, request.Authorization));
        Assert.All(fixture.Requests, request => Assert.DoesNotContain(key, request.Query));
        fixture.Reply = (_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent(key) };
        var failure = await fixture.Tool.ExecuteAsync(Context(), Request());
        Assert.True(failure.IsError);
        Assert.DoesNotContain(key, failure.Content);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(500)]
    [InlineData(200)]
    public async Task AuthenticationServerAndMalformedResponsesDoNotTriggerFailover(int status)
    {
        using var fixture = new Fixture();
        fixture.Reply = (_, body) => status == 200
            ? Rpc(body, new { content = Array.Empty<object>(), structuredContent = new { results = new[] { new { url = "file:///private", excerpts = Array.Empty<string>() } } } })
            : new HttpResponseMessage((HttpStatusCode)status);

        var result = await fixture.Tool.ExecuteAsync(Context(), Request());

        Assert.True(result.IsError);
        Assert.Equal(status == 401 ? "web-search-auth" : "web-search-http", result.ErrorCode);
        Assert.Equal("parallel", result.BackendId);
        Assert.Equal("parallel", Assert.Single(fixture.Calls).Provider);
    }

    [Fact]
    public async Task ParallelBoundsTitlesExcerptsAndModelContent()
    {
        using var fixture = new Fixture();
        fixture.Reply = (_, body) => Rpc(body, new
        {
            content = Array.Empty<object>(),
            structuredContent = new { results = Enumerable.Range(0, 10).Select(index => new
            {
                url = $"https://example.test/{index}", title = new string('t', 600),
                excerpts = new[] { new string('x', 20_000) },
            }).ToArray() },
        });

        var result = await fixture.Service.SearchAsync("bounded", 10, null);

        Assert.True(result.WasTruncated);
        Assert.InRange(result.Content!.Length, 1, ExaWebSearchBackend.MaximumDisplayChars);
        Assert.All(result.Sources, source => { Assert.Equal(512, source.Title.Length); Assert.Equal(4_096, source.Snippet!.Length); });
    }

    [Fact]
    public async Task CallerCancellationReachesParallelAndNeverStartsFallback()
    {
        using var fixture = new Fixture();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.WaitForCancellation = started;
        using var cancellation = new CancellationTokenSource();
        var task = fixture.Service.SearchAsync("cancel", 5, null, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal("parallel", Assert.Single(fixture.Calls).Provider);
    }

    [Theory]
    [InlineData("initialize", false)]
    [InlineData("initialize", true)]
    [InlineData("tools/list", false)]
    [InlineData("tools/list", true)]
    [InlineData("tools/call", false)]
    [InlineData("tools/call", true)]
    public async Task ParallelQuotaInSuccessEnvelopeReachesToolAndPresentation(string stage, bool sse)
    {
        using var fixture = new Fixture();
        fixture.Settings.Values["search.provider"] = "parallel";
        fixture.Intercept = (_, body) => body.GetProperty("method").GetString() == stage
            ? QuotaResponse(body, sse) : null;

        var result = await fixture.Tool.ExecuteAsync(Context(ParallelChat(1)), Request());
        Assert.True(result.IsError);
        Assert.Equal(("parallel", "web-search-rate-limited"), (result.BackendId, result.ErrorCode));
        Assert.Contains("Parallel free-tier search limit reached", result.Summary);
        Assert.Contains("00:01:13", result.Summary);
        Assert.Contains(stage, result.Content);
        Assert.DoesNotContain("-32000", result.Summary);
        Assert.DoesNotContain("secret-canary", JsonSerializer.Serialize(result));
        using var payload = JsonDocument.Parse(result.StructuredPayloadJson!);
        var failure = payload.RootElement.GetProperty("failure");
        Assert.Equal((stage, 200, -32000), (failure.GetProperty("stage").GetString(),
            failure.GetProperty("httpStatus").GetInt32(), failure.GetProperty("rpcCode").GetInt32()));
        Assert.Equal(fixture.Time.GetUtcNow().AddSeconds(73), failure.GetProperty("retryAt").GetDateTimeOffset());
        var presentation = fixture.Tool.ResolveToolPresentation(new WebWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Models.AgentToolPresentationRequest
        {
            ToolId = "web_search", ArgumentsJson = Request().ArgumentsJson, ResultSummary = result.Summary,
            TextContent = result.Content, StructuredPayloadJson = result.StructuredPayloadJson, BackendId = result.BackendId,
            IsError = true, ErrorCode = result.ErrorCode,
        });
        Assert.Equal(result.Summary, presentation!.HeaderText);
        Assert.Contains(stage, presentation.DetailMarkdown);
        var calls = fixture.Requests.Count;
        Assert.Equal(result.Summary, (await fixture.Tool.ExecuteAsync(Context(), Request())).Summary);
        Assert.Equal(calls, fixture.Requests.Count);
    }

    private static HttpResponseMessage QuotaResponse(JsonElement body, bool sse)
    {
        var response = Json(new { jsonrpc = "2.0", id = body.GetProperty("id").GetInt32(),
            error = new { code = -32000, message = "You've hit the free-tier rate limit for Parallel MCP. Connect using secret-canary." } }, sse);
        response.Headers.Add("Retry-After", "73");
        return response;
    }

    [Fact]
    public async Task AutoReachesTavilyInOneToolResultAndKeepsItForTheChat()
    {
        using var fixture = new Fixture();
        var chat = ParallelChat(1);
        fixture.Intercept = (request, body) => request.RequestUri!.Host switch
        {
            "search.parallel.ai" => QuotaResponse(body, false),
            "mcp.exa.ai" => RateLimited("120"),
            _ => null,
        };
        var result = await fixture.Tool.ExecuteAsync(Context(chat), Request());
        Assert.False(result.IsError, result.Content);
        Assert.Equal("tavily", result.BackendId);
        Assert.Equal("Search completed with Tavily.", result.Summary);
        Assert.Equal("Tavily excerpt", Assert.Single(result.Sources!).Snippet);
        using var payload = JsonDocument.Parse(result.StructuredPayloadJson!);
        Assert.Equal(["parallel", "exa"], payload.RootElement.GetProperty("routing").EnumerateArray()
            .Select(row => row.GetProperty("backendId").GetString()));
        fixture.Time.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal("tavily", (await fixture.Tool.ExecuteAsync(Context(chat), Request())).BackendId);
        Assert.Equal(["search.parallel.ai", "mcp.exa.ai", "api.tavily.com", "api.tavily.com"],
            fixture.Requests.Select(r => r.Host));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OtherRpcAndToolErrorsDoNotRotateOrEchoUpstreamText(bool toolError)
    {
        using var fixture = new Fixture();
        fixture.Reply = (_, body) => toolError
            ? Rpc(body, new { isError = true, content = new[] { new { type = "text", text = "secret-canary" } } })
            : Json(new { jsonrpc = "2.0", id = body.GetProperty("id").GetInt32(), error = new { code = -32000, message = "secret-canary" } });
        var result = await fixture.Tool.ExecuteAsync(Context(), Request());
        Assert.Equal(("parallel", "web-search-provider-error"), (result.BackendId, result.ErrorCode));
        Assert.Contains("Parallel couldn’t complete the search", result.Summary);
        Assert.DoesNotContain("secret-canary", JsonSerializer.Serialize(result));
        Assert.DoesNotContain("limit", result.Summary);
        Assert.Single(fixture.Calls);
    }

    [Theory]
    [InlineData("tavily", false)]
    [InlineData("tavily", true)]
    [InlineData("firecrawl", false)]
    [InlineData("firecrawl", true)]
    [InlineData("tinyfish", false)]
    [InlineData("tinyfish", true)]
    public async Task AdditionalProvidersUseOnlyTheirOwnAuthAndReturnSources(string provider, bool keyed)
    {
        using var fixture = new Fixture();
        fixture.Settings.Values["search.provider"] = provider;
        if (keyed) await fixture.Scope.Context.Secrets.SetSecretAsync($"search.{provider}.apiKey", "secret-canary");
        var result = await fixture.Tool.ExecuteAsync(Context(ParallelChat(1)), Request());
        Assert.False(result.IsError, result.Content);
        Assert.Equal(provider, result.BackendId);
        var source = Assert.Single(result.Sources!);
        Assert.Equal(WebSearchFailure.Name(provider) + " excerpt", source.Snippet);
        Assert.Equal("https://example.test/source", source.Url);
        Assert.DoesNotContain("secret-canary", JsonSerializer.Serialize(result));
        Assert.All(fixture.Requests, request =>
        {
            Assert.Equal(keyed && provider != "tinyfish" ? "Bearer secret-canary" : null, request.Authorization);
            Assert.Equal(keyed && provider == "tinyfish" ? "secret-canary" : null, request.ApiKey);
            Assert.Equal(!keyed && provider != "firecrawl" ? "keyless" : null, request.AccessMode);
            Assert.Empty(request.Query);
        });
        Assert.Equal(provider == "tavily" ? ["search"] : new[] { "initialize", "notifications/initialized", "tools/list", "tools/call" },
            fixture.Requests.Select(r => r.Method));
    }

    [Fact]
    public async Task ExpiredMcpSessionReinitializesOnceAndNewKeyDoesNotReuseSession()
    {
        using var fixture = new Fixture();
        fixture.Settings.Values["search.provider"] = "parallel";
        var chat = ParallelChat(1);
        await fixture.Service.SearchAsync("first", 5, chat);
        var expired = false;
        fixture.Intercept = (_, body) =>
        {
            if (expired || body.GetProperty("method").GetString() != "tools/call") return null;
            expired = true;
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };
        await fixture.Service.SearchAsync("expired", 5, chat);
        await fixture.Scope.Context.Secrets.SetSecretAsync("search.parallel.apiKey", "new-key");
        await fixture.Service.SearchAsync("rekeyed", 5, chat);
        Assert.Equal(3, fixture.Requests.Count(r => r.Method == "initialize"));
        Assert.Equal("initialize", fixture.Requests.First(r => r.Authorization is not null).Method);
        fixture.Intercept = (_, body) => body.GetProperty("method").GetString() == "tools/call"
            ? new HttpResponseMessage(HttpStatusCode.NotFound) : null;
        Assert.Equal("web-search-http", (await fixture.Tool.ExecuteAsync(Context(chat), Request())).ErrorCode);
        Assert.Equal(4, fixture.Requests.Count(r => r.Method == "initialize"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewChatsDistributeAcrossEquallyPreferredProviders(bool keyed)
    {
        using var fixture = new Fixture();
        string[] expected = keyed ? ["parallel", "firecrawl"] : ["parallel", "exa", "tavily", "firecrawl", "tinyfish"];
        if (keyed)
            foreach (var id in expected) await fixture.Scope.Context.Secrets.SetSecretAsync($"search.{id}.apiKey", "key");
        var firstChoices = new List<string>();
        for (var index = 0; index < expected.Length; index++)
        {
            var chat = new Guid(index, 0, 0, new byte[8]);
            var first = await fixture.Service.SearchAsync("first", 1, chat);
            firstChoices.Add(first.BackendId);
            Assert.Equal(first.BackendId, (await fixture.Service.SearchAsync("next", 1, chat)).BackendId);
        }
        Assert.Equal(expected, firstChoices);
    }

    [Theory]
    [InlineData("tavily", 432)]
    [InlineData("tavily", 433)]
    [InlineData("firecrawl", 402)]
    public async Task PinnedPlanLimitsHonorProviderReset(string provider, int status)
    {
        using var fixture = new Fixture();
        fixture.Settings.Values["search.provider"] = provider;
        var reset = fixture.Time.GetUtcNow().AddHours(1);
        fixture.Intercept = (_, _) =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)status);
            response.Headers.Add("X-RateLimit-Reset", reset.ToUnixTimeSeconds().ToString());
            response.Headers.Add("Retry-After", "15");
            return response;
        };
        var result = await fixture.Tool.ExecuteAsync(Context(), Request());
        Assert.Equal("web-search-quota-exceeded", result.ErrorCode);
        Assert.Contains("01:00:00", result.Summary);
        Assert.Contains($"HTTP {status}", result.Content);
        fixture.Time.Advance(TimeSpan.FromMinutes(16));
        Assert.Equal(result.Summary, (await fixture.Tool.ExecuteAsync(Context(), Request())).Summary);
        Assert.Single(fixture.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirecrawlReportsConfirmedLimitInRpcOrToolError(bool rpc)
    {
        using var fixture = new Fixture();
        fixture.Settings.Values["search.provider"] = "firecrawl";
        var reset = fixture.Time.GetUtcNow().AddMinutes(5);
        fixture.Reply = (_, body) => rpc
            ? Json(new { jsonrpc = "2.0", id = body.GetProperty("id").GetInt32(),
                error = new { code = -32000, message = "upstream-canary", data = new { statusCode = 429, resetsAt = reset } } })
            : Rpc(body, new { isError = true, content = new[] { new { type = "text", text = "Error: Rate limit exceeded" } } });
        var result = await fixture.Tool.ExecuteAsync(Context(), Request());
        Assert.Equal("web-search-rate-limited", result.ErrorCode);
        Assert.Contains(rpc ? "00:05:00" : "00:01:00", result.Summary);
        Assert.DoesNotContain("upstream-canary", JsonSerializer.Serialize(result));
    }

    [Fact]
    public async Task FallbackUsesTheRemainingDeadlineAndStopsBeforeAnotherProvider()
    {
        using var fixture = new Fixture();
        fixture.ReplyAsync = (request, _, token) =>
        {
            if (request.RequestUri!.Host == "search.parallel.ai") return Task.FromResult(RateLimited("60"));
            fixture.Time.ExpireDeadline!();
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The backend didn't receive the shared deadline.");
        };
        var result = await fixture.Tool.ExecuteAsync(Context(), Request());
        Assert.Equal(("exa", "web-search-timeout"), (result.BackendId, result.ErrorCode));
        Assert.Contains("tools/call", result.Content);
        Assert.Equal(1, fixture.Time.Deadlines);
        Assert.Equal(["parallel", "exa"], fixture.Calls.Select(c => c.Provider));
    }

    [Fact]
    public async Task AuthenticatedTinyFishRequiresANegotiatedSession()
    {
        using var fixture = new Fixture { Stateless = true };
        fixture.Settings.Values["search.provider"] = "tinyfish";
        await fixture.Scope.Context.Secrets.SetSecretAsync("search.tinyfish.apiKey", "tinyfish-canary");
        var result = await fixture.Tool.ExecuteAsync(Context(), Request());
        Assert.True(result.IsError);
        Assert.Equal("tinyfish", result.BackendId);
        Assert.Contains("initialize", result.Content);
        Assert.DoesNotContain("tinyfish-canary", JsonSerializer.Serialize(result));
        Assert.Equal("initialize", Assert.Single(fixture.Requests).Method);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StatelessMcpRefreshesOnlyDiscoveryIfToolsCanChange(bool listCanChange)
    {
        using var fixture = new Fixture { Stateless = true, ListCanChange = listCanChange };
        fixture.Settings.Values["search.provider"] = "firecrawl";
        var chat = ParallelChat(1);
        await fixture.Service.SearchAsync("first", 3, chat);
        await fixture.Service.SearchAsync("follow-up", 3, chat);
        Assert.Equal(listCanChange ? ["tools/list", "tools/call"] : new[] { "tools/call" },
            fixture.Requests.Skip(4).Select(r => r.Method));
        if (listCanChange)
        {
            fixture.Intercept = (_, body) => body.GetProperty("method").GetString() == "tools/list"
                ? Rpc(body, new { tools = Array.Empty<object>() }) : null;
            var before = fixture.Requests.Count;
            var removed = await fixture.Tool.ExecuteAsync(Context(chat), Request());
            Assert.True(removed.IsError);
            Assert.Contains("does not advertise firecrawl_search", removed.Content);
            Assert.Equal("tools/list", Assert.Single(fixture.Requests.Skip(before)).Method);
        }
    }

    private static WebRequest Request() => new() { ToolId = "web_search", ArgumentsJson = "{\"query\":\"query\"}" };

    private static WebContext Context(Guid? sessionId = null) => new()
    {
        SessionId = sessionId, AllowOutsideConfiguredScope = false, ApprovedResourceCapabilities = [],
        ApprovedResourceClaims = [], ApprovedResourceReferences = [], TranscriptEpoch = 0,
    };

    private static HttpResponseMessage RateLimited(string? retryAfter)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        if (retryAfter is not null) response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
        return response;
    }

    private static HttpResponseMessage Success(HttpRequestMessage request, JsonElement body)
    {
        var rows = new[] { new { url = "https://example.test/source", title = "Source", content = "Tavily excerpt",
            description = "Firecrawl excerpt", snippet = "TinyFish excerpt" } };
        return request.RequestUri!.Host switch
        {
            "api.tavily.com" => Json(new { results = rows }),
            "mcp.firecrawl.dev" => Rpc(body, new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(new { success = true, data = new { web = rows } }) } } }),
            "agent.tinyfish.ai" => Rpc(body, new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(new { results = rows }) } } }),
            "mcp.exa.ai" => Rpc(body, new { content = new[] { new { type = "text", text = "Result https://example.test/exa" } } }),
            _ => Rpc(body, new { content = Array.Empty<object>(), structuredContent = new { results = new[] { new { url = "https://example.test/parallel", title = "Parallel result", excerpts = new[] { "current information" } } } } }),
        };
    }

    private static HttpResponseMessage Rpc(JsonElement body, object result, bool sse = false)
        => Json(new { jsonrpc = "2.0", id = body.GetProperty("id").GetInt32(), result }, sse);

    private static HttpResponseMessage Json(object value, bool sse = false)
    {
        var json = JsonSerializer.Serialize(value);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse ? "event: message\ndata: " + json + "\n\n" : json, Encoding.UTF8,
                sse ? "text/event-stream" : "application/json"),
        };
    }

    private sealed class Fixture : IDisposable
    {
        public RegressionTestPackageScope Scope { get; } = RegressionTestPackageScope.Create();
        public MemorySettings Settings { get; } = new();
        public TestTime Time { get; } = new();
        public List<RequestSnapshot> Requests { get; } = [];
        public List<(string Provider, JsonElement Body)> Calls { get; } = [];
        public Func<HttpRequestMessage, JsonElement, HttpResponseMessage> Reply { get; set; } = Success;
        public Func<HttpRequestMessage, JsonElement, HttpResponseMessage?>? Intercept { get; set; }
        public bool Stateless { get; init; }
        public bool ListCanChange { get; init; }
        public Func<HttpRequestMessage, JsonElement, CancellationToken, Task<HttpResponseMessage>>? ReplyAsync { get; set; }
        public TaskCompletionSource? WaitForCancellation { get; set; }
        public WebSearchService Service { get; }
        public WebSearchTool Tool { get; }
        private readonly HttpClient _http;
        private readonly ExaWebSearchBackend _exa;
        private readonly ParallelWebSearchBackend _parallel;

        public Fixture()
        {
            var settings = new WebToolsSettingsService(new SettingsContext(Scope.Context, Settings));
            _http = new HttpClient(new Handler(this)) { Timeout = Timeout.InfiniteTimeSpan };
            _exa = new ExaWebSearchBackend(settings, _http);
            _parallel = new ParallelWebSearchBackend(settings, _http);
            Service = new WebSearchService(_exa, _parallel, settings, Time, _http);
            Tool = new WebSearchTool(Service, settings);
        }

        public void Dispose() { _exa.Dispose(); _parallel.Dispose(); _http.Dispose(); Scope.Dispose(); }
    }

    private sealed record RequestSnapshot(string Host, string Query, string? Authorization, string UserAgent, string Method,
        string? ApiKey, string? AccessMode);

    private sealed class Handler(Fixture fixture) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var body = document.RootElement;
            var method = body.TryGetProperty("method", out var name) ? name.GetString()! : "search";
            fixture.Requests.Add(new(request.RequestUri!.Host, request.RequestUri.Query,
                request.Headers.Authorization?.ToString(), request.Headers.UserAgent.ToString(), method, Header("X-API-Key"),
                Header("X-Tavily-Access-Mode") ?? Header("X-TinyFish-Access-Mode")));
            string? Header(string header) => request.Headers.TryGetValues(header, out var values) ? Assert.Single(values) : null;
            Assert.Contains("application/json", request.Headers.Accept.ToString());
            if (fixture.Intercept?.Invoke(request, body) is { } injected) return injected;
            if (request.RequestUri.Host == "api.tavily.com")
            {
                fixture.Calls.Add(("tavily", body.Clone()));
                return fixture.Reply(request, body);
            }
            Assert.Equal(method, Assert.Single(request.Headers.GetValues("Mcp-Method")));
            var negotiatedVersion = request.RequestUri.Host == "agent.tinyfish.ai" ? "2025-11-25" : "2025-06-18";
            if (method != "initialize")
            {
                Assert.Equal(negotiatedVersion, Assert.Single(request.Headers.GetValues("MCP-Protocol-Version")));
                Assert.Equal(fixture.Stateless ? null : "test-session", Header("MCP-Session-Id"));
            }
            switch (method)
            {
                case "initialize":
                    var response = Rpc(body, new { protocolVersion = negotiatedVersion, capabilities = new { tools = new { listChanged = fixture.ListCanChange } } });
                    if (!fixture.Stateless) response.Headers.Add("MCP-Session-Id", "test-session");
                    return response;
                case "notifications/initialized":
                    return new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new ByteArrayContent([]) };
                case "tools/list":
                    return Rpc(body, new { tools = new[] { new { name = request.RequestUri.Host switch
                    {
                        "mcp.exa.ai" => "web_search_exa", "mcp.firecrawl.dev" => "firecrawl_search",
                        "agent.tinyfish.ai" => "search", _ => "web_search",
                    } } } });
                case "tools/call":
                    fixture.Calls.Add((request.RequestUri.Host switch
                    {
                        "mcp.exa.ai" => "exa", "mcp.firecrawl.dev" => "firecrawl",
                        "agent.tinyfish.ai" => "tinyfish", _ => "parallel",
                    }, body.Clone()));
                    if (fixture.WaitForCancellation is { } started)
                    {
                        started.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    }
                    return fixture.ReplyAsync is { } reply
                        ? await reply(request, body, cancellationToken) : fixture.Reply(request, body);
                default: throw new InvalidOperationException(method);
            }
        }
    }

    private sealed class TestTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 10, 12, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
        public Action? ExpireDeadline { get; private set; }
        public int Deadlines { get; private set; }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(TimeSpan.FromSeconds(30), dueTime);
            Deadlines++;
            ExpireDeadline = () => callback(state);
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    private sealed class MemorySettings : IPackageSettings
    {
        public Dictionary<string, string> Values { get; } = [];
        public Task<string?> GetValueAsync(string key, CancellationToken cancellationToken = default)
            => Task.FromResult(Values.GetValueOrDefault(key));
        public Task<string?> GetStoredValueAsync(string key, CancellationToken cancellationToken = default) => GetValueAsync(key, cancellationToken);
        public Task SetValueAsync(string key, string value, CancellationToken cancellationToken = default) { Values[key] = value; return Task.CompletedTask; }
        public Task DeleteValueAsync(string key, CancellationToken cancellationToken = default) { Values.Remove(key); return Task.CompletedTask; }
    }

    private sealed class SettingsContext(IPackageContext inner, IPackageSettings settings) : IPackageContext
    {
        public string PackageId => inner.PackageId;
        public string Version => inner.Version;
        public string ContentRootPath => inner.ContentRootPath;
        public IPackageStorageContext Storage => inner.Storage;
        public IPackageSettings Settings => settings;
        public IPackageSecrets Secrets => inner.Secrets;
        public IPackageLogging Logging => inner.Logging;
    }
}
