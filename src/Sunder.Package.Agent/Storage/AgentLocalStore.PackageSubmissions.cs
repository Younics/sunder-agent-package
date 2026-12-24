using Microsoft.Data.Sqlite;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Services;

namespace Sunder.Package.Agent.Storage;

public sealed partial class AgentLocalStore
{
    internal static bool IsSubmissionPackageId(string? caller)
        => caller is { Length: > 0 and <= 128 } && char.IsAsciiLetterOrDigit(caller[0])
            && caller.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    internal IReadOnlyList<AgentSessionInputGrant> GetSubmissionGrants(Guid sessionId)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Caller, AllowSteer FROM AgentSessionInputGrants WHERE SessionId = $session ORDER BY Caller;";
        command.Parameters.AddWithValue("$session", sessionId.ToString());
        using var reader = command.ExecuteReader();
        var grants = new List<AgentSessionInputGrant>();
        while (reader.Read())
            grants.Add(new(reader.GetString(0), reader.GetBoolean(1)));
        return grants;
    }

    // Only the private App/owner service calls this. A package cannot grant itself access by naming a session.
    internal void SetSubmissionGrant(Guid sessionId, string workspaceId, string profileId, string caller, bool? allowSteer)
    {
        if (!IsSubmissionPackageId(caller))
            throw new AgentUserTurnAdmissionException("Enter a package ID of up to 128 characters.");
        using var connection = CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        EnsureRuntimeGenerationCurrent(connection, transaction);
        var session = GetSession(connection, transaction, sessionId);
        if (session is null || session.ParentSessionId is not null || session.WorkspaceId != workspaceId
            || session.ProfileId != profileId || string.IsNullOrWhiteSpace(profileId))
            throw new AgentUserTurnAdmissionException("The session workspace or profile changed. Review it before granting access.");

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$session", sessionId.ToString());
        command.Parameters.AddWithValue("$caller", caller);
        command.Parameters.AddWithValue("$profile", profileId);
        command.Parameters.AddWithValue("$workspace", workspaceId);
        command.Parameters.AddWithValue("$steer", allowSteer == true ? 1 : 0);
        if (allowSteer is null)
        {
            command.CommandText = "DELETE FROM AgentSessionInputGrants WHERE SessionId = $session AND Caller = $caller;";
        }
        else
        {
            var scoped = WorkspaceProfileId.IsScoped(profileId);
            if (scoped && !EnabledForInput(transaction, profileId, workspaceId))
                throw new AgentUserTurnAdmissionException("Select an enabled agent for this workspace.");
            command.Parameters.AddWithValue("$scoped", scoped ? 1 : 0);
            command.CommandText = """
                SELECT ($scoped = 1 OR EXISTS(SELECT 1 FROM AgentProfiles WHERE ProfileId = $profile AND IsInternal = 0))
                    AND ((SELECT COUNT(*) FROM AgentSessionInputGrants WHERE SessionId = $session) < 32
                      OR EXISTS(SELECT 1 FROM AgentSessionInputGrants WHERE SessionId = $session AND Caller = $caller));
                """;
            if ((long)command.ExecuteScalar()! == 0)
                throw new AgentUserTurnAdmissionException("Select an available profile and at most 32 packages for this session.");
            command.CommandText = """
                INSERT INTO AgentSessionInputGrants (SessionId, Caller, ProfileId, WorkspaceId, AllowSteer)
                VALUES ($session, $caller, $profile, $workspace, $steer)
                ON CONFLICT(SessionId, Caller) DO UPDATE SET ProfileId = excluded.ProfileId,
                    WorkspaceId = excluded.WorkspaceId, AllowSteer = excluded.AllowSteer;
                """;
        }
        command.ExecuteNonQuery();
        if (allowSteer != true)
        {
            command.CommandText = """
                UPDATE AgentSessionInputs SET State = 'Cancelled', Body = NULL
                WHERE SessionId = $session AND Caller = $caller AND State = 'Pending' AND ($revoke = 1 OR Mode = 'Steer');
                """;
            command.Parameters.AddWithValue("$revoke", allowSteer is null ? 1 : 0);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private bool EnabledForInput(SqliteTransaction transaction, string profileId, string? workspaceId)
        => !WorkspaceProfileId.IsBound(profileId) || WorkspaceProfileId.Allows(profileId, workspaceId)
            && (WorkspaceProfileId.IsChild(profileId) ? CurrentWorkspaceChild(profileId, transaction)
                : GetWorkspaceProfile(profileId, transaction) is not null);

    private static void RevokeWorkspaceGrants(SqliteTransaction transaction, string profileId)
    {
        using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE AgentSessionInputs SET State = 'Cancelled', Body = NULL
            WHERE ProfileId = $profile AND State = 'Pending' AND Caller NOT IN ('', $background, $child);
            DELETE FROM AgentSessionInputGrants WHERE ProfileId = $profile;
            """;
        command.Parameters.AddWithValue("$profile", profileId);
        command.Parameters.AddWithValue("$background", BackgroundResultCaller);
        command.Parameters.AddWithValue("$child", ChildSteerCaller);
        command.ExecuteNonQuery();
    }

    private void RequireSubmissionGrant(SqliteConnection connection, SqliteTransaction transaction,
        Guid sessionId, string profileId, string workspaceId, string caller, AgentInputMode mode)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT 1 FROM AgentSessionInputGrants grantRow JOIN AgentSessions session ON session.SessionId = grantRow.SessionId
            WHERE grantRow.SessionId = $session AND grantRow.Caller = $caller AND session.ParentSessionId IS NULL
              AND grantRow.ProfileId = $profile AND session.ProfileId = $profile
              AND grantRow.WorkspaceId = $workspace AND session.WorkspaceId = $workspace
              AND ($queue = 1 OR grantRow.AllowSteer = 1);
            """;
        command.Parameters.AddWithValue("$session", sessionId.ToString());
        command.Parameters.AddWithValue("$caller", caller);
        command.Parameters.AddWithValue("$profile", profileId);
        command.Parameters.AddWithValue("$workspace", workspaceId);
        command.Parameters.AddWithValue("$queue", mode == AgentInputMode.Queue ? 1 : 0);
        if (command.ExecuteScalar() is null || !EnabledForInput(transaction, profileId, workspaceId))
            throw new AgentSubmissionAccessException();
    }

    internal bool HasOwnedPackageSubmission(AgentDurableRunKey run)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT 1 FROM AgentSessionInputs
            WHERE SessionId = $session AND DeliveredRunId = $run AND Mode = 'Queue'
              AND State = 'Delivered' AND Caller NOT IN ($human, $background);
            """;
        command.Parameters.AddWithValue("$session", run.SessionId.ToString());
        command.Parameters.AddWithValue("$run", run.RunId.ToString());
        command.Parameters.AddWithValue("$human", HumanCaller);
        command.Parameters.AddWithValue("$background", BackgroundResultCaller);
        return command.ExecuteScalar() is not null;
    }

    internal AgentSubmissionStatus? GetPackageSubmissionStatus(string caller, Guid requestId)
    {
        if (!IsSubmissionPackageId(caller)) throw new AgentSubmissionAccessException();
        using var connection = CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT i.SessionId, i.Mode, i.State, i.DeliveredRunId, run.RunRevision, run.Status,
                   session.SessionId IS NULL OR (i.State = 'Delivered' AND origin.TurnId IS NULL),
                   CASE WHEN i.Mode = 'Queue' AND run.Status = 'Completed' THEN (
                     SELECT substr(item.TextContent, 1, 8000) FROM AgentTurns turn JOIN AgentTurnItems item ON item.TurnId = turn.TurnId
                     WHERE turn.SessionId = i.SessionId AND turn.RunId = run.RunId AND turn.RunRevision = run.RunRevision
                       AND turn.Role = 'Assistant' AND turn.Kind = 'Message' AND turn.IsStreaming = 0 AND item.Kind = 'Text'
                     ORDER BY turn.TurnSequence DESC, item.SequenceNumber DESC LIMIT 1) END
            FROM AgentSessionInputs i
            LEFT JOIN AgentSessions session ON session.SessionId = i.SessionId
            LEFT JOIN AgentTurns origin ON origin.TurnId = i.TurnId AND origin.SessionId = i.SessionId
                AND origin.RunId = i.DeliveredRunId
            LEFT JOIN AgentRuns run ON run.RunId = i.DeliveredRunId AND run.SessionId = i.SessionId
                AND (i.Mode = 'Steer' OR run.UserTurnId = i.TurnId)
            WHERE i.Caller = $caller AND i.RequestId = $id;
            """;
        command.Parameters.AddWithValue("$caller", caller);
        command.Parameters.AddWithValue("$id", requestId.ToString());
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var mode = Enum.Parse<AgentSubmissionMode>(reader.GetString(1));
        var state = (reader.GetBoolean(6), reader.GetString(2), mode) switch
        {
            (true, _, _) => AgentSubmissionState.Retired,
            (_, "Pending", _) => AgentSubmissionState.Pending,
            (_, "Cancelled", _) => AgentSubmissionState.Cancelled,
            (_, "Delivered", AgentSubmissionMode.Steer) => AgentSubmissionState.Delivered,
            _ when reader.IsDBNull(5) => AgentSubmissionState.Retired,
            _ => Enum.Parse<AgentDurableRunStatus>(reader.GetString(5)) switch
            {
                AgentDurableRunStatus.Preparing or AgentDurableRunStatus.PreparingInline or AgentDurableRunStatus.Idle
                    or AgentDurableRunStatus.AwaitingParent or AgentDurableRunStatus.AnswerReady => AgentSubmissionState.Preparing,
                AgentDurableRunStatus.WaitingForAnswer => AgentSubmissionState.WaitingForApproval,
                AgentDurableRunStatus.Stopped => AgentSubmissionState.Cancelled,
                var status => Enum.Parse<AgentSubmissionState>(status.ToString()),
            },
        };
        return new(requestId, Guid.Parse(reader.GetString(0)), mode, state,
            reader.IsDBNull(3) ? null : Guid.Parse(reader.GetString(3)), reader.IsDBNull(4) ? null : reader.GetInt64(4),
            state == AgentSubmissionState.Completed && !reader.IsDBNull(7) ? reader.GetString(7) : null);
    }

    internal bool CancelPendingPackageInput(string caller, Guid requestId)
    {
        if (!IsSubmissionPackageId(caller)) throw new AgentSubmissionAccessException();
        using var connection = CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        EnsureRuntimeGenerationCurrent(connection, transaction);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE AgentSessionInputs SET State = 'Cancelled', Body = NULL
            WHERE Caller = $caller AND RequestId = $id AND State = 'Pending';
            """;
        command.Parameters.AddWithValue("$caller", caller);
        command.Parameters.AddWithValue("$id", requestId.ToString());
        var cancelled = command.ExecuteNonQuery() == 1;
        transaction.Commit();
        return cancelled;
    }
}

internal sealed class AgentSubmissionAccessException()
    : InvalidOperationException("This package does not have access to submit that input.");
