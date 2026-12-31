using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.HistorySearch;

namespace Sunder.Package.Agent.Runtime;

// Agent attachment admission and negotiated presentation budgets. Content framing
// and transfer lifetime belong to the generated service's SDK resources.
internal interface IAgentOwnerResources
{
    AgentTransportProfile TransportProfile => AgentTransportProfile.StandardFallback;
    bool IsTransportProfileRetired => false;

    ValueTask<AgentTransportProfile> GetTransportProfileAsync(CancellationToken cancellationToken)
        => ValueTask.FromResult(TransportProfile);

    async ValueTask<T> PrepareAsync<T>(T request, CancellationToken cancellationToken) where T : class
    {
        var profile = await GetTransportProfileAsync(cancellationToken).ConfigureAwait(false);
        // Bind a copy at dispatch time. Cached queries and reconnect cursors
        // may have been created under an earlier provider's limits.
        object bounded = request switch
        {
            AgentChangeSubscription x => x with { EventValueBytes = profile.EventValueBytes },
            AgentChatSnapshotRequest x => x with { ResponseValueBytes = profile.ResponseValueBytes },
            AgentTranscriptPageRequest x => x with { ResponseValueBytes = profile.ResponseValueBytes },
            AgentTranscriptAroundTurnRequest x => x with { ResponseValueBytes = profile.ResponseValueBytes },
            AgentOwnerCompactTranscriptRequest x => x with { ResponseValueBytes = profile.ResponseValueBytes },
            AgentOwnerActivityMembersRequest x => x with { ResponseValueBytes = profile.ResponseValueBytes },
            AgentOwnerToolDetailRequest x => x with { ResponseValueBytes = profile.ResponseValueBytes },
            AgentOwnerToolPresentationRequest x => x with { ResponseValueBytes = profile.ResponseValueBytes },
            HistorySearchRequest x => x with { ResponseValueBytes = profile.ResponseValueBytes },
            HistorySearchStateRequest x => x with { ResponseValueBytes = profile.ResponseValueBytes },
            AgentRunCommand x => x with { ResponseValueBytes = profile.ResponseValueBytes },
            _ => request,
        };
        AgentRuntimePayloadLimits.EnsureRequestFits((T)bounded, profile);
        return (T)bounded;
    }

    ValueTask<AgentAttachmentUploadHandle> UploadAttachmentAsync(AgentAttachmentUploadRequest upload, CancellationToken cancellationToken)
        => ValueTask.FromException<AgentAttachmentUploadHandle>(new NotSupportedException("This owner resource session cannot upload content."));

    ValueTask<byte[]> DownloadAttachmentAsync(AgentAttachmentMetadata metadata, CancellationToken cancellationToken)
        => ValueTask.FromException<byte[]>(new NotSupportedException("This owner resource session cannot download content."));

    ValueTask DiscardAttachmentAsync(AgentAttachmentUploadHandle handle, CancellationToken cancellationToken)
        => ValueTask.CompletedTask;
}
