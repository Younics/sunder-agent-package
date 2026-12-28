UPDATE AgentRuns
SET ProviderCycleCount = CASE WHEN ProviderCycleCount > 9223372036854775807 - $providerCycles
        THEN 9223372036854775807 ELSE ProviderCycleCount + $providerCycles END,
    ToolCallCount = CASE WHEN ToolCallCount > 9223372036854775807 - $toolCalls
        THEN 9223372036854775807 ELSE ToolCallCount + $toolCalls END,
    SubmittedContextTokenCount = CASE WHEN SubmittedContextTokenCount > 9223372036854775807 - $submittedContextTokens
        THEN 9223372036854775807 ELSE SubmittedContextTokenCount + $submittedContextTokens END,
    UpdatedAtUtc = $updatedAtUtc
WHERE RunId = $runId
  AND SessionId = $sessionId
  AND RunRevision = $runRevision
  AND Epoch = $expectedEpoch
  AND Status = 'Running'
  AND FinishedAtUtc IS NULL
  AND NOT EXISTS (
      SELECT 1 FROM AgentRuns newer
      WHERE newer.SessionId = $sessionId
        AND newer.RunRevision > $runRevision);
