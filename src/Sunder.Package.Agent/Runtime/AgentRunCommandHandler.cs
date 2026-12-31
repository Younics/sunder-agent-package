using System.Collections.Concurrent;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Storage;

namespace Sunder.Package.Agent.Runtime;

internal sealed class AgentRunCommandHandler(
    AgentRunCoordinator runs,
    AgentSessionService sessions,
    AgentAttachmentTransferService attachmentTransfers,
    AgentRuntimeChangeHub changes,
    AgentRuntimeTransportBudgetState? transportBudgets = null,
    AgentSessionTransitionGate? transitionGate = null)
{
    private readonly ConcurrentDictionary<Guid, Guid> _pendingUserTurns = new();
    private readonly AgentRuntimeTransportBudgetState _transportBudgets = transportBudgets ?? new();

    public async ValueTask<AgentRunCommandResult> HandleAsync(
        AgentRunCommand request, CancellationToken cancellationToken = default)
    {
        if (request.Kind == AgentRunCommandKind.AnswerQuestion)
        {
            if (request.QuestionId is not { } questionId || request.ExpectedRunRevision is not { } revision || request.UserMessage is null)
                throw new AgentOwnerOperationException("The displayed question, run revision and answer are required.");
            using var gate = await (transitionGate ?? AgentSessionTransitionGate.Shared).EnterAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
            var runId = sessions.AnswerQuestion(request.SessionId, revision, questionId, request.UserMessage);
            runs.SignalDispatcher();
            return new(changes.Revision, null, runId, QuestionId: questionId);
        }
        if (request.Kind is AgentRunCommandKind.Start or AgentRunCommandKind.RollbackAndStart or AgentRunCommandKind.Replace
            or AgentRunCommandKind.Queue or AgentRunCommandKind.Steer)
        {
            var userTurnId = request.UserTurnId ?? (request.Kind is AgentRunCommandKind.Start or AgentRunCommandKind.RollbackAndStart
                ? Guid.NewGuid() : throw new AgentOwnerOperationException("A busy-session input needs a request ID."));
            if (!_pendingUserTurns.TryAdd(userTurnId, request.SessionId))
            {
                throw new AgentOwnerOperationException("The correlated run command is already pending.");
            }
            try
            {
                if (request.Kind is AgentRunCommandKind.Queue or AgentRunCommandKind.Steer)
                {
                    var receipt = await runs.SubmitInputAsync(request, cancellationToken).ConfigureAwait(false);
                    return new(changes.Revision, null, receipt.RunId, receipt.RequestId, Input: receipt);
                }
                Guid? rollbackAnchorTurnId = request.Kind == AgentRunCommandKind.RollbackAndStart
                    ? request.RollbackAnchorTurnId
                      ?? throw new AgentOwnerOperationException("Rollback anchor is required.")
                    : null;
                var admission = await runs.AdmitTransferredUserTurnAsync(
                    request.SessionId,
                    Require(request.ProfileId, "Profile id"),
                    request.UserMessage ?? string.Empty,
                    Require(request.WorkspaceId, "Workspace id"),
                    request.AttachmentHandles ?? [],
                    attachmentTransfers,
                    userTurnId,
                    rollbackAnchorTurnId,
                    cancellationToken, request.Kind == AgentRunCommandKind.Replace
                        ? request.ExpectedRunRevision ?? throw new AgentOwnerOperationException("Select the run to replace.")
                        : null).ConfigureAwait(false);
                runs.SignalDispatcher();
                return new AgentRunCommandResult(
                    changes.Revision,
                    admission.Checkpoint,
                    admission.Run.Key.RunId,
                    userTurnId,
                    admission.UserTurn is { } userTurn
                        ? AgentRuntimePayloadLimits.FitTranscriptPage(
                            new AgentTranscriptPage(changes.Revision, [userTurn], false),
                            AgentTranscriptPageDirection.Turn,
                            maximumBytes: AgentRuntimePayloadLimits.GetResponsePayloadBytes(
                                _transportBudgets.ForResponse(request.ResponseValueBytes)) / 2).Turns.Single()
                        : null);
            }
            catch (Exception error) when (error is AgentUserTurnAdmissionException or AgentUserTurnConflictException or AgentAttachmentTransferOperationException)
            {
                throw new AgentOwnerOperationException(error.Message, error);
            }
            finally
            {
                _pendingUserTurns.TryRemove(userTurnId, out _);
            }
        }

        var checkpoint = request.Kind switch
        {
            AgentRunCommandKind.Stop => await ((IAgentRunGateway)runs).StopAsync(request.SessionId, cancellationToken),
            AgentRunCommandKind.ApprovePermission => await runs.AdmitPermissionDecisionAsync(
                request.SessionId,
                Require(request.PermissionRequestId, "Permission request id"),
                approve: true,
                request.ApproveForSession,
                cancellationToken),
            AgentRunCommandKind.DenyPermission => await runs.AdmitPermissionDecisionAsync(
                request.SessionId, Require(request.PermissionRequestId, "Permission request id"),
                approve: false, approveForSession: false, cancellationToken),
            _ => throw new AgentOwnerOperationException("Unknown run command."),
        };
        if (request.Kind is AgentRunCommandKind.ApprovePermission or AgentRunCommandKind.DenyPermission)
        {
            changes.NotifyPermissionChanged(request.SessionId);
        }
        return new AgentRunCommandResult(changes.Revision, checkpoint);
    }

    public ValueTask<AgentRunCommandStatusResult> HandleAsync(
        AgentRunCommandStatusRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var status = sessions.Store.GetHumanCommandStatus(request.SessionId, request.UserTurnId);
        if (status != AgentRunCommandStatus.Committed
            && _pendingUserTurns.TryGetValue(request.UserTurnId, out var pendingSessionId)
            && pendingSessionId == request.SessionId)
        {
            status = AgentRunCommandStatus.Pending;
        }
        else if (status != AgentRunCommandStatus.Committed)
        {
            // Admission can commit between the first durable read and pending-map removal.
            status = sessions.Store.GetHumanCommandStatus(request.SessionId, request.UserTurnId);
        }
        return ValueTask.FromResult(new AgentRunCommandStatusResult(changes.Revision, status));
    }

    private static string Require(string? value, string name)
        => string.IsNullOrWhiteSpace(value) ? throw new AgentOwnerOperationException($"{name} is required.") : value;
}
