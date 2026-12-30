using Microsoft.Data.Sqlite;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Services;

namespace Sunder.Package.Agent.Storage;

public sealed partial class AgentLocalStore
{
    internal const string HumanCaller = "";
    private const int MaxPendingInputs = 32;

    private const string InputColumns = """
        TurnId, Caller, RequestId, SessionId, Mode, State, DeliveredRunId, ProfileId, WorkspaceId, ExpectedRunRevision, Fingerprint, Body, Sequence
        """;

    // Delivery clears the body. The saved fingerprint still identifies the
    // original message when a reply is lost and the caller checks its receipt.
    private sealed record StoredSessionInput(Guid TurnId, string Caller, AgentInputReceipt Receipt, string ProfileId,
        string WorkspaceId, long ExpectedRevision, string Fingerprint, string? Body, long Sequence)
    {
        internal bool HasValidIdentity => TurnId != Guid.Empty && Receipt.RequestId != Guid.Empty && Receipt.SessionId != Guid.Empty
            && (Caller != HumanCaller || TurnId == Receipt.RequestId)
            && (Receipt.State != AgentInputState.Delivered || Receipt.RunId.HasValue);

        internal bool Matches(Guid sessionId, string profileId, string workspaceId, AgentInputMode mode,
            long expectedRevision, string message)
            => HasValidIdentity && Receipt.SessionId == sessionId && ProfileId == profileId && WorkspaceId == workspaceId
                && Receipt.Mode == mode && ExpectedRevision == expectedRevision
                && (Receipt.State != AgentInputState.Pending || Body == message)
                && Fingerprint == AgentUserTurnRequestFingerprint.Compute(sessionId, profileId, workspaceId,
                    message, AgentRunAdmissionKind.Normal, null, []);
    }

    internal AgentInputReceipt SubmitSessionInput(string caller, Guid requestId, Guid sessionId, string profileId,
        string workspaceId, AgentInputMode mode, long expectedRevision, string message)
    {
        // SteerChild writes the reserved parent-task sender only after validating the active delegation.
        if (caller != HumanCaller && !IsSubmissionPackageId(caller))
            throw new AgentSubmissionAccessException();
        using var connection = CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        EnsureRuntimeGenerationCurrent(connection, transaction);
        var receipt = WriteSessionInput(connection, transaction, caller, requestId, sessionId, profileId,
            workspaceId, mode, expectedRevision, message);
        transaction.Commit();
        return receipt;
    }

    private AgentInputReceipt WriteSessionInput(SqliteConnection connection, SqliteTransaction transaction,
        string caller, Guid requestId, Guid sessionId, string profileId, string workspaceId, AgentInputMode mode,
        long expectedRevision, string message)
    {
        if (requestId == Guid.Empty || string.IsNullOrWhiteSpace(message) || message.Length > 65_536 || !Enum.IsDefined(mode))
            throw new AgentUserTurnAdmissionException("A session input needs a request ID and 1–65,536 characters of text.");
        if (expectedRevision < 0 || sessionId == Guid.Empty || string.IsNullOrWhiteSpace(profileId) || string.IsNullOrWhiteSpace(workspaceId))
            throw new AgentUserTurnAdmissionException("A session, workspace, profile, and valid run revision are required.");
        if (ReadSessionInput(connection, transaction, caller, requestId) is { } existing)
        {
            if (!existing.Matches(sessionId, profileId, workspaceId, mode, expectedRevision, message))
                throw new AgentUserTurnConflictException(requestId);
            return existing.Receipt;
        }
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$caller", caller);
        command.Parameters.AddWithValue("$id", requestId.ToString());
        if (caller != HumanCaller && caller != ChildSteerCaller)
            RequireSubmissionGrant(connection, transaction, sessionId, profileId, workspaceId, caller, mode);
        else if (!EnabledForInput(transaction, profileId, workspaceId))
            throw new AgentUserTurnAdmissionException("Select an enabled agent for this workspace.");
        if (!string.Equals(GetSession(connection, transaction, sessionId)?.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase))
            throw new AgentUserTurnAdmissionException("The selected session is unavailable in this workspace.");
        command.Parameters.AddWithValue("$session", sessionId.ToString());
        command.Parameters.AddWithValue("$profile", profileId);
        command.CommandText = "SELECT COUNT(*) FROM AgentSessionInputs WHERE SessionId = $session AND State = 'Pending';";
        if ((long)command.ExecuteScalar()! >= MaxPendingInputs)
            throw new AgentUserTurnAdmissionException($"This session already has {MaxPendingInputs} pending inputs.");
        command.CommandText = """
            SELECT RunRevision, ProfileId, ClosedToSteering, FinishedAtUtc, Status FROM AgentRuns
            WHERE SessionId = $session ORDER BY RunRevision DESC LIMIT 1;
            """;
        using (var reader = command.ExecuteReader())
        {
            var hasRun = reader.Read();
            var needsRevision = caller == HumanCaller || mode == AgentInputMode.Steer;
            if (needsRevision && (hasRun ? reader.GetInt64(0) : 0) != expectedRevision)
                throw new AgentUserTurnAdmissionException("The session has moved to another run. Review it before sending.");
            if (mode == AgentInputMode.Steer &&
                (!hasRun || reader.GetString(1) != profileId || reader.GetBoolean(2) || !reader.IsDBNull(3)))
                throw new AgentUserTurnAdmissionException("This run can no longer take steering input.");
            if (caller == HumanCaller && hasRun && reader.GetString(4) is "Stopped" or "Interrupted")
                throw new AgentUserTurnAdmissionException("The selected run has ended. Send a new message instead.");
        }
        var turnId = caller == HumanCaller ? requestId : Guid.NewGuid();
        command.CommandText = "SELECT 1 FROM AgentSessionInputs WHERE TurnId = $turn;";
        command.Parameters.AddWithValue("$turn", turnId.ToString());
        if (command.ExecuteScalar() is not null || GetTurn(connection, turnId, transaction) is not null
            || GetRunByUserTurnId(connection, transaction, turnId) is not null)
            throw new AgentUserTurnConflictException(requestId);
        command.CommandText = """
            INSERT INTO AgentSessionInputs (Caller, RequestId, TurnId, SessionId, ProfileId, WorkspaceId,
                ExpectedRunRevision, Mode, Fingerprint, Body, State)
            VALUES ($caller, $id, $turn, $session, $profile, $workspace, $revision, $mode, $fingerprint, $body, 'Pending');
            """;
        command.Parameters.AddWithValue("$workspace", workspaceId);
        command.Parameters.AddWithValue("$revision", expectedRevision);
        command.Parameters.AddWithValue("$mode", mode.ToString());
        command.Parameters.AddWithValue("$fingerprint", AgentUserTurnRequestFingerprint.Compute(sessionId, profileId,
            workspaceId, message, AgentRunAdmissionKind.Normal, null, []));
        command.Parameters.AddWithValue("$body", message);
        command.ExecuteNonQuery();
        return new(requestId, sessionId, mode, AgentInputState.Pending, null);
    }

    internal AgentInputReceipt? GetInputReceipt(string caller, Guid requestId)
    {
        using var connection = CreateConnection();
        connection.Open();
        return ReadSessionInput(connection, null, caller, requestId)?.Receipt;
    }

    private static StoredSessionInput? ReadSessionInput(SqliteConnection connection, SqliteTransaction? transaction, string caller, Guid requestId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {InputColumns} FROM AgentSessionInputs WHERE Caller = $caller AND RequestId = $id;";
        command.Parameters.AddWithValue("$caller", caller);
        command.Parameters.AddWithValue("$id", requestId.ToString());
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadSessionInput(reader) : null;
    }

    private static Guid? ReadInputId(SqliteDataReader reader, int column)
        => !reader.IsDBNull(column) && Guid.TryParseExact(reader.GetString(column), "D", out var id) && id != Guid.Empty
            ? id : null;

    private static StoredSessionInput ReadSessionInput(SqliteDataReader reader)
    {
        var receipt = new AgentInputReceipt(ReadInputId(reader, 2) ?? Guid.Empty, ReadInputId(reader, 3) ?? Guid.Empty,
            Enum.Parse<AgentInputMode>(reader.GetString(4)), Enum.Parse<AgentInputState>(reader.GetString(5)),
            ReadInputId(reader, 6));
        return new(ReadInputId(reader, 0) ?? Guid.Empty, reader.GetString(1), receipt, reader.GetString(7), reader.GetString(8),
            reader.GetInt64(9), reader.GetString(10), reader.IsDBNull(11) ? null : reader.GetString(11), reader.GetInt64(12));
    }

    internal AgentRunCommandStatus GetHumanCommandStatus(Guid sessionId, Guid userTurnId)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS (SELECT 1 FROM AgentSessionInputs WHERE Caller = '' AND RequestId = $id AND SessionId = $session)
                OR EXISTS (SELECT 1 FROM AgentRuns r WHERE UserTurnId = $id AND SessionId = $session
                    AND NOT EXISTS (SELECT 1 FROM AgentSessionInputs i WHERE i.TurnId = r.UserTurnId AND i.Caller != ''));
            """;
        command.Parameters.AddWithValue("$id", userTurnId.ToString());
        command.Parameters.AddWithValue("$session", sessionId.ToString());
        return (long)command.ExecuteScalar()! == 0 ? AgentRunCommandStatus.Absent : AgentRunCommandStatus.Committed;
    }

    internal AgentSessionInputStatus? GetInputStatus(Guid sessionId)
    {
        using var connection = CreateConnection();
        connection.Open();
        return GetInputStatus(connection, null, sessionId);
    }

    internal bool HasPendingSteer(AgentDurableRunKey key)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT 1 FROM AgentSessionInputs
            WHERE SessionId = $session AND ExpectedRunRevision = $revision AND Mode = 'Steer' AND State = 'Pending'
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$session", key.SessionId.ToString());
        command.Parameters.AddWithValue("$revision", key.RunRevision);
        return command.ExecuteScalar() is not null;
    }

    private static AgentSessionInputStatus? GetInputStatus(SqliteConnection connection, SqliteTransaction? transaction, Guid sessionId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$session", sessionId.ToString());
        // One snapshot for the counts and the pending rows. Package and child
        // inputs still count for Stop but must never be presented as "You".
        command.CommandText = """
            SELECT latest.State, i.Mode, i.TurnId, CASE WHEN i.Caller = '' THEN i.Body END
            FROM (SELECT State FROM AgentSessionInputs WHERE SessionId = $session ORDER BY Sequence DESC LIMIT 1) latest
            LEFT JOIN AgentSessionInputs i ON i.SessionId = $session AND i.State = 'Pending'
            ORDER BY i.Sequence;
            """;
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var lastState = Enum.Parse<AgentInputState>(reader.GetString(0));
        var steers = 0;
        var queued = 0;
        var messages = new List<AgentPendingMessage>();
        do
        {
            if (reader.IsDBNull(1)) break;
            var mode = Enum.Parse<AgentInputMode>(reader.GetString(1));
            if (mode == AgentInputMode.Steer) steers++; else queued++;
            if (!reader.IsDBNull(3) && ReadInputId(reader, 2) is { } id)
                messages.Add(new(id, mode, reader.GetString(3)));
        } while (reader.Read());
        // Bound the private snapshot even for 32 simultaneous maximum-size
        // submissions. The durable body and eventual transcript stay complete.
        var limit = 128 * 1024 / Math.Max(1, messages.Count);
        for (var i = 0; i < messages.Count; i++)
        {
            var text = messages[i].Text;
            if (text.Length <= limit) continue;
            var end = char.IsLowSurrogate(text[limit]) ? limit - 1 : limit;
            messages[i] = messages[i] with { Text = text[..end] + "…" };
        }
        return new(steers, queued, lastState, messages);
    }

    internal AgentUserTurnAdmissionResult? AdmitNextQueuedInput()
        => WithRecoveryConnection<AgentUserTurnAdmissionResult?>(AdmitNextQueuedInput);

    // Selection and creation use the same write transaction as the receipt update.
    // A second dispatcher or a restart can never create a second run for an input.
    private AgentUserTurnAdmissionResult? AdmitNextQueuedInput(SqliteConnection connection)
    {
        const string query = $"""
            SELECT {InputColumns} FROM AgentSessionInputs i
            WHERE State = 'Pending' AND Mode = 'Queue'
              AND {ReadyInputPredicate}
              AND NOT EXISTS (SELECT 1 FROM AgentRuns r WHERE r.SessionId = i.SessionId AND r.FinishedAtUtc IS NULL)
            ORDER BY Sequence LIMIT 1;
            """;
        using var command = connection.CreateCommand();
        command.CommandText = query;
        command.Parameters.AddWithValue("$background", BackgroundResultCaller);
        // Most dispatcher scans are idle. Do not acquire the database writer on that path.
        if (command.ExecuteScalar() is null) return null;
        using var transaction = connection.BeginTransaction(deferred: false);
        EnsureRuntimeGenerationCurrent(connection, transaction);
        command.Transaction = transaction;
        // Skip invalid reservations in sequence without waiting for another
        // dispatcher wake. Bound the writer to one inbox worth of work per scan.
        AgentUserTurnAdmissionResult? admission = null;
        for (var i = 0; i < MaxPendingInputs; i++)
        {
            StoredSessionInput input;
            using (var reader = command.ExecuteReader())
            {
                if (!reader.Read()) break;
                input = ReadSessionInput(reader);
            }
            if (IsSubmissionPackageId(input.Caller) && !EnabledForInput(transaction, input.ProfileId, input.WorkspaceId))
            {
                RevokeWorkspaceGrants(transaction, input.ProfileId);
                continue;
            }
            var text = RenderInput(connection, transaction, input);
            if (text is null)
            {
                FinishInput(connection, transaction, input, deliveredTo: null);
                continue;
            }
            var request = new AgentUserTurnAdmissionRequest(input.TurnId, input.Receipt.SessionId, input.ProfileId,
                input.WorkspaceId, text, AgentRunAdmissionKind.Normal, null, input.Fingerprint, [])
            { CallerPackageId = input.Caller == HumanCaller ? null : input.Caller };
            admission = AdmitUserTurn(connection, transaction, request, [], AgentDurableRunStatus.Preparing);
            FinishInput(connection, transaction, input, admission.Run.Key.RunId);
            break;
        }
        transaction.Commit();
        return admission;
    }

    internal IReadOnlyList<AgentTurnRecord> DeliverSteers(AgentDurableRunKey key, long epoch, bool completing)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        // A parent-task input names a single run in the recorded tool call.
        // Include mismatched revisions so they can be cancelled at this boundary.
        command.CommandText = $"""
            SELECT {InputColumns} FROM AgentSessionInputs i WHERE SessionId = $session
                AND State = 'Pending' AND {ReadyInputPredicate}
                AND (Caller = $task OR (ExpectedRunRevision = $revision AND (Mode = 'Steer' OR Caller = $background)))
                ORDER BY Sequence;
            """;
        command.Parameters.AddWithValue("$session", key.SessionId.ToString());
        command.Parameters.AddWithValue("$revision", key.RunRevision);
        command.Parameters.AddWithValue("$background", BackgroundResultCaller);
        command.Parameters.AddWithValue("$task", ChildSteerCaller);
        if (!completing && command.ExecuteScalar() is null) return [];
        using var transaction = connection.BeginTransaction(deferred: false);
        command.Transaction = transaction;
        EnsureRuntimeGenerationCurrent(connection, transaction);
        var run = GetRun(connection, transaction, key.RunId);
        if (run?.Key != key || run.Epoch != epoch || run.Status != AgentDurableRunStatus.Running ||
            HasNewerRun(connection, transaction, key.SessionId, key.RunRevision) || HasOpenToolExecutions(connection, transaction, key))
            throw new AgentRunTranscriptWriteRejectedException();
        var inputs = new List<StoredSessionInput>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read()) inputs.Add(ReadSessionInput(reader));
        }
        if (inputs.Count != 0 && WorkspaceProfileId.IsChild(run.ProfileId)
            && !EnabledForInput(transaction, run.ProfileId, run.WorkspaceId))
            throw new AgentUserTurnAdmissionException("The workspace subagent changed before steering could be delivered.");
        if (inputs.Any(i => IsSubmissionPackageId(i.Caller)) && !EnabledForInput(transaction, run.ProfileId, run.WorkspaceId))
        {
            RevokeWorkspaceGrants(transaction, run.ProfileId);
            inputs.RemoveAll(i => IsSubmissionPackageId(i.Caller));
        }
        var turns = new List<AgentTurnRecord>(inputs.Count);
        foreach (var input in inputs)
        {
            var id = input.TurnId;
            var text = RenderInput(connection, transaction, input, run);
            if (text is null)
            {
                FinishInput(connection, transaction, input, deliveredTo: null);
                continue;
            }
            var now = DateTimeOffset.UtcNow;
            var turn = InsertTurn(connection, transaction, CreateTextTurn(id, key.SessionId, AgentMessageRole.User,
                AgentTurnKind.Message, text, now, now), runKey: key);
            if (input.Caller == HumanCaller)
                EnqueueRunLifecycleEvent(connection, transaction, AgentLifecycleEventKind.UserTurnAdded,
                    $"user-turn:{id:N}", key, triggerTurn: turn);
            FinishInput(connection, transaction, input, key.RunId);
            turns.Add(turn);
        }
        if (completing && turns.Count == 0)
        {
            command.CommandText = "UPDATE AgentRuns SET ClosedToSteering = 1 WHERE RunId = $run;";
            command.Parameters.AddWithValue("$run", key.RunId.ToString());
            command.ExecuteNonQuery();
        }
        transaction.Commit();
        return turns;
    }

    // Use the row selected in this transaction, even if a damaged turn ID
    // cannot be parsed. It must not block later inputs or select another row.
    private static void FinishInput(SqliteConnection connection, SqliteTransaction transaction,
        StoredSessionInput input, Guid? deliveredTo)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE AgentSessionInputs SET State = $state, Body = NULL, DeliveredRunId = $run
            WHERE Sequence = $sequence AND State = 'Pending';
            """;
        command.Parameters.AddWithValue("$state", deliveredTo.HasValue ? "Delivered" : "Cancelled");
        command.Parameters.AddWithValue("$run", deliveredTo is { } run ? run.ToString() : DBNull.Value);
        command.Parameters.AddWithValue("$sequence", input.Sequence);
        if (command.ExecuteNonQuery() != 1) throw new AgentRunTranscriptWriteRejectedException();
    }

    internal bool CancelPendingInputs(Guid sessionId)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        EnsureRuntimeGenerationCurrent(connection, transaction);
        var changed = CancelPendingInputs(connection, transaction, sessionId);
        transaction.Commit();
        return changed;
    }

    private static bool CancelPendingInputs(SqliteConnection connection, SqliteTransaction transaction, Guid sessionId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE AgentSessionInputs SET State = 'Cancelled', Body = NULL WHERE SessionId = $session AND State = 'Pending';";
        command.Parameters.AddWithValue("$session", sessionId.ToString());
        return command.ExecuteNonQuery() > 0;
    }

    private static bool IsActiveRevision(SqliteConnection connection, SqliteTransaction transaction, Guid sessionId, long revision)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT 1 FROM AgentRuns WHERE SessionId = $session AND RunRevision = $revision AND FinishedAtUtc IS NULL
              AND NOT EXISTS (SELECT 1 FROM AgentRuns WHERE SessionId = $session AND RunRevision > $revision);
            """;
        command.Parameters.AddWithValue("$session", sessionId.ToString());
        command.Parameters.AddWithValue("$revision", revision);
        return command.ExecuteScalar() is not null;
    }
}
