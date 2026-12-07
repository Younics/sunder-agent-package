using System.Text.Json;
using Sunder.Generated.Packages.Younics_Ai_Agent_Models;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Shared.Presentation;
using Sunder.Package.Agent.Tools.Web.Backends;
using Sunder.Package.Agent.Tools.Web.Services;

namespace Sunder.Package.Agent.Tools.Web;

public sealed class WebSearchTool(WebSearchService webSearchService, WebToolsSettingsService settingsService)
{
    private readonly WebSearchService _webSearchService = webSearchService;
    private readonly WebToolsSettingsService _settingsService = settingsService;

    public AgentToolDescriptor Descriptor { get; } = new()
    {
        ToolId = "web_search", DisplayName = "Web Search",
        Description = "Search the web using the configured provider and return source links and excerpts. Auto mode supports free search and rate-limit failover.",
        IsReadOnly = true, RequiresNetwork = true, SourceKind = "web", SourceId = "web-tools", SourceDisplayName = "Web Tools",
        ArgumentsJsonSchema =
        """
        {
          "type": "object",
          "properties": {
            "query": {
              "type": "string",
              "description": "Search query to send to the configured backend."
            },
            "maxResults": {
              "type": "integer",
              "minimum": 1,
              "maximum": 10,
              "description": "Optional maximum number of results to return."
            }
          },
          "required": ["query"],
          "additionalProperties": false
        }
        """,
        Aliases = null, SelectionScope = AgentToolSelectionScope.Tool, SelectionGroupId = null,
        SelectionGroupDisplayName = null, SelectionGroupDescription = null, SelectionGroupAllowsBulkSelection = true, RuntimeInstructions = null,
        ActivationRequirement = null, Priority = AgentToolPriority.Medium,
        ConcurrencyMode = AgentToolConcurrencyMode.Sequential,
    };

    public AgentToolPresentation? ResolveToolPresentation(AgentToolPresentationRequest request)
    {
        if (!string.Equals(request.ToolId, Descriptor.ToolId, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var parsed = TryParseArguments(request.ArgumentsJson, out var args, out var error);
        return new AgentToolPresentation
        {
            HeaderText = request.ResultSummary ?? (parsed ? args.Query : null),
            DetailMarkdown = !parsed
                ? AgentToolPresentationMarkdown.BuildRawRequestMarkdown(request.ArgumentsJson, error)
                : AgentToolPresentationMarkdown.BuildRequestMarkdown(
                     ("Query", args.Query),
                     ("Max results", args.MaxResults?.ToString()),
                     ("Provider routing", ReadRoutingDetail(request.StructuredPayloadJson))),
            OutputText = request.TextContent,
        };
    }

    public async ValueTask<AgentToolReadiness> GetReadinessAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await _webSearchService.GetReadinessAsync(cancellationToken);
    }

    public async ValueTask<AgentToolResult> ExecuteAsync(
        AgentToolExecutionContext context,
        AgentToolRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!TryParseArguments(request.ArgumentsJson, out var arguments, out var error))
        {
            return Failure(error!, error!, "web-search-args");
        }

        if (string.IsNullOrWhiteSpace(arguments.Query))
        {
            return Failure("The query parameter is required.", "The `query` parameter is required.", "web-search-query-required");
        }

        try
        {
            var result = await _webSearchService.SearchAsync(
                arguments.Query,
                arguments.MaxResults ?? await _settingsService.GetDefaultMaxResultsAsync(cancellationToken),
                context.SessionId,
                cancellationToken);
            return new AgentToolResult
            {
                ToolId = Descriptor.ToolId, Summary = result.Summary, Content = result.Content,
                StructuredPayloadJson = result.StructuredPayloadJson, Sources = result.Sources,
                WasTruncated = result.WasTruncated, BackendId = result.BackendId, IsError = false, ErrorCode = null,
                PresentationPayloadJson = null, RequiresPromptContextRefresh = false,
            };
        }
        catch (WebSearchException ex)
        {
            var failure = ex.Failure;
            var summary = failure.Message + (failure.RetryAt is { } retry ? $" Try again at {retry:u}." : "");
            var routing = ex.Providers.Count > 0 ? ex.Providers : [failure];
            var payload = JsonSerializer.Serialize(new { failure, routing }, JsonSerializerOptions.Web);
            return Failure(summary, $"{summary}\n\n{string.Join("\n", routing.Select(FormatDiagnostic))}", failure.Code,
                backend: failure.BackendId, payload: payload);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failure("Web search timed out.", "The search deadline expired.", "web-search-timeout");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!IsFatal(ex))
        {
            return Failure("Web search could not complete the request.", "Web Tools encountered an unexpected local error.", "web-search-http");
        }
    }

    private static string FormatDiagnostic(WebSearchFailure failure)
        => $"{WebSearchFailure.Name(failure.BackendId)} · {failure.Stage}: {failure.Message}"
            + (failure.HttpStatus is { } http ? $" HTTP {http}." : "")
            + (failure.RpcCode is { } rpc ? $" JSON-RPC {rpc}." : "")
            + (failure.RetryAt is { } at ? $" Next attempt: {at:u}." : "");

    private static string? ReadRoutingDetail(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (StructuredWebSearchResults.Property(doc.RootElement, "routing") is not { ValueKind: JsonValueKind.Array } rows
                || rows.GetArrayLength() is 0 or > 5) return null;
            var failures = rows.Deserialize<WebSearchFailure[]>(JsonSerializerOptions.Web);
            return failures is null ? null : string.Join(" ", failures.OfType<WebSearchFailure>().Select(FormatDiagnostic));
        }
        catch (JsonException) { return null; }
    }

    private AgentToolResult Failure(string summary, string detail, string code, string? backend = null, string? payload = null) => new()
    {
        ToolId = Descriptor.ToolId, Summary = summary, Content = AgentToolPresentationMarkdown.BuildFailureMarkdown("Web search failed", detail),
        StructuredPayloadJson = payload, Sources = null, WasTruncated = false, IsError = true, ErrorCode = code, BackendId = backend,
        PresentationPayloadJson = null, RequiresPromptContextRefresh = false,
    };

    private static bool TryParseArguments(string argumentsJson, out WebSearchArguments arguments, out string? error)
    {
        arguments = new WebSearchArguments(string.Empty);
        if (!AgentToolArgumentObject.TryParse(argumentsJson, out var parsedArguments, out error)
            || !parsedArguments!.TryReadRequiredString("query", out var query, out error)
            || !parsedArguments.TryReadOptionalInt32("maxResults", out var maxResults, out error))
        {
            error = $"Invalid web_search arguments: {error ?? "arguments were empty or invalid."}";
            return false;
        }

        arguments = new WebSearchArguments(query!, maxResults);
        return true;
    }

    private static bool IsFatal(Exception exception)
        => exception is OutOfMemoryException
            or StackOverflowException
            or AccessViolationException
            or System.Runtime.InteropServices.SEHException
           || exception is AggregateException aggregate && aggregate.InnerExceptions.Any(IsFatal)
           || exception.InnerException is { } inner && IsFatal(inner);

    private sealed record WebSearchArguments(string Query, int? MaxResults = null);
}
