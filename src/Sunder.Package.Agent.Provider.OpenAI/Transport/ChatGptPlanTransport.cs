using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Provider.OpenAI.Auth;
using Sunder.Package.Agent.Provider.Shared;
using AgentModelDescriptor = Sunder.Generated.Packages.Younics_Ai_Agent_Models.AgentModelDescriptor;

namespace Sunder.Package.Agent.Provider.OpenAI.Transport;

internal sealed partial class ChatGptPlanTransport(Func<HttpClient> createClient, TimeProvider? clock = null)
{
    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    internal ChatGptPlanTransport() : this(CodexHttpClientFactory.CreateAuthClient) { }

    private static readonly JsonSerializerOptions RequestOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private static readonly TimeSpan CatalogTimeout = TimeSpan.FromSeconds(30);

    internal Task<IReadOnlyList<AgentModelDescriptor>> ListModelsAsync(ChatGptRegistration account, CancellationToken token)
        => OpenAiExceptionMapper.ReadTransportAsync(ReadModelCatalogAsync(account, token), token);

    private async Task<IReadOnlyList<AgentModelDescriptor>> ReadModelCatalogAsync(ChatGptRegistration account, CancellationToken token)
    {
        using var client = createClient();
        using var request = Request(HttpMethod.Get, "models", account);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(CatalogTimeout);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        await EnsureSuccessAsync(response, deadline.Token);
        await response.Content.LoadIntoBufferAsync(1024 * 1024, deadline.Token);
        var content = await response.Content.ReadAsStreamAsync(deadline.Token);
        try
        {
            using var document = JsonDocument.Parse(content);
            return ParseModels(document);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or InvalidOperationException)
        {
            token.ThrowIfCancellationRequested();
            // Malformed JSON (including invalid Unicode in a string) belongs
            // to the upstream response. Never forward the body or parser text.
            throw new AgentChatProviderException("The ChatGPT model list was invalid.",
                "ChatGPT returned an unreadable model list. Try again later.", "openai-catalog-malformed")
                { FailureKind = AgentChatProviderFailureKind.InvalidRequest };
        }
    }

    private static IReadOnlyList<AgentModelDescriptor> ParseModels(JsonDocument document)
    {
        if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("models", out var models)
            || models.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("ChatGPT did not return this account’s model catalog.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var visible = new List<AgentModelDescriptor>();
        foreach (var entry in models.EnumerateArray())
        {
            if (ChatGptOAuthClient.Text(entry, "visibility") != "list") continue;
            var slug = ChatGptOAuthClient.Text(entry, "slug");
            var label = ChatGptOAuthClient.Text(entry, "display_name");
            if (slug is not { Length: <= 192 } || slug.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))
                || label is not { Length: <= 256 } || !seen.Add(slug)) continue;
            var known = OpenAiModelCatalog.Find(slug, connected: true) ?? OpenAiModelCatalog.Find(slug);
            var variants = known?.Variants;
            if (entry.TryGetProperty("supported_reasoning_levels", out var efforts) && efforts.ValueKind == JsonValueKind.Array)
            {
                var allowed = efforts.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String
                        ? e.GetString() : ChatGptOAuthClient.Text(e, "effort"))
                    .OfType<string>().Where(id => id is "none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max")
                    .Distinct(StringComparer.Ordinal).ToArray();
                variants = variants is null ? ProviderModelReasoning.Create(allowed) : variants.Where(v => allowed.Contains(v.VariantId)).ToArray();
            }
            var defaultEffort = ChatGptOAuthClient.Text(entry, "default_reasoning_level") ?? known?.DefaultReasoningVariantId;
            visible.Add(new()
            {
                ModelId = "openai/" + slug, DisplayName = label, IsRecommended = false,
                ContextWindow = Limit(entry, "context_window") ?? known?.ContextWindow ?? 0,
                MaxOutputTokens = Limit(entry, "max_output_tokens") ?? known?.MaxOutputTokens ?? 0,
                // The plan catalog supplies its own ordering, not release dates.
                Variants = variants, SpeedOptions = null, ModeOptions = null,
                DefaultReasoningVariantId = variants?.Any(v => v.VariantId == defaultEffort) == true ? defaultEffort : null,
            });
        }
        return visible;
    }

    internal async IAsyncEnumerable<ChatResponseUpdate> StreamAsync(ChatGptRegistration account, ChatGptAuthorization authorization,
        AgentChatClientContext context, IReadOnlyList<ChatMessage> messages, ChatOptions? options,
        [EnumeratorCancellation] CancellationToken token)
    {
        var id = OpenAiModelIds.Normalize(options?.ModelId ?? context.ModelId);
        var model = (await ListModelsAsync(account, token)).FirstOrDefault(m => m.ModelId == "openai/" + id)
            ?? throw new AgentChatProviderException($"ChatGPT did not list {id} for the selected account.",
                $"Choose a model available to this ChatGPT account. The selected model `{id}` was not listed.", "openai-model-unavailable")
                { FailureKind = AgentChatProviderFailureKind.InvalidRequest };
        AgentChatModelOptions.Validate(options, model.ModelId, model.Variants?.Select(v => v.VariantId), null, null);
        var tools = options?.ToolMode != ChatToolMode.None && options?.Tools is { } declared
            ? CodexResponsesInputNormalizer.BuildFunctionTools(declared) : [];
        if (options?.ToolMode != ChatToolMode.None && tools.Count != (options?.Tools?.Count ?? 0))
            throw new AgentChatProviderException("Unsupported ChatGPT tool.", "Use local function tools with ChatGPT plan billing.",
                "subscription_sharing_unsupported_capability") { FailureKind = AgentChatProviderFailureKind.InvalidRequest };
        if (messages.SelectMany(message => message.Contents).OfType<DataContent>().Any(data =>
                !data.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(data.MediaType, "application/pdf", StringComparison.OrdinalIgnoreCase)))
            throw new AgentChatProviderException("Unsupported ChatGPT attachment.",
                "Use text, images or PDF attachments with this ChatGPT connection.", "subscription_sharing_unsupported_capability")
                { FailureKind = AgentChatProviderFailureKind.InvalidRequest };
        var input = new List<object>();
        if (tools.Count > 0) input.Add(new CodexAdditionalToolsInput(tools));
        input.AddRange(CodexResponsesInputNormalizer.BuildNativeInput(messages, useDeveloperInstructions: true));
        var effort = AgentChatModelOptions.ReasoningId(options);
        if (!await authorization.IsCurrentPlanAsync(account, token))
            throw new AgentChatProviderException("The ChatGPT connection changed.",
                "Check the selected ChatGPT account before sending again.", "openai-auth-required")
                { FailureKind = AgentChatProviderFailureKind.Authentication };
        using var request = Request(HttpMethod.Post, "responses", account);
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Content = JsonContent.Create(new
        {
            model = id, store = false, stream = true, input, instructions = options?.Instructions,
            reasoning = effort is null ? null : new { effort },
            tool_choice = CodexResponsesRequestNormalizer.BuildToolChoice(options, tools, tools.Count != 0),
            parallel_tool_calls = tools.Count == 0 ? (bool?)null : options?.AllowMultipleToolCalls,
        }, options: RequestOptions);
        using var client = createClient();
        using var response = await OpenAiExceptionMapper.ReadTransportAsync(
            client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token), token);
        await EnsureSuccessAsync(response, token);
        var responseId = Guid.NewGuid().ToString("N");
        await foreach (var update in CodexResponsesStreamParser.ParseAsync(response, context, options, responseId, responseId,
                           tools.Count > 0, token, chatGptPlan: true))
            yield return update;
    }

    private static long? Limit(JsonElement entry, string key) => entry.TryGetProperty(key, out var value)
        && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var limit) && limit > 0 ? limit : null;

    private static HttpRequestMessage Request(HttpMethod method, string path, ChatGptRegistration account)
    {
        if (account.Tokens is not { CanUsePlan: true } tokens)
            throw new AgentChatProviderException("ChatGPT plan usage is not authorized.",
                "Continue with ChatGPT in OpenAI provider settings and enable plan usage.", "openai-auth-required")
                { FailureKind = AgentChatProviderFailureKind.Authentication };
        var request = new HttpRequestMessage(method, ChatGptOAuthClient.Resource + "/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
        return request;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.IsSuccessStatusCode) return;
        try
        {
            var body = await CodexOAuthClient.ReadTokenPayloadAsync(response.Content, token);
            using var document = JsonDocument.Parse(body, ProviderErrorDiagnosticExtractor.ErrorOptions);
            throw Failure(response, document.RootElement);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or System.Text.DecoderFallbackException
            || OpenAiExceptionMapper.IsTransportFailure(error))
        {
            // A broken error body must not discard the status or Retry-After header.
            token.ThrowIfCancellationRequested();
            throw Failure(response, default, error);
        }
    }

    internal static AgentChatProviderException Failure(HttpResponseMessage response, JsonElement root, Exception? readError = null)
    {
        var shape = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("response", out var result) ? result : root;
        var structured = shape.ValueKind == JsonValueKind.Object && shape.TryGetProperty("error", out _);
        var fields = structured ? shape.GetProperty("error") : shape;
        var code = SafeIdentifier(ProviderErrorDiagnosticExtractor.GetNestedString(fields, "code")) ?? "openai-plan-error";
        var type = SafeIdentifier(ProviderErrorDiagnosticExtractor.GetNestedString(fields, "type"));
        var parameter = SafeIdentifier(ProviderErrorDiagnosticExtractor.GetNestedString(fields, "param"));
        var status = (int)response.StatusCode;
        var requestId = response.Headers.TryGetValues("x-request-id", out var ids) ? SafeIdentifier(ids.FirstOrDefault()) : null;
        var classification = AgentProviderFailureClassifier.ClassifyDiagnostic($"{type}: {code}", status,
            ProviderContextWindowFailureClassifier.IsOpenAi(code));
        var kind = code switch
        {
            "subscription_sharing_usage_limit_exceeded" => AgentChatProviderFailureKind.QuotaExceeded,
            "subscription_sharing_usage_unavailable" or "subscription_sharing_user_unavailable"
                when !AgentProviderFailureClassifier.IsTerminal(classification) => AgentChatProviderFailureKind.Transient,
            "subscription_sharing_unsupported_capability" or "subscription_sharing_route_not_supported" => AgentChatProviderFailureKind.InvalidRequest,
            "subscription_sharing_user_not_eligible" => AgentChatProviderFailureKind.ContentPolicy,
            "subscription_sharing_invalid_user" or "chatpass_v2_scope_not_authorized" or "chatpass_v2_invalid_authorization_context"
                => AgentChatProviderFailureKind.Authentication,
            _ => classification,
        };
        if (readError is not null)
        {
            // Retain the response headers and any stricter decision, without
            // sending the transport exception or its private details to chat.
            code = AgentProviderFailureClassifier.RpcRecoveryBlock(readError) ?? code;
            kind = OpenAiExceptionMapper.ClassifyUnreadableResponse(status, readError);
        }
        var recovery = code == "subscription_sharing_route_not_supported" ? "Check the configured ChatGPT endpoint and HTTP method." : kind switch
        {
            AgentChatProviderFailureKind.QuotaExceeded => "Review your app limit in [ChatGPT Settings → Usage](https://chatgpt.com/settings/usage).",
            AgentChatProviderFailureKind.Authentication => "Check the selected ChatGPT registration and its granted permissions.",
            AgentChatProviderFailureKind.Transient => "ChatGPT is temporarily unavailable. Your credentials have been retained.",
            AgentChatProviderFailureKind.ContextWindowExceeded => "The request exceeded the selected model's context window.",
            AgentChatProviderFailureKind.InvalidRequest => "Review the selected model and unsupported request option.",
            _ => "Check this ChatGPT account’s plan permissions and workspace policy.",
        };
        var bodyShape = structured ? "error" : ProviderErrorDiagnosticExtractor.GetNestedString(shape, "detail") is null ? "unstructured" : "detail";
        var summary = $"ChatGPT plan request failed (HTTP {status}; {bodyShape}; {code}"
            + (parameter is null ? "" : $"; parameter {parameter}") + (requestId is null ? "" : $"; request {requestId}") + ").";
        return new(summary, summary + "\n\n" + recovery, code)
        {
            FailureKind = kind,
            StatusCode = status,
            RetryAfterMilliseconds = ProviderRetryMetadata.Read(response),
        };
    }

    private static string? SafeIdentifier(string? value) => value is { Length: > 0 and <= 128 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '[' or ']') ? value : null;
}
