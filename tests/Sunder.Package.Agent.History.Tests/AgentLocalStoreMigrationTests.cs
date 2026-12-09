using Microsoft.Data.Sqlite;
using Sunder.Package.Agent.Storage;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class AgentLocalStoreMigrationTests
{
    [Fact]
    public void FreshStore_CreatesExactCurrentBaseline()
    {
        using var scope = RegressionTestPackageScope.Create();
        var store = new AgentLocalStore(scope.Context);
        using var connection = OpenDatabase(store.DatabasePath);

        Assert.Equal("wal", ExecuteString(connection, "PRAGMA journal_mode;"));
        Assert.Equal(3L, ExecuteInt64(connection, "SELECT COUNT(*) FROM SchemaMigrations;"));
        Assert.Equal(
            $"{AgentLocalStore.BaselineVersion}|{AgentLocalStore.BaselineName}|{AgentLocalStore.BaselineChecksum}",
            ExecuteString(connection, $"SELECT Version || '|' || Name || '|' || Checksum FROM SchemaMigrations WHERE Version = {AgentLocalStore.BaselineVersion};"));
        Assert.True(TableExists(connection, "AgentSessionInputs"));
        Assert.Equal(AgentLocalStore.InboxChecksum, ExecuteString(connection, $"SELECT Checksum FROM SchemaMigrations WHERE Version = {AgentLocalStore.InboxVersion};"));
        Assert.Equal(AgentLocalStore.BaselineChecksum, Checksum(SchemaSql("BaselineSql") + SchemaSql("TranscriptIndexSql")));
        Assert.Equal(AgentLocalStore.InboxChecksum, Checksum(SchemaSql("InboxSql")));
        Assert.True(TableExists(connection, "AgentSessionInputGrants"));
        Assert.Equal(AgentLocalStore.SubmissionChecksum, Checksum(SchemaSql("SubmissionSql")));
        Assert.Equal(AgentLocalStore.SubmissionChecksum, ExecuteString(connection, $"SELECT Checksum FROM SchemaMigrations WHERE Version = {AgentLocalStore.SubmissionVersion};"));
        Assert.True(TableExists(connection, "AgentRuntimeGenerations"));
        Assert.True(TableExists(connection, "AgentLifecycleGenerationState"));
        Assert.True(TableExists(connection, "AgentSessionCleanupJobs"));
        Assert.True(ColumnExists(connection, "AgentLifecycleOutbox", "PayloadErasureGeneration"));
        Assert.True(ColumnExists(connection, "AgentToolExecutions", "ExecutionTargetOwnerPackageId"));
        Assert.True(ColumnExists(connection, "AgentPendingPermissionRequests", "ApproveForSession"));
        Assert.True(TableExists(connection, "AgentTranscriptEntries"));
        Assert.True(TableExists(connection, "AgentTranscriptGroups"));
        Assert.True(ColumnExists(connection, "AgentTurns", "TurnSequence"));
        Assert.True(ColumnExists(connection, "AgentSessions", "PresentationEpoch"));
        Assert.True(ColumnExists(connection, "AgentToolExecutions", "DetailRevision"));
        Assert.True(IndexExists(connection, "IX_AgentTurns_RunIdentity"));
        Assert.True(IndexExists(connection, "IX_AgentLifecycleOutbox_ErasureGeneration"));
        Assert.True(TriggerExists(connection, "TR_AgentLifecycleOutbox_ImmutableDelete"));
    }

    [Fact]
    public void TranscriptBaselineUpgradesInPlaceAndPreservesRunHistory()
    {
        using var scope = RegressionTestPackageScope.Create();
        var path = GetDatabasePath(scope);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var sessionId = Guid.NewGuid();
        var userTurnId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        using (var connection = OpenDatabase(path))
        using (var command = connection.CreateCommand())
        {
            // Use the independently checksummed version 3 SQL, including its transcript indexes.
            var baseline = SchemaSql("BaselineSql") + SchemaSql("TranscriptIndexSql");
            command.CommandText = baseline + """

                INSERT INTO SchemaMigrations VALUES (3, $name, $checksum, 'previous-install');
                INSERT INTO AgentSessions (SessionId, Title, State, CreatedAtUtc, UpdatedAtUtc, NextTurnSequence)
                    VALUES ($id, 'Existing conversation', 'Completed', $now, $now, 2);
                INSERT INTO AgentRuns (RunId, SessionId, RunRevision, Epoch, Status, ProfileId, UserMessage,
                    StartedAtUtc, UpdatedAtUtc, FinishedAtUtc, UserTurnId, ExecutionStartedAtUtc)
                    VALUES ($run, $id, 7, 3, 'Completed', 'old.profile', 'Keep my message', $now, $now, $now, $turn, $now);
                INSERT INTO AgentTurns (TurnId, SessionId, Role, Kind, CreatedAtUtc, UpdatedAtUtc, RunId, RunRevision, TurnSequence)
                    VALUES ($turn, $id, 'User', 'Message', $now, $now, $run, 7, 1);
                INSERT INTO AgentTurnItems (ItemId, TurnId, SequenceNumber, Kind, TextContent)
                    VALUES ($item, $turn, 0, 'Text', 'Keep my message');
                INSERT INTO AgentRunCheckpoints VALUES ($checkpoint, $id, 7, 'Completed', 'Already done', $now);
                """;
            command.Parameters.AddWithValue("$name", AgentLocalStore.BaselineName);
            command.Parameters.AddWithValue("$checksum", AgentLocalStore.BaselineChecksum);
            command.Parameters.AddWithValue("$id", sessionId.ToString());
            command.Parameters.AddWithValue("$run", runId.ToString());
            command.Parameters.AddWithValue("$turn", userTurnId.ToString());
            command.Parameters.AddWithValue("$item", Guid.NewGuid().ToString());
            command.Parameters.AddWithValue("$checkpoint", Guid.NewGuid().ToString());
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            command.ExecuteNonQuery();
        }
        using var store = new AgentLocalStore(scope.Context);
        Assert.Equal("Existing conversation", store.GetSession(sessionId)?.Title);
        Assert.Equal(userTurnId, store.GetRun(runId)?.UserTurnId);
        Assert.Equal("Keep my message", Assert.Single(store.GetTurn(userTurnId)!.Items).TextContent);
        Assert.Equal(7, store.GetLatestCheckpoint(sessionId)?.RunRevision);
        using var migrated = OpenDatabase(path);
        Assert.Equal("previous-install", ExecuteString(migrated, "SELECT AppliedAtUtc FROM SchemaMigrations WHERE Version = 3;"));
        Assert.Equal(0, ExecuteInt64(migrated, "SELECT COUNT(*) FROM AgentSessionInputs;"));
        Assert.True(ColumnExists(migrated, "AgentRuns", "ClosedToSteering"));
    }

    [Fact]
    public void VersionFourInboxKeepsDeliveryIdentityAndFifoOrderWithoutGrantingPackageAccess()
    {
        using var scope = RegressionTestPackageScope.Create();
        var path = GetDatabasePath(scope);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var session = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var package = Guid.NewGuid();
        var delivered = Guid.NewGuid();
        var run = Guid.NewGuid();
        using (var connection = OpenDatabase(path))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = SchemaSql("BaselineSql") + SchemaSql("TranscriptIndexSql") + "\n" + SchemaSql("InboxSql") + """

                INSERT INTO SchemaMigrations VALUES (3, $baseline, $baselineHash, 'old'), (4, $inbox, $inboxHash, 'old');
                INSERT INTO AgentSessions (SessionId, Title, State, CreatedAtUtc, UpdatedAtUtc)
                    VALUES ($session, 'Retained', 'Idle', $now, $now);
                INSERT INTO AgentSessionInputs
                    (Sequence, Caller, RequestId, TurnId, SessionId, ProfileId, WorkspaceId, ExpectedRunRevision, Mode, Fingerprint, Body, State, DeliveredRunId)
                VALUES (7, '', $delivered, $delivered, $session, 'p', 'w', 2, 'Queue', $hash, NULL, 'Delivered', $run),
                       (9, '', $first, $first, $session, 'p', 'w', 2, 'Queue', $hash, 'first', 'Pending', NULL),
                       (12, 'example.package', $package, $package, $session, 'p', 'w', 0, 'Queue', $hash, 'old package', 'Pending', NULL),
                       (14, '', $second, $second, $session, 'p', 'w', 2, 'Queue', $hash, 'second', 'Pending', NULL),
                       (19, ':background-child', $child, $child, $session, 'p', 'w', 2, 'Queue', $hash, 'Scout', 'Pending', NULL);
                """;
            command.Parameters.AddWithValue("$baseline", AgentLocalStore.BaselineName);
            command.Parameters.AddWithValue("$baselineHash", AgentLocalStore.BaselineChecksum);
            command.Parameters.AddWithValue("$inbox", AgentLocalStore.InboxName);
            command.Parameters.AddWithValue("$inboxHash", AgentLocalStore.InboxChecksum);
            command.Parameters.AddWithValue("$session", session.ToString());
            command.Parameters.AddWithValue("$first", first.ToString());
            command.Parameters.AddWithValue("$second", second.ToString());
            command.Parameters.AddWithValue("$package", package.ToString());
            command.Parameters.AddWithValue("$delivered", delivered.ToString());
            command.Parameters.AddWithValue("$child", Guid.NewGuid().ToString());
            command.Parameters.AddWithValue("$run", run.ToString());
            command.Parameters.AddWithValue("$hash", new string('a', 64));
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            command.ExecuteNonQuery();
        }
        using var migrated = new AgentLocalStore(scope.Context);
        Assert.Empty(migrated.GetSubmissionGrants(session));
        Assert.Equal(run, migrated.GetInputReceipt("", delivered)!.RunId);
        using var verify = OpenDatabase(path);
        Assert.Equal(0L, ExecuteInt64(verify, "SELECT COUNT(*) FROM AgentSessionInputGrants;"));
        Assert.Equal("9:first|14:second|19:Scout", ExecuteString(verify,
            "SELECT group_concat(Sequence || ':' || Body, '|' ORDER BY Sequence) FROM AgentSessionInputs WHERE State = 'Pending';"));
        Assert.Equal("Cancelled", ExecuteString(verify, "SELECT State FROM AgentSessionInputs WHERE Caller = 'example.package' AND Body IS NULL;"));
        Assert.Equal("old", ExecuteString(verify, "SELECT AppliedAtUtc FROM SchemaMigrations WHERE Version = 4;"));
    }

    [Fact]
    public void ChangedInboxLedgerIsRejectedWithoutRepair()
    {
        using var scope = RegressionTestPackageScope.Create();
        using (var store = new AgentLocalStore(scope.Context)) { }
        using var connection = OpenDatabase(GetDatabasePath(scope));
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE SchemaMigrations SET Checksum = 'changed' WHERE Version = 4;";
        Assert.Equal(1, command.ExecuteNonQuery());
        var error = Assert.Throws<InvalidOperationException>(() => new AgentLocalStore(scope.Context));
        Assert.Contains("ledger validation failed", error.Message);
        Assert.Equal("changed", ExecuteString(connection, "SELECT Checksum FROM SchemaMigrations WHERE Version = 4;"));
    }

    [Fact]
    public void ConcurrentFreshStores_ApplyEachMigrationOnce()
    {
        using var scope = RegressionTestPackageScope.Create();

        Parallel.For(0, 12, _ => new AgentLocalStore(scope.Context));

        using var connection = OpenDatabase(GetDatabasePath(scope));
        Assert.Equal(3L, ExecuteInt64(connection, "SELECT COUNT(*) FROM SchemaMigrations;"));
    }

    [Fact]
    public void EmptyDatabaseFile_IsAccepted()
    {
        using var scope = RegressionTestPackageScope.Create();
        var databasePath = GetDatabasePath(scope);
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        File.WriteAllBytes(databasePath, []);

        _ = new AgentLocalStore(scope.Context);

        using var connection = OpenDatabase(databasePath);
        Assert.Equal(3L, ExecuteInt64(connection, "SELECT COUNT(*) FROM SchemaMigrations;"));
    }

    [Theory]
    [InlineData("ledgerless")]
    [InlineData("partial")]
    [InlineData("old-ledger")]
    [InlineData("tampered")]
    public void UnsupportedDatabase_IsRejectedWithoutMutation(string shape)
    {
        using var scope = RegressionTestPackageScope.Create();
        var databasePath = GetDatabasePath(scope);
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        using (var connection = OpenDatabase(databasePath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = shape switch
            {
                "ledgerless" => "CREATE TABLE ExistingData (Value TEXT); INSERT INTO ExistingData VALUES ('keep');",
                "partial" => "CREATE TABLE SchemaMigrations (Version INTEGER PRIMARY KEY, Name TEXT NOT NULL);",
                "old-ledger" => """
                    CREATE TABLE SchemaMigrations (
                        Version INTEGER PRIMARY KEY,
                        Name TEXT NOT NULL,
                        Checksum TEXT NOT NULL,
                        AppliedAtUtc TEXT NOT NULL);
                    INSERT INTO SchemaMigrations VALUES (21, 'legacy-tool-execution-identities', 'old', '2026-01-01T00:00:00Z');
                    """,
                "tampered" => $"""
                    CREATE TABLE SchemaMigrations (
                        Version INTEGER PRIMARY KEY,
                        Name TEXT NOT NULL,
                        Checksum TEXT NOT NULL,
                        AppliedAtUtc TEXT NOT NULL);
                    INSERT INTO SchemaMigrations VALUES ({AgentLocalStore.BaselineVersion}, '{AgentLocalStore.BaselineName}', 'tampered', '2026-01-01T00:00:00Z');
                    """,
                _ => throw new ArgumentOutOfRangeException(nameof(shape)),
            };
            command.ExecuteNonQuery();
        }
        var before = File.ReadAllBytes(databasePath);

        var exception = Assert.Throws<InvalidOperationException>(() => new AgentLocalStore(scope.Context));

        Assert.Contains("migration ledger validation failed", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, File.ReadAllBytes(databasePath));
    }

    [Fact]
    public void CurrentStore_ReopensWithoutChangingLedger()
    {
        using var scope = RegressionTestPackageScope.Create();
        var first = new AgentLocalStore(scope.Context);
        using (var connection = OpenDatabase(first.DatabasePath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT AppliedAtUtc FROM SchemaMigrations;";
            var appliedAt = (string)command.ExecuteScalar()!;
            _ = new AgentLocalStore(scope.Context);
            Assert.Equal(appliedAt, ExecuteString(connection, "SELECT AppliedAtUtc FROM SchemaMigrations;"));
        }
    }

    private static string GetDatabasePath(RegressionTestPackageScope scope)
        => scope.Context.Storage.RoleLocalWorkspace.GetLocalPath("agent/agent.db");

    private static string SchemaSql(string field)
        => (string)typeof(AgentLocalStore).GetField(field,
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;

    private static string Checksum(string sql) => Convert.ToHexStringLower(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sql)));

    private static SqliteConnection OpenDatabase(string databasePath)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false,
        }.ToString());
        connection.Open();
        return connection;
    }

    private static long ExecuteInt64(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static string ExecuteString(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar())!;
    }

    private static bool TableExists(SqliteConnection connection, string tableName)
        => ObjectExists(connection, "table", tableName);

    private static bool IndexExists(SqliteConnection connection, string indexName)
        => ObjectExists(connection, "index", indexName);

    private static bool TriggerExists(SqliteConnection connection, string triggerName)
        => ObjectExists(connection, "trigger", triggerName);

    private static bool ObjectExists(SqliteConnection connection, string type, string name)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = $type AND name = $name;";
        command.Parameters.AddWithValue("$type", type);
        command.Parameters.AddWithValue("$name", name);
        return command.ExecuteScalar() is not null;
    }

    private static bool ColumnExists(SqliteConnection connection, string tableName, string columnName)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({tableName});";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
