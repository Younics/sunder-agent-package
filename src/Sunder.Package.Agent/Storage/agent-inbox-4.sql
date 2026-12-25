ALTER TABLE AgentRuns ADD COLUMN ClosedToSteering INTEGER NOT NULL DEFAULT 0 CHECK (ClosedToSteering IN (0, 1));
CREATE TABLE AgentSessionInputs (
    Sequence INTEGER PRIMARY KEY,
    Caller TEXT NOT NULL,
    RequestId TEXT NOT NULL,
    TurnId TEXT NOT NULL UNIQUE,
    SessionId TEXT NOT NULL,
    ProfileId TEXT NOT NULL,
    WorkspaceId TEXT NOT NULL,
    ExpectedRunRevision INTEGER NOT NULL CHECK (ExpectedRunRevision >= 0),
    Mode TEXT NOT NULL CHECK (Mode IN ('Queue', 'Steer')),
    Fingerprint TEXT NOT NULL CHECK (length(Fingerprint) = 64),
    Body TEXT NULL,
    State TEXT NOT NULL CHECK (State IN ('Pending', 'Delivered', 'Cancelled')),
    DeliveredRunId TEXT NULL,
    UNIQUE (Caller, RequestId),
    CHECK (Mode != 'Steer' OR Caller = ''),
    CHECK ((State = 'Pending') = (Body IS NOT NULL)),
    CHECK ((State = 'Delivered') = (DeliveredRunId IS NOT NULL))
);
CREATE INDEX IX_AgentSessionInputs_Pending ON AgentSessionInputs(SessionId, Mode, Sequence) WHERE State = 'Pending';
CREATE INDEX IX_AgentSessionInputs_History ON AgentSessionInputs(SessionId, Sequence DESC);
CREATE TRIGGER TR_AgentSessionInputs_Delete AFTER DELETE ON AgentSessions BEGIN
    DELETE FROM AgentSessionInputs WHERE SessionId = OLD.SessionId;
END;
CREATE TRIGGER TR_AgentSessionInputs_Close AFTER UPDATE OF FinishedAtUtc ON AgentRuns
WHEN NEW.FinishedAtUtc IS NOT NULL AND OLD.FinishedAtUtc IS NULL BEGIN
    UPDATE AgentSessionInputs SET State = 'Cancelled', Body = NULL
    WHERE SessionId = NEW.SessionId AND State = 'Pending' AND Mode = 'Steer'
      AND ExpectedRunRevision = NEW.RunRevision;
END;
