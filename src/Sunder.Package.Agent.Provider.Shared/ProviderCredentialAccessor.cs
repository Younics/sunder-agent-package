using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Rpc;

namespace Sunder.Package.Agent.Provider.Shared;

internal sealed class ProviderCredentialAccessor(IPackageSecrets secrets, string secretKey)
{
    internal string SecretKey { get; } = string.IsNullOrWhiteSpace(secretKey)
        ? throw new ArgumentException("A canonical secret key is required.", nameof(secretKey))
        : secretKey;

    internal async Task<bool> HasCredentialAsync(CancellationToken cancellationToken = default)
        => !string.IsNullOrWhiteSpace(await GetCredentialAsync(cancellationToken).ConfigureAwait(false));

    internal Task<string?> GetCredentialAsync(CancellationToken cancellationToken = default)
        => secrets.GetSecretAsync(SecretKey, cancellationToken);

    internal Task SetCredentialAsync(
        string value,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("A non-empty credential is required.", nameof(value));
        }

        return secrets.SetSecretAsync(SecretKey, value.Trim(), cancellationToken);
    }

    internal Task DeleteCredentialAsync(CancellationToken cancellationToken = default)
        => secrets.DeleteSecretAsync(SecretKey, cancellationToken);

    // The three credential-settings contracts return the observed store state.
    // OpenAI's separate management service owns its own errors and responses.
    internal async ValueTask<bool> SetAndReadStatusAsync(string credential, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(credential))
            throw new SunderRpcException(new(SunderRpcErrorKind.Domain, "provider.credential.required", "A non-empty credential is required."));
        await SetCredentialAsync(credential, token).ConfigureAwait(false);
        return await HasCredentialAsync(token).ConfigureAwait(false);
    }

    internal async ValueTask<bool> ClearAndReadStatusAsync(CancellationToken token)
    {
        await DeleteCredentialAsync(token).ConfigureAwait(false);
        return await HasCredentialAsync(token).ConfigureAwait(false);
    }
}
