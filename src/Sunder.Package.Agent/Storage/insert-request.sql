INSERT INTO AgentPendingPermissionRequests (
    RequestId, SessionId, RunId, RunRevision, ProfileId, UserTurnId, UserMessage,
    CallId, ActionId, BoundaryId, Summary, ToolId, ArgumentsJson, Command, Path,
    WorkspaceId, BindingId, ResourceDisplayName, ResourceReference, IsMutation,
    CreatedAtUtc, ParentSessionId, RootSessionId, Status, ClaimToken, ClaimedAtUtc,
    DecidedAtUtc, DecisionSummary, ExecutionFingerprint, ContinuationToken,
    ClaimLeaseExpiresAtUtc, ContinuationConsumedAtUtc, ExecutionStartedAtUtc,
    ExecutionSnapshotJson, ToolExecutionId, ResourceClaimSetVersion, ResourceClaimsJson)
VALUES (
    $requestId, $sessionId, $runId, $runRevision, $profileId, $userTurnId,
    $userMessage, $callId, $actionId, $boundaryId, $summary, $toolId,
    $argumentsJson, $command, $path, $workspaceId, $bindingId,
    $resourceDisplayName, $resourceReference, $isMutation, $createdAtUtc,
    $parentSessionId, $rootSessionId, $status, NULL, NULL, NULL, NULL,
    $executionFingerprint, $continuationToken, NULL, NULL, NULL,
    $executionSnapshotJson, $toolExecutionId, $resourceClaimSetVersion, $resourceClaimsJson);
