INSERT INTO HistoryEmbeddings (
    EmbeddingGenerationId, DocumentId, TextGenerationId, ProviderPackageId,
    ProviderId, ModelId, ConfigurationRevision, EmbeddingSpaceFingerprint,
    DocumentProjectionHash, Dimensions, Vector)
VALUES ($embeddingGenerationId, $documentId, $textGenerationId, $providerPackageId,
        $providerId, $modelId, $configurationRevision, $spaceFingerprint,
        $projectionHash, $dimensions, $vector)
ON CONFLICT(EmbeddingGenerationId, DocumentId) DO UPDATE SET
    TextGenerationId = excluded.TextGenerationId,
    ProviderPackageId = excluded.ProviderPackageId,
    ProviderId = excluded.ProviderId,
    ModelId = excluded.ModelId,
    ConfigurationRevision = excluded.ConfigurationRevision,
    EmbeddingSpaceFingerprint = excluded.EmbeddingSpaceFingerprint,
    DocumentProjectionHash = excluded.DocumentProjectionHash,
    Dimensions = excluded.Dimensions,
    Vector = excluded.Vector;
