using Sunder.Package.Agent.Provider.Shared;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Provider.Anthropic.Rpc;

[SunderService(ContractId = "younics.ai.agent.provider.anthropic.credentials", ServiceId = "credential-settings", IncludeSchemaDialect = true)]
[SunderServiceProvider(ProviderId = "anthropic.credentials")]
[SunderServiceError("provider.credential.required", Description = "A non-empty credential is required.")]
internal sealed partial class CredentialSettingsService(ProviderCredentialAccessor credentials)
{
    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    internal CredentialSettingsService(ProviderSettings settings) : this(settings.Credentials) { }

    [SunderMethod(Idempotency = SunderServiceIdempotency.Idempotent)]
    public async ValueTask<bool> GetStatusAsync(CancellationToken cancellationToken = default)
        => await credentials.HasCredentialAsync(cancellationToken).ConfigureAwait(false);

    [SunderMethod(Errors = ["provider.credential.required"])]
    public ValueTask<bool> SetAsync(string credential, CancellationToken cancellationToken = default)
        => credentials.SetAndReadStatusAsync(credential, cancellationToken);

    public ValueTask<bool> ClearAsync(CancellationToken cancellationToken = default)
        => credentials.ClearAndReadStatusAsync(cancellationToken);
}
