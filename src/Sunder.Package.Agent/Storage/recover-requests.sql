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
        WHEN ToolExecutionId IS NOT NULL AND NOT EXISTS (
            SELECT 1 FROM AgentToolExecutions execution
            WHERE execution.ExecutionId = AgentPendingPermissionRequests.ToolExecutionId) THEN 'Failed'
        WHEN ToolExecutionId IS NULL AND ExecutionStartedAtUtc IS NOT NULL THEN 'Failed'
        ELSE 'Expired'
    END,
    DecidedAtUtc = $decidedAtUtc,
    DecisionSummary = CASE
        WHEN ToolExecutionId IS NOT NULL AND EXISTS (
            SELECT 1 FROM AgentToolExecutions execution
            WHERE execution.ExecutionId = AgentPendingPermissionRequests.ToolExecutionId
              AND execution.Status IN ('Started', 'Ambiguous'))
            THEN 'Run stopped after approved tool execution started; effects may have occurred and no retry happened.'
        WHEN ToolExecutionId IS NULL AND ExecutionStartedAtUtc IS NOT NULL
            THEN 'Run stopped after approved tool execution started; effects may have occurred and no retry happened.'
        ELSE $summary
    END,
    ClaimLeaseExpiresAtUtc = NULL
WHERE RunId = $runId
  AND SessionId = $sessionId
  AND RunRevision = $runRevision
  AND Status IN ('Pending', 'Claimed');
