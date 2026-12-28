using Sunder.Package.Agent.Provider.Shared;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Provider.LMStudio.Rpc;

[SunderService(ContractId = "younics.ai.agent.provider.lmstudio.credentials", ServiceId = "credential-settings", IncludeSchemaDialect = true)]
[SunderServiceProvider(ProviderId = "lmstudio.credentials")]
[SunderServiceError("provider.credential.required", Description = "A non-empty credential is required.")]
internal sealed partial class CredentialSettingsService(ProviderCredentialAccessor credentials, IPackageSettings packageSettings)
{
    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    internal CredentialSettingsService(ProviderSettings settings, IPackageContext context) : this(settings.Credentials, context.Settings) { }

    [SunderMethod(Idempotency = SunderServiceIdempotency.Idempotent)]
    public async ValueTask<string?> GetEndpointAsync(CancellationToken cancellationToken = default)
    {
        const int maxDisplayLength = 2048;
        var value = await packageSettings.GetValueAsync(LMStudioProviderConfiguration.BaseUrlKey, cancellationToken)
            .ConfigureAwait(false);
        // Never show a partial destination or echo invalid legacy values containing credentials.
        return value is not { Length: > maxDisplayLength }
            && LMStudioConnectionOptions.TryNormalizeBaseUrl(value, out _, out var endpoint, out _)
            && endpoint.Length <= maxDisplayLength ? endpoint : null;
    }

    [SunderMethod(Idempotency = SunderServiceIdempotency.Idempotent)]
    public async ValueTask<bool> GetStatusAsync(CancellationToken cancellationToken = default)
        => await credentials.HasCredentialAsync(cancellationToken).ConfigureAwait(false);

    [SunderMethod(Errors = ["provider.credential.required"])]
    public async ValueTask<bool> SetAsync(string credential, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(credential))
            throw new SunderRpcException(new(SunderRpcErrorKind.Domain, "provider.credential.required", "A non-empty credential is required."));
        await credentials.SetCredentialAsync(credential, cancellationToken).ConfigureAwait(false);
        return await credentials.HasCredentialAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<bool> ClearAsync(CancellationToken cancellationToken = default)
    {
        await credentials.DeleteCredentialAsync(cancellationToken).ConfigureAwait(false);
        return await credentials.HasCredentialAsync(cancellationToken).ConfigureAwait(false);
    }
}
