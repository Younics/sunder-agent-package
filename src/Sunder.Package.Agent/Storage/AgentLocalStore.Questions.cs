using Microsoft.Data.Sqlite;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Services;

namespace Sunder.Package.Agent.Storage;

public sealed partial class AgentLocalStore
{
    // A question is the original, read-only, prepared tool execution. Its call
    // already stores the prompt and options; there is no second request to orphan.
    internal AgentRunCheckpointRecord? WaitForQuestion(AgentDurableRunKey key, long expectedEpoch, Guid questionId)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        EnsureRuntimeGenerationCurrent(connection, transaction);
        var open = ListOpenToolExecutions(connection, transaction, key);
        if (open is not [{ Status: AgentToolExecutionStatus.Prepared, IsReadOnly: true,
            OwnerPackageId: AgentQuestionToolSource.Owner, ToolId: AgentQuestionToolSource.ToolId } execution]
            || execution.ExecutionId != questionId
            || !AgentQuestionToolSource.TryReadQuestion(GetToolArgumentsJson(connection, transaction, questionId), out _, out _)) return null;

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE AgentRuns SET Epoch = Epoch + 1, Status = 'WaitingForAnswer',
                ContinuationToken = $question, UpdatedAtUtc = $now
            WHERE RunId = $runId AND SessionId = $sessionId AND RunRevision = $runRevision
                AND Epoch = $epoch AND Status = 'Running' AND FinishedAtUtc IS NULL
                AND UserTurnId IS NOT NULL AND ExecutionStartedAtUtc IS NOT NULL
                AND SuspensionKind IS NULL AND ContinuationToken IS NULL
                AND NOT EXISTS (SELECT 1 FROM AgentRuns newer WHERE newer.SessionId = $sessionId AND newer.RunRevision > $runRevision);
            """;
        var now = DateTimeOffset.UtcNow;
        AddRunKeyParameters(command, key);
        command.Parameters.AddWithValue("$question", questionId.ToString());
        command.Parameters.AddWithValue("$epoch", expectedEpoch);
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        if (command.ExecuteNonQuery() != 1) return null;
        var checkpoint = new AgentRunCheckpointRecord(Guid.NewGuid(), key.SessionId, key.RunRevision,
            AgentRunStatus.Running, AgentQuestionToolSource.WaitingSummary, now);
        InsertCheckpoint(connection, transaction, checkpoint);
        TouchSessionForCheckpoint(connection, transaction, checkpoint);
        transaction.Commit();
        return checkpoint;
    }

    internal AgentPendingQuestion? GetPendingQuestion(Guid sessionId)
    {
        using var connection = CreateConnection();
        connection.Open();
        return GetPendingQuestion(connection, null, sessionId);
    }

    private static AgentPendingQuestion? GetPendingQuestion(SqliteConnection connection, SqliteTransaction? transaction, Guid sessionId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            {SessionTreeSql}
            SELECT e.ExecutionId, e.SessionId, e.RunId, e.RunRevision, item.ArgumentsJson
            FROM AgentRuns run
            JOIN AgentToolExecutions e ON e.ExecutionId = run.ContinuationToken AND e.RunId = run.RunId
                AND e.SessionId = run.SessionId AND e.RunRevision = run.RunRevision
            JOIN AgentTurnItems item ON item.ToolExecutionId = e.ExecutionId AND item.Kind = 'ToolCall'
            WHERE run.SessionId IN (SELECT SessionId FROM SessionTree)
                AND run.Status = 'WaitingForAnswer' AND run.FinishedAtUtc IS NULL
                AND e.Status = 'Prepared' AND e.OwnerPackageId = $owner AND e.ToolId = 'question'
            ORDER BY run.UpdatedAtUtc, e.ExecutionId LIMIT 1;
            """;
        command.Parameters.AddWithValue("$sessionId", sessionId.ToString());
        command.Parameters.AddWithValue("$includeParents", false);
        command.Parameters.AddWithValue("$owner", AgentQuestionToolSource.Owner);
        using var reader = command.ExecuteReader();
        if (!reader.Read() || !AgentQuestionToolSource.TryReadQuestion(reader.GetString(4), out var prompt, out var options)) return null;
        return new(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), Guid.Parse(reader.GetString(2)),
            reader.GetInt64(3), prompt, options);
    }

    internal (Guid RunId, AgentTurnRecord? NewResult) AnswerQuestion(Guid sessionId, long revision, Guid questionId, string answer)
    {
        if (revision < 1 || questionId == Guid.Empty || string.IsNullOrWhiteSpace(answer) || answer.Length > AgentQuestionToolSource.MaximumAnswerLength)
            throw new AgentOwnerOperationException("Choose a current question and enter an answer of up to 8192 characters.");
        using var connection = CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        EnsureRuntimeGenerationCurrent(connection, transaction);
        var execution = GetToolExecution(connection, transaction, questionId);
        if (execution is not { ToolId: AgentQuestionToolSource.ToolId, OwnerPackageId: AgentQuestionToolSource.Owner, IsReadOnly: true }
            || execution.SessionId != sessionId || execution.RunRevision != revision)
            throw new AgentOwnerOperationException("This question is not available for the displayed run.");
        var key = new AgentDurableRunKey(execution.RunId, sessionId, revision);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$question", questionId.ToString());
        if (execution is { Status: AgentToolExecutionStatus.Completed, OutcomeCode: AgentQuestionToolSource.AnsweredCode })
        {
            command.CommandText = "SELECT TextContent FROM AgentTurnItems WHERE ToolExecutionId = $question AND Kind = 'ToolResult';";
            if (!string.Equals(command.ExecuteScalar() as string, answer, StringComparison.Ordinal))
                throw new AgentOwnerOperationException("This question already has a different answer.");
            return (key.RunId, null);
        }

        var now = DateTimeOffset.UtcNow;
        command.CommandText = """
            UPDATE AgentRuns SET Epoch = Epoch + 1, Status = 'AnswerReady', UpdatedAtUtc = $now, ContinuationToken = NULL
            WHERE SessionId = $sessionId AND RunId = $runId AND RunRevision = $runRevision AND FinishedAtUtc IS NULL
                AND Status = 'WaitingForAnswer' AND ContinuationToken = $question
                AND NOT EXISTS (SELECT 1 FROM AgentRuns newer WHERE newer.SessionId = $sessionId AND newer.RunRevision > $runRevision);
            """;
        AddRunKeyParameters(command, key);
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        if (execution.Status != AgentToolExecutionStatus.Prepared || command.ExecuteNonQuery() != 1)
            throw new AgentOwnerOperationException("The run is no longer waiting for this answer.");
        var result = TryCompleteToolExecution(connection, transaction, key, questionId, AgentToolExecutionStatus.Completed,
            new(AgentQuestionToolSource.ToolId, "User answered the question.", Content: answer),
            AgentQuestionToolSource.AnsweredCode, allowPreparedReadOnlyCompletion: true, now)
            ?? throw new AgentOwnerOperationException("The question is no longer pending.");
        var checkpoint = new AgentRunCheckpointRecord(Guid.NewGuid(), sessionId, revision, AgentRunStatus.Running,
            "Answer received. Resuming the run.", now);
        InsertCheckpoint(connection, transaction, checkpoint);
        TouchSessionForCheckpoint(connection, transaction, checkpoint);
        transaction.Commit();
        return (key.RunId, result.ToolResultTurn);
    }
}
