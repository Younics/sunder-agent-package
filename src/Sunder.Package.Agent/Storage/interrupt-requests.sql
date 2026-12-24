UPDATE AgentPendingPermissionRequests
SET Status = CASE
        WHEN ToolExecutionId IS NOT NULL AND EXISTS (
            SELECT 1 FROM AgentToolExecutions execution
            WHERE execution.ExecutionId = AgentPendingPermissionRequests.ToolExecutionId
              AND execution.Status = 'Completed') THEN 'Executed'
        WHEN ToolExecutionId IS NOT NULL AND EXISTS (
            SELECT 1 FROM AgentToolExecutions execution
            WHERE execution.ExecutionId = AgentPendingPermissionRequests.ToolExecutionId
              AND execution.Status IN ('Started', 'Failed', 'Ambiguous')) THEN 'Failed'
        WHEN ToolExecutionId IS NULL AND ExecutionStartedAtUtc IS NOT NULL THEN 'Failed'
        ELSE 'Expired'
    END,
    DecidedAtUtc = $now,
    DecisionSummary = $summary,
    ClaimLeaseExpiresAtUtc = NULL
WHERE RunId = $runId
  AND SessionId = $sessionId
  AND RunRevision = $runRevision
  AND Status IN ('Pending', 'Claimed');
