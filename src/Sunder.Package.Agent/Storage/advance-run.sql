UPDATE AgentRuns
SET Epoch = Epoch + 1,
    Status = 'Interrupted',
    UpdatedAtUtc = $updatedAtUtc,
    FinishedAtUtc = $updatedAtUtc
WHERE RunId = $runId
  AND SessionId = $sessionId
  AND RunRevision = $runRevision
   AND (Status IN ('Running', 'AwaitingParent', 'PreparingInline')
         OR (Status = 'Preparing' AND UserTurnId IS NULL))
   AND NOT EXISTS (
       SELECT 1
       FROM AgentParentContinuationWork continuation
       WHERE continuation.ParentRunId = AgentRuns.RunId
         AND continuation.ParentSessionId = AgentRuns.SessionId
         AND continuation.ParentRunRevision = AgentRuns.RunRevision
         AND continuation.Status = 'Dispatching'
         AND continuation.ExecutionStartedAtUtc IS NULL)
   AND FinishedAtUtc IS NULL;
