using Microsoft.Data.Sqlite;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Shared.Presentation;
using System.Text.Json;

namespace Sunder.Package.Agent.Storage;

public sealed partial class AgentLocalStore
{
    internal bool HasToolCall(AgentToolNotice notice)
    {
        using var connection = CreateConnection();
        connection.Open();
        return ReadToolCallState(connection, null, notice) is not null;
    }

    internal (bool Pending, AgentTurnRecord? Turn) ObserveCommand(AgentToolNotice notice, ShellObservation observation)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        EnsureRuntimeGenerationCurrent(connection, transaction);

        // A fast exit can race the foreground receipt. Only a surviving receipt
        // for this command can make its completion visible in the transcript.
        var receipt = ReadToolCallState(connection, transaction, notice);
        if (receipt is null or DBNull) return (receipt is DBNull, null);
        using var read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = """
            SELECT TurnId, ToolExecutionId, PresentationPayloadJson, ArgumentsJson
            FROM AgentTurnItems WHERE ItemId = $item;
            """;
        read.Parameters.AddWithValue("$item", receipt);
        Guid turnId, executionId;
        string? hint;
        using (var reader = read.ExecuteReader())
        {
            if (!reader.Read()) return (false, null);
            turnId = Guid.Parse(reader.GetString(0));
            executionId = Guid.Parse(reader.GetString(1));
            if (!reader.IsDBNull(2))
            {
                if (!ShellObservation.IsObservation(reader.GetString(2))) return (false, null);
                var previous = JsonSerializer.Deserialize<ShellObservation>(reader.GetString(2));
                if (previous is not { Active: true } || previous == observation
                    || previous.State == "Running" && observation.State == "Queued") return (false, null);
            }
            hint = FileToolHeaderHint.FromArguments("shell", reader.IsDBNull(3) ? null : reader.GetString(3));
        }
        // Keep dispatch status and the provider-facing result immutable. Change
        // the bounded header, lazy detail and group counters together.
        using var write = connection.CreateCommand();
        write.Transaction = transaction;
        write.CommandText = """
            UPDATE AgentTurnItems SET PresentationPayloadJson = $payload WHERE ItemId = $item;
            UPDATE AgentToolExecutions SET HeaderHint = $hint, HeaderRevision = HeaderRevision + 1,
                DetailRevision = DetailRevision + 1 WHERE ExecutionId = $execution;
            UPDATE AgentTurns SET ContentRevision = ContentRevision + 1, UpdatedAtUtc = $now WHERE TurnId = $turn;
            """;
        write.Parameters.AddWithValue("$item", receipt);
        write.Parameters.AddWithValue("$execution", executionId.ToString());
        write.Parameters.AddWithValue("$turn", turnId.ToString());
        write.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        write.Parameters.AddWithValue("$hint", observation.Header(hint));
        write.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(observation));
        write.ExecuteNonQuery();
        UpdateInvocationIndexState(connection, transaction, executionId, observation.IndexState);
        var turn = GetTranscriptHeader(connection, turnId, transaction);
        transaction.Commit();
        return (false, turn);
    }

    // No row = removed, SQL NULL = pending, item id = surviving receipt.
    private static object? ReadToolCallState(SqliteConnection connection, SqliteTransaction? transaction,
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
        return query.ExecuteScalar();
    }
}
