using Sunder.Package.Agent.Contracts.Models;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;
using AgentServices = Sunder.Generated.Packages.Younics_Ai_Agent_Services;

namespace Sunder.Package.Agent.Services;

public sealed class AgentRunProviderResolver(
    AgentProfileService profileService,
    IServiceProviders<AgentServices.IChatProviderService> providers)
{
    private readonly AgentProfileService _profileService = profileService;
    public async ValueTask<AgentRunProviderSelection> ResolveChatProviderAsync(
        AgentProfileRecord profile, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var chatBinding = _profileService.GetChatBinding(profile.ProfileId);
        if (string.IsNullOrWhiteSpace(chatBinding?.ProviderId))
        {
            return new AgentRunProviderSelection(chatBinding);
        }

        ServiceProviderCatalog<AgentServices.IChatProviderService> catalog;
        try
        {
            catalog = await providers.ListAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SunderRpcException error) when (AgentProfileService.IsUnavailable(error))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new AgentRunProviderSelection(chatBinding) { DiscoveryIncomplete = true };
        }

        var incomplete = false;
        foreach (var provider in catalog.Providers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (provider.State != ServiceProviderState.Active)
            {
                incomplete = true;
                continue;
            }
            try
            {
                var descriptor = await provider.Service.DescribeAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.Equals(
                    descriptor.ProviderId,
                    chatBinding.ProviderId,
                    StringComparison.OrdinalIgnoreCase)) continue;
                if (!provider.RetirementToken.IsCancellationRequested)
                    return new AgentRunProviderSelection(chatBinding, provider, SnapshotDescriptor(descriptor));
                incomplete = true;
            }
            catch (SunderRpcException error) when (AgentProfileService.IsUnavailable(error))
            {
                // Only the descriptor identifies the logical provider saved in the
                // profile. A later candidate can still match after a failed read.
                incomplete = true;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new AgentRunProviderSelection(chatBinding) { DiscoveryIncomplete = incomplete };
    }

    public async ValueTask<AgentRunProviderMetadata> ResolveRunMetadataAsync(
        AgentRunProviderSelection selection,
        CancellationToken cancellationToken)
    {
        var chatBinding = selection.ChatBinding
            ?? throw new InvalidOperationException("The selected chat provider has no model binding.");
        var provider = selection.Provider?.Service
            ?? throw new InvalidOperationException("The selected chat provider is unavailable.");
        var runCapabilities = await provider.GetCapabilitiesAsync(chatBinding.ModelId, cancellationToken).ConfigureAwait(false);
        var model = await ResolveModelDescriptorAsync(provider, chatBinding.ModelId, cancellationToken).ConfigureAwait(false);
        await selection.Provider!.EnsureCurrentAsync(cancellationToken).ConfigureAwait(false);
        runCapabilities = EnrichRunCapabilities(runCapabilities, model);
        if (!AgentChatModelSettingsJson.TryParse(chatBinding.SettingsJson, out var settings))
            throw new InvalidOperationException("The selected model settings are invalid. Repair the model binding before starting a run.");
        if (model is null)
            throw new InvalidOperationException($"The selected model '{chatBinding.ModelId}' is unavailable. Choose a supported model before starting a run.");
        var modelModeOption = ResolveModelModeOption(model, settings);
        RequireKnown("mode", settings.ModeOptionId, modelModeOption);
        if (modelModeOption?.DisablesReasoning == true && !string.IsNullOrWhiteSpace(settings.ReasoningVariantId))
            throw new InvalidOperationException("The selected operating mode does not support an explicit reasoning selection.");
        var modelVariant = modelModeOption?.DisablesReasoning == true ? null : ResolveModelVariant(model, settings);
        var modelSpeedOption = ResolveModelSpeedOption(model, settings);
        RequireKnown("reasoning", settings.ReasoningVariantId, modelVariant);
        RequireKnown("speed", settings.SpeedOptionId, modelSpeedOption);
        return new AgentRunProviderMetadata(runCapabilities, modelVariant, modelSpeedOption, modelModeOption);
    }

    public async ValueTask<AgentProviderRunCapabilities> ResolveRunCapabilitiesAsync(
        AgentRunProviderSelection selection,
        CancellationToken cancellationToken)
        => (await ResolveRunMetadataAsync(selection, cancellationToken).ConfigureAwait(false)).RunCapabilities;

    private static AgentProviderDescriptor SnapshotDescriptor(AgentProviderDescriptor descriptor)
        => descriptor with { SupportedAuthModes = descriptor.SupportedAuthModes.ToArray() };

    private static async ValueTask<AgentModelDescriptor?> ResolveModelDescriptorAsync(
        AgentServices.IChatProviderService provider,
        string? modelId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        try
        {
            var models = await provider.ListModelsAsync(cancellationToken).ConfigureAwait(false);
            return models.FirstOrDefault(candidate =>
                string.Equals(candidate.ModelId, modelId, StringComparison.OrdinalIgnoreCase));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static AgentProviderRunCapabilities EnrichRunCapabilities(
        AgentProviderRunCapabilities runCapabilities,
        AgentModelDescriptor? model)
        => model is null
            ? runCapabilities
            : runCapabilities with
            {
                ContextWindowTokens = runCapabilities.ContextWindowTokens ?? model.ContextWindow,
                MaxOutputTokens = runCapabilities.MaxOutputTokens ?? model.MaxOutputTokens,
            };

    private static AgentModelVariantDescriptor? ResolveModelVariant(
        AgentModelDescriptor? model,
        AgentChatModelSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ReasoningVariantId))
        {
            return null;
        }

        return model?.Variants?.FirstOrDefault(variant =>
            string.Equals(variant.VariantId, settings.ReasoningVariantId, StringComparison.OrdinalIgnoreCase));
    }

    private static void RequireKnown(string kind, string? id, object? resolved)
    {
        if (!string.IsNullOrWhiteSpace(id) && resolved is null)
            throw new InvalidOperationException($"The selected {kind} option '{id}' is unavailable for this model. Repair the model binding before starting a run.");
    }

    private static AgentModelSpeedOptionDescriptor? ResolveModelSpeedOption(
        AgentModelDescriptor? model,
        AgentChatModelSettings settings)
        => string.IsNullOrWhiteSpace(settings.SpeedOptionId)
            ? null
            : model?.SpeedOptions?.FirstOrDefault(option =>
                string.Equals(option.SpeedOptionId, settings.SpeedOptionId, StringComparison.OrdinalIgnoreCase));

    private static AgentModelModeOptionDescriptor? ResolveModelModeOption(
        AgentModelDescriptor? model,
        AgentChatModelSettings settings)
        => string.IsNullOrWhiteSpace(settings.ModeOptionId)
            ? null
            : model?.ModeOptions?.FirstOrDefault(option =>
                string.Equals(option.ModeOptionId, settings.ModeOptionId, StringComparison.OrdinalIgnoreCase));

}

public sealed record AgentRunProviderSelection(
    AgentProfileModelBindingRecord? ChatBinding,
    ServiceProvider<AgentServices.IChatProviderService>? Provider = null,
    AgentProviderDescriptor? Descriptor = null)
{
    public string? OwnerPackageId => Provider?.PackageId;
    public bool IsAvailable => Provider is not null && !IsRetiring;
    internal bool DiscoveryIncomplete { get; init; }
    internal bool IsTemporarilyUnavailable => DiscoveryIncomplete || IsRetiring;
    internal CancellationToken RetirementToken => Provider?.RetirementToken ?? CancellationToken.None;
    internal bool IsRetiring => RetirementToken.IsCancellationRequested;
}

public sealed record AgentRunProviderMetadata(
    AgentProviderRunCapabilities RunCapabilities,
    AgentModelVariantDescriptor? ModelVariant,
    AgentModelSpeedOptionDescriptor? ModelSpeedOption,
    AgentModelModeOptionDescriptor? ModelModeOption);
