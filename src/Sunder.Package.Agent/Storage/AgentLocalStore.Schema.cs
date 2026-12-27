using Microsoft.Data.Sqlite;
using Sunder.Package.Agent.Contracts.Models;

namespace Sunder.Package.Agent.Storage;

public sealed partial class AgentLocalStore
{
    internal const int BaselineVersion = 3;
    internal const string BaselineName = "agent-transcript-3-baseline";

    private static readonly string BaselineSql = ReadMigration("agent-transcript-3.sql");

    private static string ReadMigration(string name)
    {
        using var stream = typeof(AgentLocalStore).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Missing Agent migration '{name}'.");
        using var reader = new StreamReader(stream);
        // Preserve the original C# raw string's LF-normalized checksum.
        return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n');
    }

    internal const string BaselineChecksum = "fbe804503f69edfed05b96b98a2e284a26fccdfd2145b9067a19f72618a513ca";

    internal const int InboxVersion = 4;
    internal const string InboxName = "session-input-inbox";
    private static readonly string InboxSql = """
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
        """.Replace("\r\n", "\n", StringComparison.Ordinal);
    internal const string InboxChecksum = "518e2ce5763f4b47028a3272aa84672fb6508f1f8410608829b0c41f2970b9ff";

    private void ApplySchemaMigrations()
    {
        using var connection = CreateConnection();
        connection.Open();
        if (IsEmptyDatabase(connection))
        {
            InitializeEmptyDatabase(connection);
        }
        if (ValidateCurrentLedger(connection) < SubmissionVersion)
        {
            using var transaction = connection.BeginTransaction(deferred: false);
            var version = ValidateCurrentLedger(connection, transaction);
            if (version < InboxVersion)
            {
                ApplyMigration(connection, transaction, InboxVersion, InboxName, InboxChecksum, InboxSql);
            }
            if (version < SubmissionVersion)
            {
                ApplyMigration(connection, transaction, SubmissionVersion, SubmissionName, SubmissionChecksum, SubmissionSql);
            }
            transaction.Commit();
        }

        EnableWriteAheadLogging(connection);
        EnableSecureDelete(connection);
    }

    private static void ApplyMigration(SqliteConnection connection, SqliteTransaction transaction, int version,
        string name, string checksum, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql + """

            INSERT INTO SchemaMigrations (Version, Name, Checksum, AppliedAtUtc) VALUES ($version, $name, $checksum, $now);
            """;
        command.Parameters.AddWithValue("$version", version);
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$checksum", checksum);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    private static void InitializeEmptyDatabase(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction(deferred: false);
        if (!IsEmptyDatabase(connection, transaction))
        {
            ValidateCurrentLedger(connection, transaction);
            transaction.Commit();
            return;
        }

        using (var schema = connection.CreateCommand())
        {
            schema.Transaction = transaction;
            schema.CommandText = BaselineSql + TranscriptIndexSql;
            schema.ExecuteNonQuery();
        }

        using (var ledger = connection.CreateCommand())
        {
            ledger.Transaction = transaction;
            ledger.CommandText = """
                INSERT INTO SchemaMigrations (Version, Name, Checksum, AppliedAtUtc)
                VALUES ($version, $name, $checksum, $appliedAtUtc);
                """;
            ledger.Parameters.AddWithValue("$version", BaselineVersion);
            ledger.Parameters.AddWithValue("$name", BaselineName);
            ledger.Parameters.AddWithValue("$checksum", BaselineChecksum);
            ledger.Parameters.AddWithValue("$appliedAtUtc", DateTimeOffset.UtcNow.ToString("O"));
            ledger.ExecuteNonQuery();
        }
        var now = DateTimeOffset.UtcNow;
        var starterProfile = new AgentProfileRecord(Guid.NewGuid().ToString("N"), "My agent",
            null, null, null, null, null, null, now, now);
        SaveProfile(connection, transaction, starterProfile);
        CreateWorkspaceWithFirstSession(connection, transaction, "My workspace", starterProfile.ProfileId);
        transaction.Commit();
    }

    private static bool IsEmptyDatabase(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE name NOT LIKE 'sqlite_%' LIMIT 1;";
        return command.ExecuteScalar() is null;
    }

    private static int ValidateCurrentLedger(
        SqliteConnection connection,
        SqliteTransaction? transaction = null)
    {
        try
        {
            using var columns = connection.CreateCommand();
            columns.Transaction = transaction;
            columns.CommandText = "PRAGMA table_info(SchemaMigrations);";
            using var columnReader = columns.ExecuteReader();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (columnReader.Read()) names.Add(columnReader.GetString(1));
            if (!names.SetEquals(["Version", "Name", "Checksum", "AppliedAtUtc"]))
            {
                throw InvalidLedger("the ledger table does not have the exact current columns");
            }

            using var ledger = connection.CreateCommand();
            ledger.Transaction = transaction;
            ledger.CommandText = "SELECT Version, Name, Checksum FROM SchemaMigrations ORDER BY Version;";
            using var reader = ledger.ExecuteReader();
            if (!reader.Read()) throw InvalidLedger("the current baseline entry is missing");
            var version = reader.GetInt32(0);
            var name = reader.GetString(1);
            var checksum = reader.GetString(2);
            if (version != BaselineVersion
                || !string.Equals(name, BaselineName, StringComparison.Ordinal)
                || !string.Equals(checksum, BaselineChecksum, StringComparison.OrdinalIgnoreCase))
            {
                throw InvalidLedger("the baseline identity or checksum does not match this build");
            }
            if (!reader.Read()) return BaselineVersion;
            if (reader.GetInt32(0) != InboxVersion || reader.GetString(1) != InboxName ||
                !string.Equals(reader.GetString(2), InboxChecksum, StringComparison.OrdinalIgnoreCase))
                throw InvalidLedger("unexpected migration after the transcript baseline");
            if (!reader.Read()) return InboxVersion;
            if (reader.GetInt32(0) != SubmissionVersion || reader.GetString(1) != SubmissionName ||
                !string.Equals(reader.GetString(2), SubmissionChecksum, StringComparison.OrdinalIgnoreCase) || reader.Read())
                throw InvalidLedger("unexpected migration after the session inbox");
            return SubmissionVersion;
        }
        catch (InvalidOperationException exception) when (!exception.Message.StartsWith(
                   "Agent schema migration ledger validation failed:",
                   StringComparison.Ordinal))
        {
            throw InvalidLedger("the current ledger could not be read", exception);
        }
        catch (SqliteException exception)
        {
            throw InvalidLedger("the current ledger could not be read", exception);
        }
    }

    private static InvalidOperationException InvalidLedger(string reason, Exception? innerException = null)
        => new(
            $"Agent schema migration ledger validation failed: {reason}. "
            + "This build requires a fresh Agent database or its exact current baseline. "
            + "An incompatible database is never reset or migrated automatically.",
            innerException);
}
