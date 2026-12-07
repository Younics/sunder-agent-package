using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Sunder.Package.Agent.Tools.Web.Backends;

// All text in this record is authored here. It goes into both model context and
// the transcript; upstream error messages can contain keys, URLs or instructions.
internal sealed record WebSearchFailure(
    string BackendId, string Stage, string Code, string Message,
    int? HttpStatus = null, int? RpcCode = null, DateTimeOffset? RetryAt = null)
{
    internal const string RateLimited = "web-search-rate-limited";
    internal const string QuotaExceeded = "web-search-quota-exceeded";
    internal bool CanFailOver => Code is RateLimited or QuotaExceeded;

    internal static string Name(string id) => id switch
    {
        "exa" => "Exa", "parallel" => "Parallel", "tavily" => "Tavily",
        "firecrawl" => "Firecrawl", "tinyfish" => "TinyFish", _ => "Web search",
    };

    internal static string Operation(string stage) => stage switch
    {
        "initialize" => "initialize its search connection",
        "notifications/initialized" => "finish initializing its search connection",
        "tools/list" => "list its search tools",
        _ => "complete the search",
    };

    internal static bool IsFreeTierLimit(string backend, string? text) => backend switch
    {
        "parallel" => text?.TrimStart().StartsWith("You've hit the free-tier rate limit for Parallel MCP.", StringComparison.Ordinal) == true,
        "exa" => text?.TrimStart().StartsWith("You've hit Exa's free MCP rate limit.", StringComparison.Ordinal) == true,
        _ => false,
    };

    internal static WebSearchException FromProvider(string backend, string stage, string? message, int? rpcCode,
        WebSearchResponseStatus response, JsonElement? data = null)
    {
        var name = Name(backend);
        if (IsFreeTierLimit(backend, message))
            return Create(RateLimited, $"{name} free-tier search limit reached.");

        // Inspect explicit error fields only. Search snippets and a generic
        // JSON-RPC server error (-32000) are not evidence of quota exhaustion.
        var status = StructuredWebSearchResults.Property(data, "statusCode") is { ValueKind: JsonValueKind.Number } field
            && field.TryGetInt32(out var number) ? number : rpcCode;
        if (status == 429 || (backend == "firecrawl" && message?.Trim() == "Error: Rate limit exceeded"))
            return Create(RateLimited, $"{name} search rate limit reached.");
        if (status == 402 || (backend == "tavily" && status is 432 or 433))
            return Create(QuotaExceeded, $"{name} search credits or plan allowance exhausted.");
        if (status is 401 or 403)
            return Create("web-search-auth", $"{name} denied search access. Check its Web Tools credentials.");

        var summary = rpcCode switch
        {
            -32601 => $"{name} does not support the requested search operation.",
            -32602 => $"{name} rejected the search parameters.",
            _ => $"{name} couldn’t {Operation(stage)}.",
        };
        return Create("web-search-provider-error", summary);

        WebSearchException Create(string code, string text)
        {
            var reset = response.ResetAt;
            if (StructuredWebSearchResults.Property(data, "resetsAt") is { ValueKind: JsonValueKind.String } timestamp
                && timestamp.TryGetDateTimeOffset(out var at) && (reset is null || at > reset))
                reset = at;
            return new(new(backend, stage, code, text, response.HttpStatus, rpcCode),
                response.RetryAfter, reset);
        }
    }

    internal static void EnsureHttpSuccess(HttpResponseMessage response, string backend, string stage)
    {
        if (response.IsSuccessStatusCode) return;
        var status = (int)response.StatusCode;
        var name = Name(backend);
        var (code, message) = response.StatusCode switch
        {
            HttpStatusCode.TooManyRequests => (RateLimited, $"{name} search rate limit reached."),
            HttpStatusCode.PaymentRequired => (QuotaExceeded, $"{name} search credits or plan allowance exhausted."),
            (HttpStatusCode)432 or (HttpStatusCode)433 when backend == "tavily" => (QuotaExceeded, "Tavily search plan allowance exhausted."),
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                ("web-search-auth", $"{name} denied search access (HTTP {status}). Check its Web Tools credentials."),
            _ => ("web-search-http", $"{name} couldn’t {Operation(stage)} (HTTP {status})."),
        };
        var details = WebSearchResponseStatus.From(response);
        throw new WebSearchException(new(backend, stage, code, message, status), details.RetryAfter, details.ResetAt);
    }
}

internal sealed record WebSearchResponseStatus(int HttpStatus, RetryConditionHeaderValue? RetryAfter, DateTimeOffset? ResetAt)
{
    internal static WebSearchResponseStatus From(HttpResponseMessage response)
    {
        DateTimeOffset? reset = null;
        if (response.Headers.TryGetValues("X-RateLimit-Reset", out var values)
            && long.TryParse(values.FirstOrDefault(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var epoch) && epoch is >= 0 and <= 253402300799)
            reset = DateTimeOffset.FromUnixTimeSeconds(epoch);
        return new((int)response.StatusCode, response.Headers.RetryAfter, reset);
    }
}

internal sealed class WebSearchException(WebSearchFailure failure, RetryConditionHeaderValue? retryAfter = null,
    DateTimeOffset? reset = null)
    : Exception(failure.Message)
{
    internal WebSearchFailure Failure { get; } = failure;
    internal IReadOnlyList<WebSearchFailure> Providers { get; init; } = [];

    internal WebSearchFailure WithRetryTime(DateTimeOffset now)
    {
        var deadline = retryAfter?.Date;
        if (retryAfter?.Delta is { } delay)
            deadline = delay > DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + delay;
        if (reset > now && (deadline is null || reset > deadline)) deadline = reset;
        deadline ??= now.AddSeconds(Failure.Code == WebSearchFailure.QuotaExceeded ? 900 : 60);
        return Failure with { RetryAt = deadline > now ? deadline.Value.ToUniversalTime() : now };
    }
}
