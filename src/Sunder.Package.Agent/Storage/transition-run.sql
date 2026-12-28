UPDATE AgentRuns
SET Epoch = Epoch + 1,
    Status = $status,
    UpdatedAtUtc = $updatedAtUtc,
    FinishedAtUtc = CASE WHEN $isTerminal = 1 THEN $updatedAtUtc ELSE NULL END,
    SuspensionKind = CASE WHEN $isTerminal = 1 THEN NULL ELSE SuspensionKind END,
    ContinuationToken = CASE WHEN $isTerminal = 1 THEN NULL ELSE ContinuationToken END,
    SuspensionDataJson = CASE WHEN $isTerminal = 1 THEN NULL ELSE SuspensionDataJson END
WHERE RunId = $runId
  AND SessionId = $sessionId
  AND RunRevision = $runRevision
  AND Epoch = $expectedEpoch
  AND FinishedAtUtc IS NULL
  AND (
      (Status IN ('Preparing', 'PreparingInline', 'Idle') AND $status IN ('Running', 'Interrupted', 'Stopped', 'Failed'))
      OR (Status = 'Running' AND $status IN ('Running', 'Interrupted', 'Stopped', 'Completed', 'Failed'))
      OR (Status IN ('WaitingForApproval', 'WaitingForChildren', 'AwaitingParent', 'WaitingForAnswer', 'AnswerReady') AND $status IN ('Interrupted', 'Stopped', 'Failed'))
  )
  AND (
      $isTerminal = 1
      OR NOT EXISTS (
          SELECT 1 FROM AgentRuns newer
          WHERE newer.SessionId = $sessionId
            AND newer.RunRevision > $runRevision)
  );
