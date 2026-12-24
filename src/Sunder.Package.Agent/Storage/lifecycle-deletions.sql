UPDATE AgentLifecycleDeliveries AS delivery
SET Status = CASE WHEN delivery.Status = 'Poison' THEN 'Poison' ELSE 'Pending' END,
    AttemptCount = CASE WHEN delivery.Status = 'Poison' THEN delivery.AttemptCount ELSE 0 END,
    NextAttemptAtUtc = CASE WHEN delivery.Status = 'Poison' THEN delivery.NextAttemptAtUtc ELSE $now END,
    LeaseToken = NULL,
    LeaseExpiresAtUtc = NULL,
    LastAttemptAtUtc = CASE WHEN delivery.Status = 'Poison' THEN delivery.LastAttemptAtUtc ELSE NULL END,
    DeliveredAtUtc = NULL,
    PoisonedAtUtc = CASE WHEN delivery.Status = 'Poison' THEN delivery.PoisonedAtUtc ELSE NULL END,
    LastError = CASE WHEN delivery.Status = 'Poison' THEN delivery.LastError ELSE NULL END,
    DeliveryVersion = delivery.DeliveryVersion + 1
WHERE EXISTS (
    SELECT 1
    FROM AgentLifecycleOutbox outbox
    INNER JOIN AgentLifecycleSubscriptions subscription
        ON subscription.SubscriptionId = delivery.SubscriptionId
    WHERE outbox.Sequence = delivery.EventSequence
      AND outbox.PayloadErasureGeneration = $erasureGeneration
      AND subscription.RetiredAtUtc IS NULL
      AND subscription.MembershipGeneration <= $erasureGeneration
      AND delivery.MembershipGeneration = subscription.MembershipGeneration
      AND (subscription.ContractKind = 'Durable'
           OR outbox.EventType IN (
               'UserTurnAdded', 'AssistantTurnCompleted', 'ToolResultRecorded',
               'RunInterrupted', 'RunStopped', 'RunFailed'))
);
