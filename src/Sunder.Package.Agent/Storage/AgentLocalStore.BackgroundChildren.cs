using System.Text.Json;
using Microsoft.Data.Sqlite;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;

namespace Sunder.Package.Agent.Storage;

public sealed partial class AgentLocalStore
{
    // An internal inbox sender, deliberately outside the package-ID namespace.
    // RequestId binds the notification to one child run, even after session reuse.
    internal const string BackgroundResultCaller = ":background-child";
    private const string ReadyInputPredicate = """
        (i.Caller != $background OR NOT EXISTS (
            SELECT 1 FROM AgentRuns child WHERE child.RunId = i.RequestId AND child.FinishedAtUtc IS NULL))
        """;

    private static bool HasBackgroundOptIn(SqliteConnection connection, SqliteTransaction transaction, AgentToolExecutionRecord execution)
        => execution is { OwnerPackageId: AgentDelegationProtocol.SubagentsPackage, ToolId: "delegate_tasks", IsReadOnly: true }
            && AgentToolArgumentObject.TryParse(GetToolArgumentsJson(connection, transaction, execution.ExecutionId), out var arguments, out _)
            && arguments!.TryGetProperty("background", out var flag) && flag.ValueKind == JsonValueKind.True;

    private static void ActivateBackgroundChildren(SqliteConnection connection, SqliteTransaction transaction, AgentToolExecutionRecord execution)
    {
        var parent = GetRun(connection, transaction, execution.RunId);
        var count = ExpectedChildCount(connection, transaction, execution);
        if (parent is not { WorkspaceId: { } workspace } || execution.Status != AgentToolExecutionStatus.Started
            || count is < 1 or > AgentDelegationProtocol.MaxBatchSize || !HasBackgroundOptIn(connection, transaction, execution))
            throw new InvalidOperationException("No current read-only background delegation owns these receipts.");

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$parent", execution.SessionId.ToString());
        command.Parameters.AddWithValue("$caller", BackgroundResultCaller);
        command.Parameters.AddWithValue("$count", count);
        command.CommandText = """
            SELECT COUNT(*) + $count <= $capacity AND COUNT(CASE WHEN Caller = $caller THEN 1 END) + $count <= 3
            FROM AgentSessionInputs WHERE SessionId = $parent AND State = 'Pending';
            """;
        command.Parameters.AddWithValue("$capacity", MaxPendingInputs);
        if ((long)command.ExecuteScalar()! == 0)
            throw new InvalidOperationException("This session has no room for the background results.");

        // Reserve delivery and activate every child in the transaction that pairs
        // the parent call with its acknowledgement. None can dispatch on a partial batch.
        for (var slot = 0; slot < count; slot++)
        {
            var child = GetRunByUserTurnId(connection, transaction, ChildAdmissionTurnId(execution.ExecutionId, slot));
            if (child is not { Status: AgentDurableRunStatus.AwaitingParent } || child.WorkspaceId != workspace)
                throw new InvalidOperationException("A background child receipt is missing or no longer current.");
            var session = GetDelegatedSession(connection, transaction, execution, child);
            if (session is not { AgentKind: AgentDelegationProtocol.BackgroundChild })
                throw new InvalidOperationException("A background child does not belong to this delegation.");

            using var reserve = connection.CreateCommand();
            reserve.Transaction = transaction;
            reserve.CommandText = """
                INSERT INTO AgentSessionInputs (Caller, RequestId, TurnId, SessionId, ProfileId, WorkspaceId,
                    ExpectedRunRevision, Mode, Fingerprint, Body, State)
                VALUES ($caller, $child, $turn, $parent, $profile, $workspace, $revision, 'Queue', $fingerprint, $title, 'Pending');
                """;
            reserve.Parameters.AddWithValue("$caller", BackgroundResultCaller);
            reserve.Parameters.AddWithValue("$child", child.Key.RunId.ToString());
            reserve.Parameters.AddWithValue("$turn", Guid.NewGuid().ToString());
            reserve.Parameters.AddWithValue("$parent", execution.SessionId.ToString());
            reserve.Parameters.AddWithValue("$profile", parent.ProfileId);
            reserve.Parameters.AddWithValue("$workspace", workspace);
            reserve.Parameters.AddWithValue("$revision", execution.RunRevision);
            reserve.Parameters.AddWithValue("$fingerprint", execution.InvocationFingerprint);
            reserve.Parameters.AddWithValue("$title", Bound(session.Title, 160) ?? "Background task");
            reserve.ExecuteNonQuery();
            ActivateStagedChild(connection, transaction, child);
        }
    }

    // The child can be reused before its result is delivered. Check the original
    // admission against the reserved parent revision, not the latest call on the session.
    private static bool OwnsBackgroundResult(SqliteConnection connection, SqliteTransaction transaction,
        Guid turnId, AgentDurableRunRecord child)
    {
        if (child.UserTurnId is not { } receipt || child.WorkspaceId is null) return false;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT e.ExecutionId FROM AgentSessionInputs i
            JOIN AgentSessions parent ON parent.SessionId = i.SessionId AND parent.WorkspaceId = i.WorkspaceId
            JOIN AgentSessions child ON child.ParentSessionId = parent.SessionId AND child.WorkspaceId = i.WorkspaceId
            JOIN AgentRuns r ON r.SessionId = i.SessionId AND r.RunRevision = i.ExpectedRunRevision
                AND r.WorkspaceId = i.WorkspaceId AND r.ProfileId = i.ProfileId
            JOIN AgentToolExecutions e ON e.SessionId = r.SessionId AND e.RunId = r.RunId AND e.RunRevision = r.RunRevision
            WHERE i.TurnId = $turn AND i.WorkspaceId = $workspace AND child.SessionId = $child
                AND e.InvocationFingerprint = i.Fingerprint AND e.OwnerPackageId = $owner
                AND e.ToolId = 'delegate_tasks' AND e.IsReadOnly = 1 AND e.Status = 'Completed';
            """;
        command.Parameters.AddWithValue("$turn", turnId.ToString());
        command.Parameters.AddWithValue("$workspace", child.WorkspaceId);
        command.Parameters.AddWithValue("$child", child.Key.SessionId.ToString());
        command.Parameters.AddWithValue("$owner", AgentDelegationProtocol.SubagentsPackage);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var execution = Guid.Parse(reader.GetString(0));
            for (var slot = 0; slot < AgentDelegationProtocol.MaxBatchSize; slot++)
                if (ChildAdmissionTurnId(execution, slot) == receipt) return true;
        }
        return false;
    }

    private static string? RenderInput(SqliteConnection connection, SqliteTransaction transaction,
        StoredSessionInput input, AgentDurableRunRecord? recipient = null)
    {
        if (!input.HasValidIdentity || input.Body is not { } body) return null;
        if (input.Caller == HumanCaller) return body;
        var requestId = input.Receipt.RequestId;
        if (input.Caller == ChildSteerCaller)
            return recipient is not null && GetToolExecution(connection, transaction, requestId) is { } execution
                && OwnsChildSteer(connection, transaction, execution, input, recipient)
                ? $"Follow-up from the parent task:\n\n{body}" : null;
        if (input.Caller != BackgroundResultCaller)
            return IsSubmissionPackageId(input.Caller) ? $"Request from package {input.Caller}:\n\n{body}" : null;

        var child = GetRun(connection, transaction, requestId);
        if (child is not { FinishedAtUtc: not null } || !OwnsBackgroundResult(connection, transaction, input.TurnId, child))
            return null;
        var response = child.Status == AgentDurableRunStatus.Completed
            ? ReadChildResponse(connection, transaction, child.Key.SessionId, child.Key.RunRevision)
            : null;
        var heading = $"Background task “{body}”: {child.Status} (child {child.Key.SessionId:D}, revision {child.Key.RunRevision}).";
        return response is null ? heading : $"{heading}\n\nSubagent output:\n{response}";
    }
}
