SELECT 1
FROM AgentToolExecutions
WHERE ExecutionId = $executionId
  AND SessionId = $sessionId
  AND RunId = $runId
  AND RunRevision = $runRevision
  AND CallId = $callId
  AND ToolId = $toolId
  AND InvocationFingerprint = $invocationFingerprint
  AND Status = 'Prepared'
  AND EXISTS (
      SELECT 1
      FROM AgentRuns run
      WHERE run.RunId = $runId
        AND run.SessionId = $sessionId
        AND run.RunRevision = $runRevision
        AND run.Status = 'Running'
        AND run.FinishedAtUtc IS NULL
        AND NOT EXISTS (
            SELECT 1 FROM AgentRuns newer
            WHERE newer.SessionId = $sessionId
              AND newer.RunRevision > $runRevision))
LIMIT 1;
