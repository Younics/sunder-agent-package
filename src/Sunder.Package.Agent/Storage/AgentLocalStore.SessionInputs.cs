using Microsoft.Data.Sqlite;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Services;

namespace Sunder.Package.Agent.Storage;

public sealed partial class AgentLocalStore
{
    internal const string HumanCaller = "";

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
        var fingerprint = AgentUserTurnRequestFingerprint.Compute(sessionId, profileId, workspaceId, message,
            AgentRunAdmissionKind.Normal, null, []);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$caller", caller);
        command.Parameters.AddWithValue("$id", requestId.ToString());
        command.CommandText = """
            SELECT SessionId, Mode, ExpectedRunRevision, Fingerprint, State, DeliveredRunId
            FROM AgentSessionInputs WHERE Caller = $caller AND RequestId = $id;
            """;
        using (var reader = command.ExecuteReader())
        {
            if (reader.Read())
            {
                if (reader.GetString(3) != fingerprint || reader.GetString(1) != mode.ToString() || reader.GetInt64(2) != expectedRevision)
                    throw new AgentUserTurnConflictException(requestId);
                return new(requestId, sessionId, mode, Enum.Parse<AgentInputState>(reader.GetString(4)),
                    reader.IsDBNull(5) ? null : Guid.Parse(reader.GetString(5)));
            }
        }
        if (caller != HumanCaller && caller != ChildSteerCaller)
            RequireSubmissionGrant(connection, transaction, sessionId, profileId, workspaceId, caller, mode);
        else if (!EnabledForInput(transaction, profileId, workspaceId))
            throw new AgentUserTurnAdmissionException("Select an enabled agent for this workspace.");
        if (!string.Equals(GetSession(connection, transaction, sessionId)?.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase))
            throw new AgentUserTurnAdmissionException("The selected session is unavailable in this workspace.");
        command.Parameters.AddWithValue("$session", sessionId.ToString());
        command.Parameters.AddWithValue("$profile", profileId);
        command.CommandText = "SELECT COUNT(*) FROM AgentSessionInputs WHERE SessionId = $session AND State = 'Pending';";
        if ((long)command.ExecuteScalar()! >= 32)
            throw new AgentUserTurnAdmissionException("This session already has 32 pending inputs.");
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
        command.Parameters.AddWithValue("$fingerprint", fingerprint);
        command.Parameters.AddWithValue("$body", message);
        command.ExecuteNonQuery();
        return new(requestId, sessionId, mode, AgentInputState.Pending, null);
    }

    internal AgentInputReceipt? GetInputReceipt(string caller, Guid requestId)
    {
        using var connection = CreateConnection();
        connection.Open();
        return GetInputReceipt(connection, null, caller, requestId);
    }

    private static AgentInputReceipt? GetInputReceipt(SqliteConnection connection, SqliteTransaction? transaction, string caller, Guid requestId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT SessionId, Mode, State, DeliveredRunId FROM AgentSessionInputs WHERE Caller = $caller AND RequestId = $id;
            """;
        command.Parameters.AddWithValue("$caller", caller);
        command.Parameters.AddWithValue("$id", requestId.ToString());
        using var reader = command.ExecuteReader();
        return !reader.Read() ? null : new(requestId, Guid.Parse(reader.GetString(0)), Enum.Parse<AgentInputMode>(reader.GetString(1)),
            Enum.Parse<AgentInputState>(reader.GetString(2)), reader.IsDBNull(3) ? null : Guid.Parse(reader.GetString(3)));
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
            if (!reader.IsDBNull(3))
                messages.Add(new(Guid.Parse(reader.GetString(2)), mode, reader.GetString(3)));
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
            SELECT TurnId, SessionId, ProfileId, WorkspaceId, Body, Fingerprint, Caller, RequestId FROM AgentSessionInputs i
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
        AgentUserTurnAdmissionRequest request;
        Guid requestId;
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) return null;
            request = new(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), AgentRunAdmissionKind.Normal, null, reader.GetString(5), [])
            { CallerPackageId = reader.GetString(6) is { Length: > 0 } caller ? caller : null };
            requestId = Guid.Parse(reader.GetString(7));
        }
        if (IsSubmissionPackageId(request.CallerPackageId) && !EnabledForInput(transaction, request.ProfileId, request.WorkspaceId))
        {
            RevokeWorkspaceGrants(transaction, request.ProfileId);
            transaction.Commit();
            return null;
        }
        if (request.CallerPackageId is { } package)
            request = request with { UserMessage = RenderInput(connection, transaction, package, requestId, request.UserMessage) };
        var admission = AdmitUserTurn(connection, transaction, request, [], AgentDurableRunStatus.Preparing);
        MarkDelivered(connection, transaction, request.UserTurnId, admission.Run.Key.RunId);
        transaction.Commit();
        return admission;
    }

    internal IReadOnlyList<AgentTurnRecord> DeliverSteers(AgentDurableRunKey key, long epoch, bool completing)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT TurnId, Body, Caller, RequestId FROM AgentSessionInputs i WHERE SessionId = $session
                AND (Mode = 'Steer' OR Caller = $background) AND {ReadyInputPredicate}
                AND ExpectedRunRevision = $revision AND State = 'Pending' ORDER BY Sequence;
            """;
        command.Parameters.AddWithValue("$session", key.SessionId.ToString());
        command.Parameters.AddWithValue("$revision", key.RunRevision);
        command.Parameters.AddWithValue("$background", BackgroundResultCaller);
        if (!completing && command.ExecuteScalar() is null) return [];
        using var transaction = connection.BeginTransaction(deferred: false);
        command.Transaction = transaction;
        EnsureRuntimeGenerationCurrent(connection, transaction);
        var run = GetRun(connection, transaction, key.RunId);
        if (run?.Key != key || run.Epoch != epoch || run.Status != AgentDurableRunStatus.Running ||
            HasNewerRun(connection, transaction, key.SessionId, key.RunRevision) || HasOpenToolExecutions(connection, transaction, key))
            throw new AgentRunTranscriptWriteRejectedException();
        var inputs = new List<(Guid Id, string Body, string Caller, Guid RequestId)>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read()) inputs.Add((Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), Guid.Parse(reader.GetString(3))));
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
        foreach (var (id, message, caller, requestId) in inputs)
        {
            var now = DateTimeOffset.UtcNow;
            var turn = InsertTurn(connection, transaction, CreateTextTurn(id, key.SessionId, AgentMessageRole.User,
                AgentTurnKind.Message, RenderInput(connection, transaction, caller, requestId, message), now, now), runKey: key);
            if (caller == HumanCaller)
                EnqueueRunLifecycleEvent(connection, transaction, AgentLifecycleEventKind.UserTurnAdded,
                    $"user-turn:{id:N}", key, triggerTurn: turn);
            MarkDelivered(connection, transaction, id, key.RunId);
            turns.Add(turn);
        }
        if (completing && inputs.Count == 0)
        {
            command.CommandText = "UPDATE AgentRuns SET ClosedToSteering = 1 WHERE RunId = $run;";
            command.Parameters.AddWithValue("$run", key.RunId.ToString());
            command.ExecuteNonQuery();
        }
        transaction.Commit();
        return turns;
    }

    private static void MarkDelivered(SqliteConnection connection, SqliteTransaction transaction, Guid turnId, Guid runId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE AgentSessionInputs SET State = 'Delivered', Body = NULL, DeliveredRunId = $run WHERE TurnId = $turn;";
        command.Parameters.AddWithValue("$run", runId.ToString());
        command.Parameters.AddWithValue("$turn", turnId.ToString());
        command.ExecuteNonQuery();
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
