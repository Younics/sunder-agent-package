UPDATE AgentRuns
SET Epoch = Epoch + 1,
    Status = 'Stopped',
    UpdatedAtUtc = $updatedAtUtc,
    FinishedAtUtc = $updatedAtUtc,
    SuspensionKind = NULL,
    ContinuationToken = NULL,
    SuspensionDataJson = NULL
WHERE RunId = $runId
  AND SessionId = $sessionId
  AND RunRevision = $runRevision
  AND Epoch = $expectedEpoch
  AND Status IN ('Preparing', 'PreparingInline', 'Idle', 'Running', 'WaitingForApproval', 'AwaitingParent', 'WaitingForChildren', 'WaitingForAnswer', 'AnswerReady')
  AND FinishedAtUtc IS NULL
  AND NOT EXISTS (
      SELECT 1
      FROM AgentRuns newer
      WHERE newer.SessionId = AgentRuns.SessionId
        AND newer.RunRevision > AgentRuns.RunRevision);
