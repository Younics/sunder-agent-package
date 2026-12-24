SELECT delivery.EventSequence, delivery.DeliveryVersion
FROM AgentLifecycleDeliveries delivery
INNER JOIN AgentLifecycleOutbox candidate ON candidate.Sequence = delivery.EventSequence
INNER JOIN AgentLifecycleSubscriptions subscription
    ON subscription.SubscriptionId = delivery.SubscriptionId
WHERE delivery.SubscriptionId = $subscriptionId
  AND delivery.EventSequence <= subscription.ReconciledThroughSequence
  AND subscription.RetiredAtUtc IS NULL
  AND delivery.MembershipGeneration = subscription.MembershipGeneration
  AND ((delivery.Status IN ('Pending', 'Poison') AND delivery.NextAttemptAtUtc <= $now)
       OR (delivery.Status = 'InFlight'
           AND (delivery.LeaseExpiresAtUtc IS NULL OR delivery.LeaseExpiresAtUtc <= $now)))
  AND NOT EXISTS (
      SELECT 1
      FROM AgentLifecycleDeliveries earlier
      INNER JOIN AgentLifecycleOutbox earlierEvent ON earlierEvent.Sequence = earlier.EventSequence
      WHERE earlier.SubscriptionId = delivery.SubscriptionId
        AND earlier.MembershipGeneration = subscription.MembershipGeneration
        AND earlier.EventSequence < delivery.EventSequence
        AND (earlierEvent.OrderingKey = candidate.OrderingKey
             OR (candidate.WorkspaceId IS NOT NULL
                 AND earlierEvent.WorkspaceId = candidate.WorkspaceId
                 AND instr(candidate.OrderingKey, ':root:') > 0
                  AND earlierEvent.OrderingKey =
                      'workspace:' || candidate.WorkspaceId
                      || substr(candidate.OrderingKey, instr(candidate.OrderingKey, ':root:')))
             OR (candidate.EventType = 'WorkspaceDeleted'
                 AND earlierEvent.WorkspaceId = candidate.WorkspaceId
                 AND (earlierEvent.OrderingKey = candidate.OrderingKey
                      OR substr(earlierEvent.OrderingKey, 1, length(candidate.OrderingKey) + 1)
                         = candidate.OrderingKey || ':'
                      OR substr(
                             earlierEvent.OrderingKey,
                             1,
                             length('workspace:' || candidate.WorkspaceId || ':root:'))
                         = 'workspace:' || candidate.WorkspaceId || ':root:')))
        AND earlier.Status IN ('Pending', 'InFlight', 'Poison'))
ORDER BY delivery.EventSequence
LIMIT 1;
