SELECT candidate.Sequence
FROM AgentLifecycleOutbox candidate
WHERE candidate.CreatedAtUtc < $createdBefore
  AND (candidate.PayloadState = 'Erased'
       OR candidate.EventType IN ('SessionDeleted', 'WorkspaceDeleted'))
  AND (
      candidate.EventType IN ('SessionDeleted', 'WorkspaceDeleted')
      OR
      (candidate.SessionId IS NOT NULL AND NOT EXISTS (
          SELECT 1 FROM AgentSessions session
          WHERE session.SessionId = candidate.SessionId))
      OR
      (candidate.WorkspaceId IS NOT NULL AND NOT EXISTS (
          SELECT 1 FROM AgentWorkspaces workspace
          WHERE workspace.WorkspaceId = candidate.WorkspaceId))
  )
  AND NOT EXISTS (
      SELECT 1
      FROM AgentLifecycleSubscriptions subscription
      WHERE subscription.RetiredAtUtc IS NULL
        AND (subscription.ContractKind = 'Durable'
             OR candidate.EventType IN (
                 'UserTurnAdded', 'AssistantTurnCompleted', 'ToolResultRecorded',
                 'RunInterrupted', 'RunStopped', 'RunFailed'))
        AND (candidate.PayloadState = 'Available'
             OR subscription.MembershipGeneration <= candidate.PayloadErasureGeneration)
        AND NOT EXISTS (
            SELECT 1
            FROM AgentLifecycleDeliveries delivery
            WHERE delivery.SubscriptionId = subscription.SubscriptionId
              AND delivery.EventSequence = candidate.Sequence
              AND delivery.MembershipGeneration = subscription.MembershipGeneration
              AND delivery.Status = 'Delivered')
  )
ORDER BY candidate.Sequence
LIMIT $limit;
