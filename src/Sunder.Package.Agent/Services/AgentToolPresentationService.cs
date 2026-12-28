using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Shared.PackageViews;
using Sunder.Package.Agent.Shared.Presentation;

namespace Sunder.Package.Agent.Services;

public sealed class AgentToolPresentationService
{
    private readonly TranscriptToolPresentationService _shared = new();
    private readonly AgentAppRuntimeGateway? _gateway;

    public AgentToolPresentationService() { }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    internal AgentToolPresentationService(AgentAppRuntimeGateway gateway)
        => _gateway = gateway;

    public async ValueTask<AgentToolPresentation> ResolveAsync(AgentTurnItemRecord item, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_gateway is not null)
        {
            try
            {
                var request = TranscriptToolPresentationService.CreateRequest(item);
                var presentation = await _gateway.GetToolPresentationAsync(request, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (presentation is not null) return _shared.Resolve(item, presentation);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception) when (!PresentationExceptionPolicy.IsFatal(exception))
            {
                // The locally derived transcript presentation remains available offline.
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return _shared.Resolve(item);
    }
}
