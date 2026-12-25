DELETE FROM HistoryEmbeddings
WHERE EmbeddingGenerationId IN (
    SELECT GenerationId FROM HistoryProjectionGenerations
    WHERE State IN ('Staging', 'Failed'))
   OR TextGenerationId IN (
    SELECT GenerationId FROM HistoryProjectionGenerations
    WHERE ProjectionKind = 'Text' AND State IN ('Staging', 'Failed'));
DELETE FROM HistoryDocumentsFts
WHERE CAST(GenerationId AS INTEGER) IN (
    SELECT GenerationId FROM HistoryProjectionGenerations
    WHERE ProjectionKind = 'Text' AND State IN ('Staging', 'Failed'));
DELETE FROM HistoryDocumentFacets
WHERE GenerationId IN (
    SELECT GenerationId FROM HistoryProjectionGenerations
    WHERE ProjectionKind = 'Text' AND State IN ('Staging', 'Failed'));
DELETE FROM HistoryDocuments
WHERE GenerationId IN (
    SELECT GenerationId FROM HistoryProjectionGenerations
    WHERE ProjectionKind = 'Text' AND State IN ('Staging', 'Failed'));
DELETE FROM HistoryProjectionGenerations WHERE State IN ('Staging', 'Failed');
