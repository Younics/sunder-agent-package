using Microsoft.Data.Sqlite;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;

namespace Sunder.Package.Agent.Storage;

public sealed partial class AgentLocalStore
{
    internal bool HasToolCall(AgentToolNotice notice)
    {
        using var connection = CreateConnection();
        connection.Open();
        return ReadToolCallState(connection, null, notice) != ToolCallState.Removed;
    }

    internal (bool Pending, AgentTurnRecord? Turn) AppendToolNotice(AgentToolNotice notice, string text)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        EnsureRuntimeGenerationCurrent(connection, transaction);

        // A fast exit can race the foreground receipt. Only a surviving receipt
        // for this command can make its completion visible in the transcript.
        var state = ReadToolCallState(connection, transaction, notice);
        if (state != ToolCallState.Returned) return (state == ToolCallState.Pending, null);
        if (GetTranscriptHeader(connection, notice.Id, transaction) is not null) return (false, null);

        var now = DateTimeOffset.UtcNow;
        var turn = CreateTextTurn(notice.Id, notice.Run.SessionId, AgentMessageRole.System,
            AgentTurnKind.Message, text, now, now);
        turn = InsertTurn(connection, transaction, turn with
        {
            Items = [turn.Items[0] with { PresentationPayloadJson = AgentToolNotice.Presentation }],
        }, runKey: notice.Run);
        TouchSession(connection, turn.SessionId, null, null, transaction);
        transaction.Commit();
        return (false, turn);
    }

    private enum ToolCallState { Removed, Pending, Returned }

    private static ToolCallState ReadToolCallState(SqliteConnection connection, SqliteTransaction? transaction,
        AgentToolNotice notice)
    {
        using var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = """
            SELECT e.ResultItemId FROM AgentToolExecutions e
            JOIN AgentRuns r ON r.RunId = e.RunId AND r.SessionId = e.SessionId AND r.RunRevision = e.RunRevision
            JOIN AgentTurnItems call ON call.ItemId = e.CallItemId AND call.ToolExecutionId = e.ExecutionId
                                     AND call.Kind = 'ToolCall'
            LEFT JOIN AgentTurnItems receipt ON receipt.ItemId = e.ResultItemId AND receipt.ToolExecutionId = e.ExecutionId
                                             AND receipt.Kind = 'ToolResult'
            WHERE e.SessionId = $session AND e.RunId = $run AND e.RunRevision = $revision
              AND e.CallId = $call AND e.ToolId = $tool AND e.OwnerPackageId = $owner
              AND e.ExecutionTargetOwnerPackageId = $target
              AND ((e.ResultItemId IS NULL AND r.FinishedAtUtc IS NULL AND e.Status = 'Started')
                   OR json_extract(CASE WHEN json_valid(receipt.StructuredPayloadJson)
                                        THEN receipt.StructuredPayloadJson END, '$.commandId') = $command);
            """;
        query.Parameters.AddWithValue("$command", notice.Id.ToString());
        query.Parameters.AddWithValue("$session", notice.Run.SessionId.ToString());
        query.Parameters.AddWithValue("$run", notice.Run.RunId.ToString());
        query.Parameters.AddWithValue("$revision", notice.Run.RunRevision);
        query.Parameters.AddWithValue("$call", notice.CallId);
        query.Parameters.AddWithValue("$tool", notice.ToolId);
        query.Parameters.AddWithValue("$owner", notice.OwnerPackageId);
        query.Parameters.AddWithValue("$target", notice.ExecutionTargetOwnerPackageId);
        return query.ExecuteScalar() switch
        {
            null => ToolCallState.Removed,
            DBNull => ToolCallState.Pending,
            _ => ToolCallState.Returned,
        };
    }
}
