namespace Sunder.Package.Agent.Storage;

public sealed partial class AgentLocalStore
{
    internal const int SubmissionVersion = 5;
    internal const string SubmissionName = "caller-scoped-session-inputs";
    internal const string SubmissionChecksum = "a6441b26527128fb1785279f94588a61f5949d3ca426661734a591f8e6400bf6";

    // Rebuild the v4 inbox to allow explicitly authorized package steering.
    // Row order, retry keys and already-delivered run links must survive.
    private static readonly string SubmissionSql = """
        DROP TRIGGER TR_AgentSessionInputs_Close;
        DROP TRIGGER TR_AgentSessionInputs_Delete;
        ALTER TABLE AgentSessionInputs RENAME TO AgentSessionInputsV4;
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
            CHECK ((State = 'Pending') = (Body IS NOT NULL)),
            CHECK ((State = 'Delivered') = (DeliveredRunId IS NOT NULL))
        );
        INSERT INTO AgentSessionInputs
            (Sequence, Caller, RequestId, TurnId, SessionId, ProfileId, WorkspaceId,
             ExpectedRunRevision, Mode, Fingerprint, Body, State, DeliveredRunId)
            SELECT Sequence, Caller, RequestId, TurnId, SessionId, ProfileId, WorkspaceId,
                   ExpectedRunRevision, Mode, Fingerprint, Body, State, DeliveredRunId FROM AgentSessionInputsV4;
        DROP TABLE AgentSessionInputsV4;
        UPDATE AgentSessionInputs SET Body = NULL, State = 'Cancelled'
        WHERE Caller NOT IN ('', ':background-child') AND State = 'Pending';
        CREATE INDEX IX_AgentSessionInputs_Pending ON AgentSessionInputs(SessionId, Mode, Sequence) WHERE State = 'Pending';
        CREATE INDEX IX_AgentSessionInputs_History ON AgentSessionInputs(SessionId, Sequence DESC);
        CREATE TABLE AgentSessionInputGrants (
            SessionId TEXT NOT NULL,
            Caller TEXT NOT NULL CHECK (length(Caller) BETWEEN 1 AND 128),
            ProfileId TEXT NOT NULL,
            WorkspaceId TEXT NOT NULL,
            AllowSteer INTEGER NOT NULL CHECK (AllowSteer IN (0, 1)),
            PRIMARY KEY (SessionId, Caller)
        );
        CREATE TRIGGER TR_AgentSessionInputs_Delete AFTER DELETE ON AgentSessions BEGIN
            DELETE FROM AgentSessionInputGrants WHERE SessionId = OLD.SessionId;
            DELETE FROM AgentSessionInputs WHERE SessionId = OLD.SessionId AND Caller = '';
            UPDATE AgentSessionInputs SET Body = NULL, State = 'Cancelled'
            WHERE SessionId = OLD.SessionId AND Caller != '' AND State = 'Pending';
        END;
        CREATE TRIGGER TR_AgentSessionInputs_Close AFTER UPDATE OF FinishedAtUtc ON AgentRuns
        WHEN NEW.FinishedAtUtc IS NOT NULL AND OLD.FinishedAtUtc IS NULL BEGIN
            UPDATE AgentSessionInputs SET State = 'Cancelled', Body = NULL
            WHERE SessionId = NEW.SessionId AND State = 'Pending' AND Mode = 'Steer'
              AND ExpectedRunRevision = NEW.RunRevision;
        END;
        CREATE TRIGGER TR_AgentSessionInputGrants_ChangedScope AFTER UPDATE OF WorkspaceId, ProfileId, ParentSessionId ON AgentSessions
        WHEN OLD.WorkspaceId IS NOT NEW.WorkspaceId OR OLD.ProfileId IS NOT NEW.ProfileId OR OLD.ParentSessionId IS NOT NEW.ParentSessionId BEGIN
            DELETE FROM AgentSessionInputGrants WHERE SessionId = NEW.SessionId;
            UPDATE AgentSessionInputs SET Body = NULL, State = 'Cancelled'
            WHERE SessionId = NEW.SessionId AND Caller != '' AND State = 'Pending';
        END;
        CREATE TRIGGER TR_AgentSessionInputGrants_DeletedProfile AFTER DELETE ON AgentProfiles BEGIN
            DELETE FROM AgentSessionInputGrants WHERE ProfileId = OLD.ProfileId;
            UPDATE AgentSessionInputs SET Body = NULL, State = 'Cancelled'
            WHERE ProfileId = OLD.ProfileId AND Caller != '' AND State = 'Pending';
        END;
        """.Replace("\r\n", "\n", StringComparison.Ordinal);
}
