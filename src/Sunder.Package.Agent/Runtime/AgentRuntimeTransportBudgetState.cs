using Sunder.Sdk.Rpc;

namespace Sunder.Package.Agent.Runtime;

internal sealed class AgentRuntimeTransportBudgetState
{
    private readonly AgentTransportProfile _workerProfile;

    internal AgentRuntimeTransportBudgetState() : this(null)
    {
    }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    internal AgentRuntimeTransportBudgetState([System.Diagnostics.CodeAnalysis.AllowNull] ISunderRpcClient client)
    {
        if (client?.ResourceProfile is { } resourceProfile)
        {
            _workerProfile = new AgentTransportProfile(
                resourceProfile.MaximumRpcValueBytes,
                resourceProfile.MaximumRpcValueBytes,
                resourceProfile.MaximumRpcValueBytes,
                resourceProfile.MaximumContentReferenceBytes,
                RuntimeReported: true);
        }
        else
        {
            _workerProfile = AgentRuntimePayloadLimits.StandardFallbackProfile;
        }
    }

    // A Worker serves several presentations at once. Negotiation is a pure
    // intersection; a caller can only lower the limits for its own operation.
    internal AgentTransportProfile WorkerProfile => _workerProfile;

    internal AgentTransportProfile ForResponse(int? valueBytes)
    {
        if (valueBytes is not { } requested) return _workerProfile;
        ValidateValueBytes(requested, nameof(AgentTransportProfile.ResponseValueBytes));
        return _workerProfile with { ResponseValueBytes = Math.Min(requested, _workerProfile.ResponseValueBytes) };
    }

    internal AgentTransportProfile ForSubscription(int? valueBytes)
    {
        if (valueBytes is not { } requested) return _workerProfile;
        ValidateValueBytes(requested, nameof(AgentTransportProfile.EventValueBytes));
        return _workerProfile with { EventValueBytes = Math.Min(requested, _workerProfile.EventValueBytes) };
    }

    internal AgentTransportProfile Negotiate(AgentTransportProfileRequest request)
    {
        ValidateValueBytes(request.RequestValueBytes, nameof(request.RequestValueBytes));
        ValidateValueBytes(request.ResponseValueBytes, nameof(request.ResponseValueBytes));
        ValidateValueBytes(request.EventValueBytes, nameof(request.EventValueBytes));
        if (request.ContentReferenceBytes < 0)
        {
            throw new AgentOwnerOperationException("The proposed Runtime content-reference budget is invalid.");
        }

        return new AgentTransportProfile(
            Math.Min(request.RequestValueBytes, _workerProfile.RequestValueBytes),
            Math.Min(request.ResponseValueBytes, _workerProfile.ResponseValueBytes),
            Math.Min(request.EventValueBytes, _workerProfile.EventValueBytes),
            Math.Min(request.ContentReferenceBytes, _workerProfile.ContentReferenceBytes),
            request.RuntimeReported && _workerProfile.RuntimeReported);
    }

    private static void ValidateValueBytes(int value, string name)
    {
        if (value <= 0)
        {
            throw new AgentOwnerOperationException($"The proposed Runtime value budget '{name}' is invalid.");
        }
    }
}
