using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;

namespace Sunder.Package.Agent.Storage;

public sealed partial class AgentLocalStore
{
    private static readonly string RecordUsageSql = ReadMigration("record-usage.sql");

    internal AgentRunBudgetState? ChargeRunBudget(
        AgentDurableRunKey key,
        long expectedEpoch,
        AgentRunBudgetCharge charge)
    {
        if (charge.ProviderCycles < 0
            || charge.ToolCalls < 0
            || charge.SubmittedContextTokens < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(charge));
        }

        using var connection = CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        EnsureRuntimeGenerationCurrent(connection, transaction);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = RecordUsageSql;
        command.Parameters.AddWithValue("$providerCycles", charge.ProviderCycles);
        command.Parameters.AddWithValue("$toolCalls", charge.ToolCalls);
        command.Parameters.AddWithValue("$submittedContextTokens", charge.SubmittedContextTokens);
        command.Parameters.AddWithValue("$updatedAtUtc", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$runId", key.RunId.ToString());
        command.Parameters.AddWithValue("$sessionId", key.SessionId.ToString());
        command.Parameters.AddWithValue("$runRevision", key.RunRevision);
        command.Parameters.AddWithValue("$expectedEpoch", expectedEpoch);
        if (command.ExecuteNonQuery() != 1)
        {
            transaction.Rollback();
            return null;
        }

        var run = GetRun(connection, transaction, key.RunId)
            ?? throw new InvalidOperationException("The charged durable run could not be reloaded.");
        transaction.Commit();
        return run.BudgetState;
    }
}
