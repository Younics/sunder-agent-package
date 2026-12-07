using Microsoft.Extensions.AI;
using System.ClientModel;
using System.ClientModel.Primitives;
using OpenAI;
using Sunder.Generated.Packages.Younics_Ai_Agent_Models;
using IChatProviderService = Sunder.Generated.Packages.Younics_Ai_Agent_Services.CYounics_Ai_Agent_Chat_Provider.IChatProviderService;
using Sunder.Package.Agent.Provider.OpenAI.Auth;
using Sunder.Package.Agent.Provider.OpenAI.Transport;
using Sunder.Package.Agent.Provider.Shared;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Logging;
using Sunder.Sdk.Services;
using Sunder.Package.Agent.Contracts.Models;
using AgentChatProviderFailureKind = Sunder.Package.Agent.Contracts.Models.AgentChatProviderFailureKind;

#pragma warning disable OPENAI001

namespace Sunder.Package.Agent.Provider.OpenAI;

[SunderServiceProvider(typeof(IChatProviderService), ProviderId = "openai.chat")]
public sealed partial class OpenAiAgentProvider(
    ApiKeyAuthStrategy apiKeyAuthStrategy,
    CodexConnectedAuthStrategy codexConnectedAuthStrategy,
    CodexConnectedTransport codexConnectedTransport,
    CodexResponseContinuationStore codexResponseContinuationStore,
    IPackageContext packageContext) : IChatProviderService
{
    private readonly IPackageContext _packageContext = packageContext;
    private readonly ChatGptAuthorization _chatGpt = new(packageContext);
    private readonly ChatGptPlanTransport _planTransport = new();

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    internal OpenAiAgentProvider(ApiKeyAuthStrategy apiKey, CodexConnectedAuthStrategy legacy, CodexConnectedTransport codex,
        CodexResponseContinuationStore continuation, IPackageContext context, ChatGptAuthorization chatGpt, ChatGptPlanTransport plan)
        : this(apiKey, legacy, codex, continuation, context)
        => (_chatGpt, _planTransport) = (chatGpt, plan);
    private readonly Func<string, OpenAIClient> _clientFactory = static key => new OpenAIClient(new ApiKeyCredential(key),
        CreateChatClientOptions());

    internal static OpenAIClientOptions CreateChatClientOptions()
        => new() { RetryPolicy = new ClientRetryPolicy(0) };

    internal OpenAiAgentProvider(ApiKeyAuthStrategy apiKeyAuthStrategy, CodexConnectedAuthStrategy codexConnectedAuthStrategy,
        CodexConnectedTransport codexConnectedTransport, CodexResponseContinuationStore codexResponseContinuationStore,
        IPackageContext packageContext, Func<string, OpenAIClient> clientFactory)
        : this(apiKeyAuthStrategy, codexConnectedAuthStrategy, codexConnectedTransport, codexResponseContinuationStore, packageContext)
        => _clientFactory = clientFactory;

    public AgentProviderDescriptor Descriptor { get; } = new()
    {
        ProviderId = "openai",
        DisplayName = "OpenAI",
        SupportedAuthModes = [AgentAuthMode.ApiKey, AgentAuthMode.CodexConnected],
        SupportsStreaming = true,
        SupportsInterruptibleRuns = true,
        PackageId = packageContext.PackageId,
    };

    public ValueTask<AgentProviderDescriptor> DescribeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Descriptor);
    }

    public async ValueTask<IReadOnlyList<AgentModelDescriptor>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var authMode = await OpenAiAuthMode.GetSelectedAsync(_packageContext.Settings, cancellationToken);
        if (authMode == OpenAiAuthMode.ApiKey) return OpenAiModelCatalog.Models;
        var registrations = await _chatGpt.RefreshActiveAsync(cancellationToken);
        if (registrations?.Find(registrations.ActiveClientId) is { } account)
            return account.Tokens?.CanUsePlan == true ? await _planTransport.ListModelsAsync(account, cancellationToken) : [];
        if (registrations?.UsesLegacy == false) return [];
        return await codexConnectedAuthStrategy.GetCachedSessionAsync(cancellationToken) is null ? [] : OpenAiModelCatalog.CodexModels;
    }

    public async ValueTask<string?> ResolveUtilityModelAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var configured = await _packageContext.Settings.GetValueAsync(OpenAiProviderConfiguration.UtilityModelKey, cancellationToken);
        var model = string.IsNullOrWhiteSpace(configured) ? OpenAiProviderConfiguration.DefaultUtilityModelId : configured.Trim();
        var models = await ListModelsAsync(cancellationToken);
        var available = models.FirstOrDefault(m => string.Equals(m.ModelId, model, StringComparison.OrdinalIgnoreCase));
        if (available is not null) return available.ModelId;
        throw new AgentChatProviderException($"Background model {model} is unavailable on the active OpenAI connection.",
            "Choose an available background model in OpenAI settings. Chat billing and the agent’s chat model are unchanged.",
            "openai-utility-model-unavailable") { FailureKind = AgentChatProviderFailureKind.InvalidRequest };
    }

    public async ValueTask<AgentProviderReadiness> GetReadinessAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var authMode = await OpenAiAuthMode.GetSelectedAsync(_packageContext.Settings, cancellationToken);
        if (authMode == OpenAiAuthMode.ApiKey)
        {
            var configured = !string.IsNullOrWhiteSpace(await apiKeyAuthStrategy.GetApiKeyAsync(cancellationToken));
            return new()
            {
                ProviderId = Descriptor.ProviderId,
                Status = configured ? AgentProviderReadinessStatus.Ready : AgentProviderReadinessStatus.NeedsConfiguration,
                Message = configured
                    ? "API-key mode is active and an OpenAI API key is stored."
                    : "API-key mode is active, but no OpenAI API key is stored. Open Settings -> Packages -> AI Agent - OpenAI and store an API key.",
            };
        }

        var registrations = await _chatGpt.RefreshActiveAsync(cancellationToken);
        if (registrations?.Find(registrations.ActiveClientId) is { } active)
        {
            var ready = active.Tokens?.CanUsePlan == true;
            return new() { ProviderId = Descriptor.ProviderId,
                Status = ready ? AgentProviderReadinessStatus.Ready : AgentProviderReadinessStatus.NeedsConfiguration,
                Message = ready ? "ChatGPT plan billing is active." : "Sign in to the selected account in OpenAI settings and enable plan usage." };
        }
        var session = registrations?.UsesLegacy == false ? null
            : await codexConnectedAuthStrategy.TryEnsureAuthenticatedSilentlyAsync(cancellationToken);
        return new()
        {
            ProviderId = Descriptor.ProviderId,
            Status = session is not null ? AgentProviderReadinessStatus.Ready : AgentProviderReadinessStatus.NeedsConfiguration,
            Message = session is not null
                ? $"Codex-connected mode is active and authenticated until {session.ExpiresAtUtc:O}."
                : "Open OpenAI settings and select a connected account for chat, or configure API-key billing.",
        };
    }

    public ValueTask<AgentProviderRunCapabilities> GetCapabilitiesAsync(string? modelId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new AgentProviderRunCapabilities
        {
            SupportsNativeToolCalling = true,
            SupportsStreamingToolCalls = true,
            SupportsMultipleToolCalls = true,
            Summary = "OpenAI chat uses the selected auth mode and Sunder can run parallel-safe tools concurrently.",
            SupportsImageInput = true,
            SupportsPdfInput = true,
            SupportsAudioInput = false,
            SupportsVideoInput = false,
            ContextWindowTokens = null,
            MaxOutputTokens = null,
        });
    }

    public IAsyncEnumerable<AgentChatStreamEvent> StreamChatAsync(AgentChatStreamRequest request, CancellationToken cancellationToken = default)
        => ProviderChatStream.ReadAsync(CreateChatClientAsync, request, cancellationToken);

    public async ValueTask<IChatClient> CreateChatClientAsync(AgentChatClientContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var authMode = await OpenAiAuthMode.GetSelectedAsync(_packageContext.Settings, cancellationToken);

        if (authMode == OpenAiAuthMode.ApiKey)
        {
            var apiKey = await apiKeyAuthStrategy.GetApiKeyAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                throw new AgentChatProviderException(
                    "openai-auth-required",
                    "### OpenAI API key required\n\nAPI-key mode is active. Open **Settings -> Packages -> AI Agent - OpenAI** and store an API key.",
                    "openai-auth-required");
            }

            await context.LogProviderEventAsync(
                PackageLogLevel.Information,
                "openai.auth.mode.selected",
                "OpenAI auth mode selected.",
                attributes: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["auth.mode"] = OpenAiAuthMode.ApiKey,
                },
                cancellationToken: cancellationToken);
            await context.LogProviderEventAsync(
                PackageLogLevel.Information,
                "openai.transport.selected",
                "OpenAI transport selected.",
                attributes: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["transport.id"] = "openai-responses-api",
                },
                cancellationToken: cancellationToken);
            var model = OpenAiModelIds.Normalize(context.ModelId);
            return new OpenAiModelOptionsChatClient(_clientFactory(apiKey).GetResponsesClient().AsIChatClient(model), context);
        }

        var registrations = await _chatGpt.RefreshActiveAsync(cancellationToken);
        if (registrations?.Find(registrations.ActiveClientId) is { } account)
        {
            await context.LogProviderEventAsync(PackageLogLevel.Information, "openai.transport.selected",
                "ChatGPT plan billing uses the public Responses API.",
                attributes: new Dictionary<string, object?> { ["transport.id"] = "chatgpt-plan", ["model.id"] = context.ModelId },
                cancellationToken: cancellationToken);
            return new ChatGptPlanChatClient(context, account.ClientId, _chatGpt, _planTransport);
        }
        var session = registrations?.UsesLegacy == false ? null
            : await codexConnectedAuthStrategy.GetChatSessionAsync(null, cancellationToken);
        if (session is null)
        {
            throw new AgentChatProviderException(
                "openai-codex-auth-required",
                "### ChatGPT authorization required\n\nChoose a connected **Account for chat** in OpenAI settings, or configure API-key billing.",
                "openai-codex-auth-required");
        }

        await context.LogProviderEventAsync(
            PackageLogLevel.Information,
            "openai.auth.mode.selected",
            "OpenAI auth mode selected.",
            attributes: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["auth.mode"] = OpenAiAuthMode.CodexConnected,
            },
            cancellationToken: cancellationToken);
        await context.LogProviderEventAsync(
            PackageLogLevel.Information,
            "openai.transport.selected",
            "OpenAI transport selected.",
            attributes: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["transport.id"] = codexConnectedTransport.TransportId,
            },
            cancellationToken: cancellationToken);
        return new OpenAiCodexChatClient(
            context,
            Descriptor.DisplayName,
            codexConnectedTransport,
            codexResponseContinuationStore,
            session);
    }

}
