SELECT s.ActiveTextGenerationId, s.ActiveEmbeddingGenerationId,
       c.Revision, s.SemanticReady, c.EmbeddingSpaceFingerprint
FROM HistoryProjectionState AS s
CROSS JOIN HistoryConfiguration AS c
INNER JOIN HistoryProjectionGenerations AS textGeneration
  ON textGeneration.GenerationId = s.ActiveTextGenerationId
LEFT JOIN HistoryProjectionGenerations AS embeddingGeneration
  ON embeddingGeneration.GenerationId = s.ActiveEmbeddingGenerationId
WHERE s.Id = 1 AND c.Id = 1
  AND textGeneration.ProjectionKind = 'Text'
  AND textGeneration.State = 'Active'
  AND textGeneration.RuntimeEpoch IS s.RuntimeEpoch
  AND textGeneration.ExtractorVersion = $extractorVersion
  AND textGeneration.RedactionVersion = $redactionVersion
  AND (s.ActiveEmbeddingGenerationId IS NULL OR (
       embeddingGeneration.ProjectionKind = 'Embedding'
        AND embeddingGeneration.State = 'Active'
        AND embeddingGeneration.RuntimeEpoch IS s.RuntimeEpoch
       AND embeddingGeneration.ParentTextGenerationId = s.ActiveTextGenerationId
       AND embeddingGeneration.ExtractorVersion = $extractorVersion
       AND embeddingGeneration.RedactionVersion = $redactionVersion));
