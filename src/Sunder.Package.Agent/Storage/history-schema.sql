CREATE TABLE HistorySchemaMarker (
    Id INTEGER PRIMARY KEY CHECK (Id = 1),
    Version INTEGER NOT NULL,
    CreatedAtUtc TEXT NOT NULL
);

CREATE TABLE HistoryProjectionGenerations (
    GenerationId INTEGER PRIMARY KEY AUTOINCREMENT,
    ProjectionKind TEXT NOT NULL CHECK (ProjectionKind IN ('Text', 'Embedding')),
    State TEXT NOT NULL CHECK (State IN ('Staging', 'Active', 'Superseded', 'Failed')),
    ParentTextGenerationId INTEGER NULL,
    ExtractorVersion INTEGER NOT NULL,
    RedactionVersion INTEGER NOT NULL,
    ProviderPackageId TEXT NULL,
    ProviderId TEXT NULL,
    ModelId TEXT NULL,
    ConfigurationRevision INTEGER NOT NULL,
    EmbeddingSpaceFingerprint TEXT NULL,
    Dimensions INTEGER NULL,
    StartedAtUtc TEXT NOT NULL,
    CompletedAtUtc TEXT NULL,
    FailureCode TEXT NULL,
    RuntimeEpoch TEXT NULL
);

CREATE TABLE HistoryProjectionState (
    Id INTEGER PRIMARY KEY CHECK (Id = 1),
    ActiveTextGenerationId INTEGER NULL,
    ActiveEmbeddingGenerationId INTEGER NULL,
    SemanticReady INTEGER NOT NULL DEFAULT 0 CHECK (SemanticReady IN (0, 1)),
    IsManuallyCleared INTEGER NOT NULL DEFAULT 0 CHECK (IsManuallyCleared IN (0, 1)),
    LastReconciledAtUtc TEXT NULL,
    RuntimeEpoch TEXT NULL
);

CREATE TABLE HistoryConfiguration (
    Id INTEGER PRIMARY KEY CHECK (Id = 1),
    SemanticEnabled INTEGER NOT NULL DEFAULT 0 CHECK (SemanticEnabled IN (0, 1)),
    EmbeddingProviderPackageId TEXT NULL,
    EmbeddingProviderId TEXT NULL,
    EmbeddingModelId TEXT NULL,
    Revision INTEGER NOT NULL DEFAULT 0 CHECK (Revision >= 0),
    EmbeddingSpaceFingerprint TEXT NULL,
    UpdatedAtUtc TEXT NOT NULL
);

CREATE TABLE HistoryDocuments (
    GenerationId INTEGER NOT NULL,
    DocumentId TEXT NOT NULL,
    WorkspaceId TEXT NOT NULL,
    WorkspaceName TEXT NOT NULL,
    SessionId TEXT NOT NULL,
    SessionTitle TEXT NOT NULL,
    RootSessionId TEXT NULL,
    ParentSessionId TEXT NULL,
    ProfileId TEXT NULL,
    Role TEXT NULL,
    Activity TEXT NOT NULL,
    TurnId TEXT NOT NULL,
    ItemId TEXT NOT NULL,
    CallId TEXT NULL,
    AnchorKind TEXT NOT NULL,
    SourceContentRevision INTEGER NOT NULL,
    SourceIsStreaming INTEGER NOT NULL CHECK (SourceIsStreaming IN (0, 1)),
    CreatedAtUtc TEXT NOT NULL,
    BodyText TEXT NOT NULL,
    DisplaySnippet TEXT NOT NULL,
    ProjectionHash TEXT NOT NULL CHECK (length(ProjectionHash) = 64),
    PRIMARY KEY (GenerationId, DocumentId)
);

CREATE TABLE HistoryDocumentFacets (
    GenerationId INTEGER NOT NULL,
    DocumentId TEXT NOT NULL,
    Kind TEXT NOT NULL,
    Value TEXT NOT NULL,
    NormalizedValue TEXT NOT NULL,
    PRIMARY KEY (GenerationId, DocumentId, Kind, NormalizedValue)
);

CREATE VIRTUAL TABLE HistoryDocumentsFts USING fts5(
    DocumentId UNINDEXED,
    GenerationId UNINDEXED,
    BodyText,
    PathText,
    SymbolText,
    ActivityText,
    ToolText,
    tokenize = 'unicode61 remove_diacritics 2'
);

CREATE TABLE HistoryEmbeddings (
    EmbeddingGenerationId INTEGER NOT NULL,
    DocumentId TEXT NOT NULL,
    TextGenerationId INTEGER NOT NULL,
    ProviderPackageId TEXT NOT NULL,
    ProviderId TEXT NOT NULL,
    ModelId TEXT NOT NULL,
    ConfigurationRevision INTEGER NOT NULL CHECK (ConfigurationRevision >= 0),
    EmbeddingSpaceFingerprint TEXT NOT NULL CHECK (length(EmbeddingSpaceFingerprint) = 64),
    DocumentProjectionHash TEXT NOT NULL CHECK (length(DocumentProjectionHash) = 64),
    Dimensions INTEGER NOT NULL CHECK (Dimensions > 0 AND Dimensions <= 8192),
    Vector BLOB NOT NULL CHECK (length(Vector) = Dimensions * 4),
    PRIMARY KEY (EmbeddingGenerationId, DocumentId)
);

CREATE INDEX IX_HistoryDocuments_Scope
    ON HistoryDocuments (GenerationId, WorkspaceId, SessionId, ProfileId, CreatedAtUtc);
CREATE INDEX IX_HistoryDocuments_Parent
    ON HistoryDocuments (GenerationId, ParentSessionId, SessionId);
CREATE INDEX IX_HistoryDocuments_Turn
    ON HistoryDocuments (GenerationId, SessionId, TurnId);
CREATE INDEX IX_HistoryDocuments_Activity
    ON HistoryDocuments (GenerationId, Activity, CreatedAtUtc);
CREATE INDEX IX_HistoryDocumentFacets_Exact
    ON HistoryDocumentFacets (GenerationId, Kind, NormalizedValue, DocumentId);
CREATE INDEX IX_HistoryEmbeddings_Scan
    ON HistoryEmbeddings (EmbeddingGenerationId, DocumentId);

INSERT INTO HistorySchemaMarker (Id, Version, CreatedAtUtc) VALUES (1, $version, $now);
INSERT INTO HistoryProjectionState (Id, IsManuallyCleared, RuntimeEpoch)
VALUES (1, $manuallyCleared, $runtimeEpoch);
INSERT INTO HistoryConfiguration (Id, Revision, UpdatedAtUtc)
VALUES (1, $configurationRevision, $now);
