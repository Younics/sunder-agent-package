SELECT CASE WHEN c.SemanticEnabled = 1
        AND s.ActiveTextGenerationId IS NOT NULL
        AND s.ActiveEmbeddingGenerationId IS NOT NULL
        AND g.GenerationId = s.ActiveEmbeddingGenerationId
        AND g.State = 'Active'
        AND g.ParentTextGenerationId = s.ActiveTextGenerationId
        AND g.ProviderPackageId = c.EmbeddingProviderPackageId COLLATE NOCASE
        AND g.ProviderId = c.EmbeddingProviderId COLLATE NOCASE
        AND g.ModelId = c.EmbeddingModelId COLLATE BINARY
        AND g.ConfigurationRevision = c.Revision
        AND g.EmbeddingSpaceFingerprint = c.EmbeddingSpaceFingerprint
        AND g.Dimensions > 0
        AND NOT EXISTS (
            SELECT 1
            FROM HistoryDocuments d
            LEFT JOIN HistoryEmbeddings e
              ON e.EmbeddingGenerationId = s.ActiveEmbeddingGenerationId
             AND e.DocumentId = d.DocumentId
             AND e.TextGenerationId = d.GenerationId
             AND e.ProviderPackageId = c.EmbeddingProviderPackageId COLLATE NOCASE
             AND e.ProviderId = c.EmbeddingProviderId COLLATE NOCASE
              AND e.ModelId = c.EmbeddingModelId COLLATE BINARY
             AND e.ConfigurationRevision = c.Revision
             AND e.EmbeddingSpaceFingerprint = c.EmbeddingSpaceFingerprint
             AND e.DocumentProjectionHash = d.ProjectionHash
             AND e.Dimensions = g.Dimensions
             AND length(e.Vector) = g.Dimensions * 4
            WHERE d.GenerationId = s.ActiveTextGenerationId
              AND d.SourceIsStreaming = 0
              AND e.DocumentId IS NULL)
    THEN 1 ELSE 0 END
FROM HistoryProjectionState s
CROSS JOIN HistoryConfiguration c
LEFT JOIN HistoryProjectionGenerations g ON g.GenerationId = s.ActiveEmbeddingGenerationId
WHERE s.Id = 1 AND c.Id = 1;
