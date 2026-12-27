SELECT
    (SELECT COUNT(*) FROM HistoryProjectionGenerations WHERE ProjectionKind = 'Text' AND State = 'Active') > 1
 OR (SELECT COUNT(*) FROM HistoryProjectionGenerations WHERE ProjectionKind = 'Embedding' AND State = 'Active') > 1
 OR EXISTS (
    SELECT 1 FROM HistoryProjectionState s
     LEFT JOIN HistoryProjectionGenerations g ON g.GenerationId = s.ActiveTextGenerationId
     WHERE s.ActiveTextGenerationId IS NOT NULL
       AND (g.GenerationId IS NULL OR g.ProjectionKind <> 'Text' OR g.State <> 'Active'
            OR g.RuntimeEpoch IS NOT s.RuntimeEpoch))
 OR EXISTS (
    SELECT 1 FROM HistoryProjectionState s
    LEFT JOIN HistoryProjectionGenerations g ON g.GenerationId = s.ActiveEmbeddingGenerationId
    WHERE s.ActiveEmbeddingGenerationId IS NOT NULL
       AND (g.GenerationId IS NULL OR g.ProjectionKind <> 'Embedding' OR g.State <> 'Active'
            OR g.ParentTextGenerationId <> s.ActiveTextGenerationId
            OR g.RuntimeEpoch IS NOT s.RuntimeEpoch))
 OR EXISTS (
    SELECT 1 FROM HistoryDocuments d
    LEFT JOIN HistoryProjectionGenerations g ON g.GenerationId = d.GenerationId
    WHERE g.GenerationId IS NULL OR g.ProjectionKind <> 'Text')
 OR EXISTS (
    SELECT 1 FROM HistoryDocumentFacets f
    LEFT JOIN HistoryDocuments d
      ON d.GenerationId = f.GenerationId AND d.DocumentId = f.DocumentId
    WHERE d.DocumentId IS NULL)
 OR EXISTS (
    SELECT 1 FROM HistoryEmbeddings e
    LEFT JOIN HistoryProjectionGenerations g
      ON g.GenerationId = e.EmbeddingGenerationId
    LEFT JOIN HistoryDocuments d
      ON d.GenerationId = e.TextGenerationId AND d.DocumentId = e.DocumentId
    WHERE g.GenerationId IS NULL OR g.ProjectionKind <> 'Embedding'
       OR d.DocumentId IS NULL
       OR e.TextGenerationId <> g.ParentTextGenerationId
       OR e.ProviderPackageId <> g.ProviderPackageId COLLATE NOCASE
       OR e.ProviderId <> g.ProviderId COLLATE NOCASE
        OR e.ModelId <> g.ModelId COLLATE BINARY
       OR e.ConfigurationRevision <> g.ConfigurationRevision
       OR e.EmbeddingSpaceFingerprint <> g.EmbeddingSpaceFingerprint
       OR e.DocumentProjectionHash <> d.ProjectionHash
       OR e.Dimensions <= 0 OR e.Dimensions > $maximumDimensions
       OR length(e.Vector) <> e.Dimensions * 4)
 OR EXISTS (
    SELECT DocumentId, CAST(GenerationId AS INTEGER) FROM HistoryDocumentsFts
    EXCEPT SELECT DocumentId, GenerationId FROM HistoryDocuments)
 OR EXISTS (
    SELECT DocumentId, GenerationId FROM HistoryDocuments
    EXCEPT SELECT DocumentId, CAST(GenerationId AS INTEGER) FROM HistoryDocumentsFts);
