using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.TestSupport;

// The fixture alone acts as a receiver and broker. Keep private SDK access
// checked by the compiler, out of package code and individual test projects.
public static class TestRpcInvocation
{
    public static bool ReceiverOwned(SunderRpcCallOptions? options) => options?.ReceiverOwnedScope == true;

    public static SunderRpcInvocationContext Create(string caller, string version,
        SunderRpcProviderSnapshot provider, DateTimeOffset deadline, CancellationToken cancellation,
        Func<Stream, SunderRpcContentRegistrationOptions, CancellationToken, ValueTask<SunderRpcContentReference>>? register,
        Func<SunderRpcContentReference, CancellationToken, ValueTask<Stream>>? open)
        => new(caller, version, provider, deadline, 1, cancellation,
            register is null || open is null ? null : new Authority(register, open));

    public static void Revoke(SunderRpcInvocationContext context) => context.Revoke();

    public static SunderRpcException HostError(SunderRpcError error) => new(error, hostAuthenticated: true);

    public static SunderContent ReceivedContent(string mediaType, string fileName, long length, string sha256,
        Func<CancellationToken, ValueTask<Stream>> open) => new(mediaType, fileName, length, sha256, null, true, open);

    // Reproduce the negotiated Worker outcome and the Host's dispatch stamp.
    // An exception supplied by a handler cannot carry a nested no-dispatch proof
    // across this call, even if it came from an authenticated dependency.
    public static SunderRpcException ProjectFailure(SunderRpcMethodDescriptor method,
        SunderRpcInvocationContext context, Exception failure)
    {
        var error = failure switch
        {
            OperationCanceledException when context.RequiredReferenceRetired => Unavailable(),
            SunderRpcException { IsHostAuthenticated: true, IsHandlerFailure: false, Error.Kind: SunderRpcErrorKind.Unavailable } => Unavailable(),
            SunderRpcException { IsHostAuthenticated: true, Error.Kind: SunderRpcErrorKind.ResourceExhausted } =>
                new SunderRpcError(SunderRpcErrorKind.ResourceExhausted, "rpc.provider.resource-exhausted",
                    "The provider could not complete the RPC operation because resources are exhausted."),
            SunderRpcException { IsHostAuthenticated: true, Error.Kind: SunderRpcErrorKind.DeadlineExceeded } =>
                new SunderRpcError(SunderRpcErrorKind.DeadlineExceeded, "rpc.provider.deadline-exceeded",
                    "The provider could not complete the RPC operation before a required deadline."),
            SunderRpcException { IsHostAuthenticated: false, Error.Kind: SunderRpcErrorKind.Domain } domain
                when method.Errors.Contains(domain.Error.Code, StringComparer.Ordinal) => Domain(domain.Error),
            _ => new SunderRpcError(SunderRpcErrorKind.Unavailable,
                "rpc.provider.handler-fault", "The provider could not complete this request."),
        };
        return Dispatched(method, error);

        static SunderRpcError Unavailable() => new(SunderRpcErrorKind.Unavailable, "rpc.provider.unavailable",
            "The provider could not complete the RPC operation because a required service is unavailable.");

        static SunderRpcError Domain(SunderRpcError error)
        {
            const int limit = 512;
            const string suffix = " [truncated]";
            var chars = error.Message[..Math.Min(error.Message.Length, limit)].ToCharArray();
            for (var i = 0; i < chars.Length; i++)
                if (char.IsControl(chars[i]) && chars[i] != '\t' || chars[i] is '\u2028' or '\u2029') chars[i] = ' ';
            var message = new string(chars).Trim();
            if (error.Message.Length > limit) message = message[..Math.Min(message.Length, limit - suffix.Length)] + suffix;
            return new(error.Kind, error.Code, message.Length == 0 ? "The provider rejected the request." : message,
                details: error.Details);
        }
    }

    public static SunderRpcException Dispatched(SunderRpcMethodDescriptor method, SunderRpcError error)
        => HostError(error).WithDispatchMetadata(SunderRpcDispatchState.PossiblyDispatched,
            method is { Kind: SunderRpcMethodKind.Unary, Idempotency: SunderRpcMethodIdempotency.Idempotent }
                ? SunderRpcRetrySafety.Safe : SunderRpcRetrySafety.Unsafe);

    public static async ValueTask<object> RebindAsync<TSource, TTarget>(ServiceReference<TSource> reference,
        SunderRpcServiceBindingLifetime receiver, IServiceProviders<TTarget> catalog, CancellationToken token)
        where TSource : class where TTarget : class
    {
        var binding = reference.Binding
            ?? throw new InvalidOperationException("An unbound service reference cannot cross a fixture boundary.");
        if (!ReferenceEquals(binding.Owner, receiver))
            throw new InvalidOperationException("The reference must already belong to this generated receiver scope.");
        await reference.EnsureCurrentAsync(token).ConfigureAwait(false);
        var snapshot = await catalog.ListAsync(token).ConfigureAwait(false);
        var entry = snapshot.Providers.SingleOrDefault(item => ReferenceEquals(binding, item.Reference.Binding));
        if (entry is null)
        {
            await reference.EnsureCurrentAsync(token).ConfigureAwait(false);
            throw new InvalidOperationException("The exact received reference is not visible through the requested generated service catalog.");
        }
        await entry.EnsureCurrentAsync(token).ConfigureAwait(false);
        return entry.Reference;
    }

    private sealed class Authority(
        Func<Stream, SunderRpcContentRegistrationOptions, CancellationToken, ValueTask<SunderRpcContentReference>> register,
        Func<SunderRpcContentReference, CancellationToken, ValueTask<Stream>> open) : ISunderRpcInvocationAuthority
    {
        private readonly CancellationTokenSource _revocation = new();
        public CancellationToken RevocationToken => _revocation.Token;
        public void Revoke() => _revocation.Cancel();

        public ValueTask<SunderRpcContentReference> RegisterContentAsync(Stream source,
            SunderRpcContentRegistrationOptions options, CancellationToken cancellationToken)
        {
            RevocationToken.ThrowIfCancellationRequested();
            return register(source, options, cancellationToken);
        }

        public async ValueTask<SunderRpcContentReference> RegisterContentFileAsync(string filePath,
            SunderRpcContentRegistrationOptions options, CancellationToken cancellationToken)
        {
            RevocationToken.ThrowIfCancellationRequested();
            await using var source = File.OpenRead(filePath);
            return await RegisterContentAsync(source, options, cancellationToken).ConfigureAwait(false);
        }

        public ValueTask<Stream> OpenContentAsync(SunderRpcContentReference reference, CancellationToken cancellationToken)
        {
            RevocationToken.ThrowIfCancellationRequested();
            return open(reference, cancellationToken);
        }
    }
}
