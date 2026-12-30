using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Services;

namespace Sunder.Package.Agent.Storage;

public sealed partial class AgentLocalStore
{
    internal (IReadOnlyList<AgentRecordedChildLink> Children, string Description) ReadRecordedDelegation(
        Guid executionId, bool interruptionsOnly = false)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var receipts = Enumerable.Range(0, AgentDelegationProtocol.MaxBatchSize)
            .Select(slot => ChildAdmissionTurnId(executionId, slot)).ToArray();
        var receiptParameters = AddTurnIdParameters(command, receipts, "receipt");
        // Receipts identify a revision even after its session was reused. For
        // legacy calls require a persisted session link or result and a unique
        // revision within the call's dispatch window.
        command.CommandText = $"""
            WITH receipts AS (SELECT RunId FROM AgentRuns WHERE UserTurnId IN ({string.Join(", ", receiptParameters)})),
            result AS (
                SELECT i.BackendId, CASE WHEN json_valid(i.StructuredPayloadJson) THEN i.StructuredPayloadJson END AS payload
                FROM AgentToolExecutions e JOIN AgentTurnItems i ON i.ItemId = e.ResultItemId
                WHERE e.ExecutionId = $execution AND e.OwnerPackageId = $owner
            ), resultSessions AS (
                SELECT lower(replace(BackendId, '-', '')) FROM result
                UNION SELECT lower(replace(json_extract(payload, '$.childSessionId'), '-', '')) FROM result
                UNION SELECT lower(replace(json_extract(CASE WHEN t.type = 'object' THEN t.value END, '$.childSessionId'), '-', ''))
                      FROM result, json_each(result.payload, '$.tasks') t
            )
            SELECT child.SessionId, child.RunRevision, substr(session.Title, 1, 160), child.Status,
                   (SELECT substr(checkpoint.Summary, 1, 240) FROM AgentRunCheckpoints checkpoint
                    WHERE checkpoint.SessionId = child.SessionId AND checkpoint.RunRevision = child.RunRevision
                    ORDER BY checkpoint.CreatedAtUtc DESC, checkpoint.rowid DESC LIMIT 1),
                   parent.Status IN ('Interrupted', 'Failed'), anchor.TurnId, anchorItem.ItemId, anchor.CreatedAtUtc,
                   tool.Status IN ('Ambiguous', 'Failed')
            FROM AgentToolExecutions tool
            JOIN AgentRuns parent ON parent.RunId = tool.RunId AND parent.SessionId = tool.SessionId AND parent.RunRevision = tool.RunRevision
            JOIN AgentSessions owner ON owner.SessionId = tool.SessionId AND (parent.WorkspaceId IS NULL OR parent.WorkspaceId = owner.WorkspaceId)
            JOIN AgentSessions session ON session.ParentSessionId = owner.SessionId AND session.WorkspaceId = owner.WorkspaceId
                AND session.SessionId <> owner.SessionId
            JOIN AgentRuns child ON child.SessionId = session.SessionId AND (child.WorkspaceId IS NULL OR child.WorkspaceId = session.WorkspaceId)
            LEFT JOIN AgentTurns anchor ON anchor.TurnId = child.UserTurnId AND anchor.SessionId = child.SessionId
                AND anchor.RunRevision = child.RunRevision
            LEFT JOIN AgentTurnItems anchorItem ON anchorItem.TurnId = anchor.TurnId AND anchorItem.SequenceNumber = 0
                AND anchorItem.Kind = 'Text'
            WHERE tool.ExecutionId = $execution AND tool.OwnerPackageId = $owner AND tool.ToolId IN ('task', 'delegate_tasks')
              AND ($interruptionsOnly = 0 OR parent.Status IN ('Interrupted', 'Failed') OR tool.Status IN ('Ambiguous', 'Failed'))
              AND (child.RunId IN (SELECT RunId FROM receipts) OR
                  (NOT EXISTS (SELECT 1 FROM receipts)
                   AND ((session.ParentRunId = tool.RunId AND session.ParentRunRevision = tool.RunRevision AND session.ParentToolCallId = tool.CallId)
                        OR replace(child.SessionId, '-', '') IN (SELECT * FROM resultSessions))
                   AND child.StartedAtUtc >= tool.StartedAtUtc AND (tool.FinishedAtUtc IS NULL OR child.StartedAtUtc <= tool.FinishedAtUtc)
                   AND NOT EXISTS (SELECT 1 FROM AgentRuns other WHERE other.SessionId = child.SessionId AND other.RunId <> child.RunId
                       AND other.StartedAtUtc >= tool.StartedAtUtc AND (tool.FinishedAtUtc IS NULL OR other.StartedAtUtc <= tool.FinishedAtUtc))))
            ORDER BY child.StartedAtUtc, child.RunId LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$execution", executionId.ToString());
        command.Parameters.AddWithValue("$owner", AgentDelegationProtocol.SubagentsPackage);
        command.Parameters.AddWithValue("$interruptionsOnly", interruptionsOnly);
        command.Parameters.AddWithValue("$limit", AgentDelegationProtocol.MaxBatchSize);
        var children = new List<AgentRecordedChildLink>();
        var interrupted = false;
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                interrupted |= reader.GetBoolean(5) || reader.GetBoolean(9);
                children.Add(new(Guid.Parse(reader.GetString(0)), reader.GetInt64(1), reader.GetString(2),
                    AgentDurableRunRecord.ToPublicStatus(Enum.Parse<AgentDurableRunStatus>(reader.GetString(3))),
                    reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetBoolean(5),
                    reader.IsDBNull(6) ? null : Guid.Parse(reader.GetString(6)),
                    reader.IsDBNull(7) ? null : Guid.Parse(reader.GetString(7)),
                    reader.IsDBNull(8) ? null : DateTimeOffset.Parse(reader.GetString(8))));
            }
        }
        if (!interrupted) return (children, string.Empty);

        // Read excerpts from the same snapshot that established ownership,
        // even if the session is concurrently reused or removed.
        var text = new System.Text.StringBuilder();
        foreach (var child in children)
        {
            text.Append($"\nChild transcript {child.SessionId:D} ({child.Title}), revision {child.RunRevision}: ")
                .Append(child.Status).Append(". ").Append(child.Summary)
                .Append(DescribeRecordedChildWork(connection, transaction, child.SessionId, child.RunRevision));
            if (child.Status == AgentRunStatus.Completed
                && ReadChildResponse(connection, transaction, child.SessionId, child.RunRevision) is { } response)
                text.Append("\nChild response: ").Append(response);
        }
        return (children, text.ToString());
    }

    private static string? ReadChildResponse(SqliteConnection connection, SqliteTransaction transaction, Guid sessionId, long revision)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT substr(i.TextContent, 1, 8000) FROM AgentTurns t JOIN AgentTurnItems i ON i.TurnId = t.TurnId
            WHERE t.SessionId = $session AND t.RunRevision = $revision AND t.Role = 'Assistant' AND t.Kind = 'Message'
              AND t.IsStreaming = 0 AND i.Kind = 'Text' AND length(trim(i.TextContent)) > 0
            ORDER BY t.TurnSequence DESC, i.SequenceNumber DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$session", sessionId.ToString());
        command.Parameters.AddWithValue("$revision", revision);
        return command.ExecuteScalar() as string;
    }

    private static string DescribeRecordedChildWork(SqliteConnection connection, SqliteTransaction transaction,
        Guid sessionId, long revision)
    {
        // Read bounded result excerpts, never whole tool arguments, attachment bytes
        // or prior revisions. Prefer confirmed edits and failures over routine reads.
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT tool.ToolId, tool.Status, substr(tool.OutcomeSummary, 1, 240),
                   CASE WHEN tool.Status IN ('Completed', 'Failed') THEN substr(item.TextContent, 1, 480) END
            FROM AgentToolExecutions tool LEFT JOIN AgentTurnItems item ON item.ItemId = tool.ResultItemId
                AND item.ToolExecutionId = tool.ExecutionId AND EXISTS (
                    SELECT 1 FROM AgentTurns t WHERE t.TurnId = item.TurnId AND t.SessionId = tool.SessionId
                        AND t.RunId = tool.RunId AND t.RunRevision = tool.RunRevision)
            WHERE tool.SessionId = $session AND tool.RunRevision = $revision
            ORDER BY CASE
                WHEN tool.Status = 'Ambiguous' THEN 0
                WHEN tool.Status = 'Failed' AND (tool.IsReadOnly = 0 OR tool.ToolId = 'shell') THEN 1
                WHEN tool.Status = 'Completed' AND tool.IsReadOnly = 0 AND tool.OwnerPackageId = 'younics.ai.agent.tools.files' THEN 2
                WHEN tool.Status = 'Failed' OR tool.IsReadOnly = 0 THEN 3
                ELSE 4 END, tool.PreparedAtUtc DESC
            LIMIT 6;
            """;
        command.Parameters.AddWithValue("$session", sessionId.ToString());
        command.Parameters.AddWithValue("$revision", revision);
        using var reader = command.ExecuteReader();
        var lines = new List<string>();
        while (reader.Read())
        {
            var summary = reader.IsDBNull(2) ? null : reader.GetString(2);
            var output = reader.IsDBNull(3) ? null : reader.GetString(3).Trim();
            lines.Add($"- {reader.GetString(0)}: {reader.GetString(1)}. {summary}"
                + (string.IsNullOrEmpty(output) || output == summary ? "" : $"\n  {output}"));
        }
        return lines.Count == 0 ? string.Empty : "\nRecorded child tool results:\n" + string.Join("\n", lines);
    }

    internal IReadOnlyList<AgentDurableRunRecord> ListParentsWithFinishedChildren()
        => WithRecoveryConnection<IReadOnlyList<AgentDurableRunRecord>>(ListParentsWithFinishedChildren);

    private static IReadOnlyList<AgentDurableRunRecord> ListParentsWithFinishedChildren(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {DurableRunColumns} FROM AgentRuns AS parent
            WHERE parent.FinishedAtUtc IS NULL AND parent.Status = 'WaitingForChildren' AND EXISTS (
                SELECT 1 FROM json_each(parent.SuspensionDataJson, '$.outstandingTasks') task
                LEFT JOIN AgentRuns child ON child.SessionId = json_extract(task.value, '$.childSessionId')
                    AND child.RunRevision = json_extract(task.value, '$.childRunRevision')
                WHERE json_extract(task.value, '$.childRunRevision') IS NOT NULL
                    AND (child.RunId IS NULL OR child.FinishedAtUtc IS NOT NULL))
            ORDER BY parent.UpdatedAtUtc LIMIT 64;
            """;
        using var reader = command.ExecuteReader();
        var parents = new List<AgentDurableRunRecord>();
        while (reader.Read()) parents.Add(ReadRun(reader));
        return parents;
    }

    // A staged child becomes dispatchable only when the parent commits its join
    // or acknowledges a complete background batch.
    internal (AgentSessionRecord Session, AgentUserTurnAdmissionResult Admission) StageChildAdmission(
        AgentChildRunRequest request, int slot, bool background = false)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        EnsureRuntimeGenerationCurrent(connection, transaction);
        var parent = GetRun(connection, transaction, request.ParentRunId);
        var execution = GetToolExecutionByCallId(connection, transaction, request.ParentRunId,
            request.ParentRunRevision, request.ParentToolCallId);
        if (parent?.Key != new AgentDurableRunKey(request.ParentRunId, request.ParentSessionId, request.ParentRunRevision)
            || parent.Status != AgentDurableRunStatus.Running
            || parent.WorkspaceId is not null && !string.Equals(parent.WorkspaceId, request.WorkspaceId, StringComparison.OrdinalIgnoreCase)
            || HasNewerRun(connection, transaction, request.ParentSessionId, request.ParentRunRevision)
            || execution is not { Status: AgentToolExecutionStatus.Started, OwnerPackageId: AgentDelegationProtocol.SubagentsPackage }
            || slot < 0 || slot >= ExpectedChildCount(connection, transaction, execution))
            throw new AgentUserTurnAdmissionException("The delegating tool is no longer active.");

        if (background != HasBackgroundOptIn(connection, transaction, execution))
            throw new AgentUserTurnAdmissionException("The child admission mode does not match the recorded delegation.");
        var agentKind = background ? AgentDelegationProtocol.BackgroundChild : "subagent";
        var turnId = ChildAdmissionTurnId(execution.ExecutionId, slot);
        var previous = GetRunByUserTurnId(connection, transaction, turnId);
        var taskId = string.IsNullOrWhiteSpace(request.TaskId) ? null : request.TaskId.Trim();
        var parentSession = GetSession(connection, transaction, request.ParentSessionId);
        if (parentSession?.WorkspaceId is not { } workspace || execution.SessionId != parentSession.SessionId
            || !string.Equals(workspace, request.WorkspaceId, StringComparison.OrdinalIgnoreCase))
            throw new AgentUserTurnAdmissionException("The delegating session is no longer available.");
        var child = previous is null ? FindReusableChild(connection, transaction, request, taskId)
            : previous.Status == AgentDurableRunStatus.AwaitingParent
                ? GetDelegatedSession(connection, transaction, execution, previous) : null;
        if (child is not null && (child.WorkspaceId != workspace || child.ParentSessionId != parentSession.SessionId))
            throw new AgentUserTurnAdmissionException("The child session does not belong to this delegation.");
        if (previous is null)
        {
            var profile = request.ChildProfile with { IsInternal = true };
            if (!EnabledForInput(transaction, profile.ProfileId, request.WorkspaceId))
                throw new AgentUserTurnAdmissionException("The workspace subagent changed before admission.");
            SaveProfile(connection, transaction, profile);
            if (child is null)
                child = CreateSession(connection, transaction,
                    string.IsNullOrWhiteSpace(request.Title) ? profile.DisplayName : request.Title.Trim(),
                    workspace, parentSession.SessionId, parentSession.RootSessionId, parent.Key.RunId,
                    parent.Key.RunRevision, request.ParentToolCallId, taskId, profile.ProfileId, profile.BehaviorLoopId, agentKind);
            else
            {
                child = child with { ParentRunId = parent.Key.RunId, ParentRunRevision = parent.Key.RunRevision,
                    ParentToolCallId = request.ParentToolCallId,
                    BehaviorLoopId = profile.BehaviorLoopId, AgentKind = agentKind, UpdatedAtUtc = DateTimeOffset.UtcNow };
                UpdateSession(connection, transaction, child);
            }
        }
        if (child is null || child.AgentKind != agentKind || !string.Equals(child.TaskId, taskId, StringComparison.OrdinalIgnoreCase))
            throw new AgentUserTurnConflictException(turnId);
        var fingerprint = AgentUserTurnRequestFingerprint.Compute(child.SessionId, request.ChildProfile.ProfileId,
            request.WorkspaceId, request.UserMessage, AgentRunAdmissionKind.Normal, null, []);
        var admission = AdmitUserTurn(connection, transaction, new(turnId, child.SessionId, request.ChildProfile.ProfileId,
            request.WorkspaceId, request.UserMessage, AgentRunAdmissionKind.Normal, null, fingerprint, [])
            { CallerPackageId = background ? AgentDelegationProtocol.SubagentsPackage : null }, [],
            AgentDurableRunStatus.AwaitingParent);
        transaction.Commit();
        return (child, admission);
    }

    private static AgentSessionRecord? FindReusableChild(SqliteConnection connection, SqliteTransaction transaction,
        AgentChildRunRequest request, string? taskId)
    {
        if (taskId is null) return null;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT SessionId FROM AgentSessions WHERE ParentSessionId = $parent AND TaskId = $task COLLATE NOCASE
              AND ProfileId = $profile COLLATE NOCASE ORDER BY UpdatedAtUtc DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$parent", request.ParentSessionId.ToString());
        command.Parameters.AddWithValue("$task", taskId);
        command.Parameters.AddWithValue("$profile", request.ChildProfile.ProfileId);
        if (command.ExecuteScalar() is not string id) return null;
        command.CommandText = "SELECT 1 FROM AgentRuns WHERE SessionId = $id AND FinishedAtUtc IS NULL LIMIT 1;";
        command.Parameters.AddWithValue("$id", id);
        if (command.ExecuteScalar() is not null) throw new AgentUserTurnAdmissionException("The selected child session is still running.");
        return GetSession(connection, transaction, Guid.Parse(id));
    }

    private static Guid ChildAdmissionTurnId(Guid executionId, int slot)
    {
        Span<byte> identity = stackalloc byte[17];
        executionId.TryWriteBytes(identity);
        identity[16] = checked((byte)slot);
        return new Guid(SHA256.HashData(identity).AsSpan(0, 16));
    }

    private static AgentSessionRecord? GetChildInWorkspace(SqliteConnection connection, SqliteTransaction transaction,
        AgentToolExecutionRecord execution, AgentDurableRunRecord child)
    {
        if (child.Key.SessionId == execution.SessionId
            || GetRun(connection, transaction, execution.RunId) is not { } parent
            || parent.Key.SessionId != execution.SessionId || parent.Key.RunRevision != execution.RunRevision) return null;
        var session = GetSession(connection, transaction, child.Key.SessionId);
        return session?.WorkspaceId is { } workspace && session.ParentSessionId == execution.SessionId
            && string.Equals(child.WorkspaceId, workspace, StringComparison.OrdinalIgnoreCase)
            && (parent.WorkspaceId is null || parent.WorkspaceId == workspace)
            && GetSession(connection, transaction, execution.SessionId)?.WorkspaceId == workspace
            ? session : null;
    }

    private static AgentSessionRecord? GetDelegatedSession(SqliteConnection connection, SqliteTransaction transaction,
        AgentToolExecutionRecord execution, AgentDurableRunRecord child)
    {
        var session = GetChildInWorkspace(connection, transaction, execution, child);
        return session?.ParentRunId == execution.RunId && session.ParentRunRevision == execution.RunRevision
            && session.ParentToolCallId == execution.CallId ? session : null;
    }

    // A saved join points to a specific slot and revision. The session's latest
    // call can change after that revision finishes, so use the admission receipt.
    private static (AgentDurableRunRecord Run, AgentSessionRecord Session)? FindJoinedChild(
        SqliteConnection connection, SqliteTransaction transaction, AgentDurableRunKey parent, AgentChildJoinTask task)
    {
        if (task.AdmissionSlot is not { } slot || slot is < 0 or >= AgentDelegationProtocol.MaxBatchSize
            || task.ChildRunRevision is not { } revision) return null;
        var execution = GetToolExecutionByCallId(connection, transaction, parent.RunId, parent.RunRevision, task.ToolCallId);
        if (execution is not { OwnerPackageId: AgentDelegationProtocol.SubagentsPackage, ToolId: "task" or "delegate_tasks" }
            || execution.SessionId != parent.SessionId) return null;
        var child = GetRunByUserTurnId(connection, transaction, ChildAdmissionTurnId(execution.ExecutionId, slot));
        if (child is null || child.Key.SessionId != task.ChildSessionId || child.Key.RunRevision != revision) return null;
        var session = child.FinishedAtUtc is null
            ? GetDelegatedSession(connection, transaction, execution, child)
            : GetChildInWorkspace(connection, transaction, execution, child);
        return session is null ? null : (child, session);
    }

    private static AgentChildJoinTaskResult? ReadChildJoinResult(SqliteConnection connection, SqliteTransaction transaction,
        AgentDurableRunRecord parent, AgentChildJoinTask task, (string Workspace, AgentRunCheckpointRecord Checkpoint)? approval)
    {
        var id = task.ChildSessionId;
        if (id == parent.Key.SessionId
            || GetSession(connection, transaction, parent.Key.SessionId)?.WorkspaceId is not { } workspace
            || parent.WorkspaceId is not null && parent.WorkspaceId != workspace) return null;
        AgentSessionRecord session;
        AgentRunCheckpointRecord checkpoint;
        var legacy = false;
        if (approval is { } callback)
        {
            // Inline approval joins have no durable slot. Only the current
            // delegation and its most recent persisted checkpoint can resume one.
            if (task.AdmissionSlot is not null || task.ChildRunRevision is not null
                || GetSession(connection, transaction, id) is not { } current
                || current.ParentSessionId != parent.Key.SessionId || current.ParentRunId != parent.Key.RunId
                || current.ParentRunRevision != parent.Key.RunRevision || current.ParentToolCallId != task.ToolCallId
                || current.WorkspaceId != workspace || callback.Workspace != workspace
                || GetLatestCheckpoint(connection, id, transaction) != callback.Checkpoint) return null;
            session = current;
            checkpoint = callback.Checkpoint;
            var run = GetLatestRun(connection, transaction, id);
            legacy = run is null;
            if (run is not null && (run.FinishedAtUtc is null || run.Key.RunRevision != checkpoint.RunRevision
                || run.PublicStatus != checkpoint.Status || run.WorkspaceId is not null && run.WorkspaceId != workspace)) return null;
        }
        else
        {
            var joined = FindJoinedChild(connection, transaction, parent.Key, task);
            if (joined is { } active && active.Run.FinishedAtUtc is null) return null;
            if (joined is not { } child
                || GetRunCheckpoint(connection, transaction, id, child.Run.Key.RunRevision) is not { } recorded
                || child.Run.PublicStatus != recorded.Status)
                return new(id, task.ToolCallId, AgentRunStatus.Interrupted,
                    "The recorded child session or run is no longer available.", null, task.Title,
                    task.AdmissionSlot, task.ChildRunRevision);
            session = child.Session;
            checkpoint = recorded;
        }

        if (!IsFinishedRunStatus(checkpoint.Status)) return null;
        // Only checkpoint-only sessions predate revisioned assistant messages.
        var revision = checkpoint.RunRevision;
        var content = checkpoint.Status == AgentRunStatus.Completed
            ? ReadAssistantText(connection, transaction, id, revision)
                ?? (legacy ? ReadAssistantText(connection, transaction, id, null) : null)
                ?? checkpoint.Summary ?? "Subagent completed without visible output."
            : $"Subagent '{session.Title}' {checkpoint.Status.ToString().ToLowerInvariant()}: "
                + (checkpoint.Summary ?? "No additional details were recorded.")
                + DescribeRecordedChildWork(connection, transaction, id, revision)
                + "\nContinue from recorded work. Inspect ambiguous writes before requesting them again.";
        return new(id, task.ToolCallId, checkpoint.Status, checkpoint.Summary ?? checkpoint.Status.ToString(),
            content, session.Title, task.AdmissionSlot, revision);
    }

    internal string? ReadAssistantText(Guid sessionId, long revision)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadAssistantText(connection, transaction, sessionId, revision);
    }

    private static string? ReadAssistantText(SqliteConnection connection, SqliteTransaction transaction, Guid sessionId, long? revision)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT TurnId FROM AgentTurns WHERE SessionId = $session AND RunRevision IS $revision
                AND Role = 'Assistant' AND Kind = 'Message' AND IsStreaming = 0 ORDER BY TurnSequence DESC;
            """;
        command.Parameters.AddWithValue("$session", sessionId.ToString());
        command.Parameters.AddWithValue("$revision", (object?)revision ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var turn = GetTurn(connection, Guid.Parse(reader.GetString(0)), transaction);
            if (turn is null || AgentTranscriptNotice.IsNotice(turn)) continue;
            var text = string.Join("\n\n", turn.Items
                .Where(item => item.Kind == AgentTurnItemKind.Text && !string.IsNullOrWhiteSpace(item.TextContent))
                .Select(item => item.TextContent!.Trim()));
            if (text.Length > 0) return text;
        }
        return null;
    }

    private static int ExpectedChildCount(SqliteConnection connection, SqliteTransaction transaction, AgentToolExecutionRecord execution)
    {
        if (execution.ToolId == "task")
        {
            var recorded = GetToolArgumentsJson(connection, transaction, execution.ExecutionId);
            return AgentToolArgumentObject.TryParse(recorded, out var task, out _)
                && !task!.TryGetProperty(AgentDelegationProtocol.SteerRunArgument, out _) ? 1 : 0;
        }
        if (execution.ToolId != "delegate_tasks") return 0;
        var json = GetToolArgumentsJson(connection, transaction, execution.ExecutionId);
        return json is not null && AgentToolArgumentObject.TryParse(json, out var arguments, out _)
            && arguments!.TryReadObjectArray("tasks", allowSingleObject: true, out var tasks, out _)
            && tasks.Count <= AgentDelegationProtocol.MaxBatchSize ? tasks.Count : 0;
    }

    // The tool RPC can lose its reply after the last run-child receipt commits.
    // Read only those exact receipts; finishing the join still requires the
    // caller's live run lease and the ordinary permission-finalization transaction.
    internal AgentToolResult? ReadChildAdmissionReceipts(AgentDurableRunKey parent, string callId)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        var execution = GetToolExecutionByCallId(connection, transaction, parent.RunId, parent.RunRevision, callId);
        if (execution is not { Status: AgentToolExecutionStatus.Started, OwnerPackageId: AgentDelegationProtocol.SubagentsPackage }
            || execution.SessionId != parent.SessionId) return null;
        if (execution.ToolId == "task" && ReadSessionInput(connection, transaction, ChildSteerCaller, execution.ExecutionId) is { } steer)
        {
            return OwnsChildSteer(connection, transaction, execution, steer)
                ? new("task", "Steering recorded for the child run.", BackendId: steer.Receipt.SessionId.ToString("N"))
                : new("task", "Steering could not be confirmed for this child run.", IsError: true, ErrorCode: "subagent-steering-rejected");
        }
        var count = ExpectedChildCount(connection, transaction, execution);
        if (count == 0) return null;
        var background = HasBackgroundOptIn(connection, transaction, execution);
        var receipts = new List<AgentChildJoinTask>();
        var handles = new List<string>();
        for (var slot = 0; slot < count; slot++)
        {
            var child = GetRunByUserTurnId(connection, transaction, ChildAdmissionTurnId(execution.ExecutionId, slot));
            if (child?.Status != AgentDurableRunStatus.AwaitingParent) return null;
            var session = GetDelegatedSession(connection, transaction, execution, child);
            if (session is null || background != (session.AgentKind == AgentDelegationProtocol.BackgroundChild)) return null;
            receipts.Add(new(child.Key.SessionId, callId, session.Title, slot));
            if (background) handles.Add($"{session.Title}: steer_run_id: {child.Key.RunId:D}");
        }
        var tasks = receipts.Select(task => new { childSessionId = task.ChildSessionId, childSessionTitle = task.Title,
            state = "queued", admissionSlot = task.AdmissionSlot }).ToArray();
        var payload = execution.ToolId == "task" ? JsonSerializer.Serialize(tasks[0]) : JsonSerializer.Serialize(new { tasks });
        return background
            ? new(execution.ToolId, "Read-only tasks accepted in the background.", Content: string.Join("\n", handles), StructuredPayloadJson: payload,
                ErrorCode: AgentToolResultErrorCodes.BackgroundChildAdmitted)
            : new(execution.ToolId, "Waiting for recorded child work.", StructuredPayloadJson: payload,
                ErrorCode: AgentToolResultErrorCodes.ChildAdmitted);
    }

    private void CloseUnjoinedChildren(SqliteConnection connection, SqliteTransaction transaction, AgentToolExecutionRecord execution)
    {
        if (execution.OwnerPackageId != AgentDelegationProtocol.SubagentsPackage || execution.ToolId is not ("task" or "delegate_tasks")) return;
        var count = execution.ToolId == "task" ? 1 : AgentDelegationProtocol.MaxBatchSize;
        for (var slot = 0; slot < count; slot++)
        {
            var child = GetRunByUserTurnId(connection, transaction, ChildAdmissionTurnId(execution.ExecutionId, slot));
            if (child?.Status == AgentDurableRunStatus.AwaitingParent
                && GetDelegatedSession(connection, transaction, execution, child) is not null)
                TryTransitionRun(connection, transaction, child.Key, child.Epoch, AgentRunStatus.Interrupted,
                    "The parent did not commit this delegation. Child execution never started.");
        }
    }

    private IReadOnlyList<AgentRunTransitionResult> EndJoinedChildren(SqliteConnection connection, SqliteTransaction transaction,
        AgentDurableRunRecord? parent, AgentRunStatus status)
    {
        if (parent?.Suspension is not AgentChildJoinRunSuspension join) return [];
        var ended = new List<AgentRunTransitionResult>();
        foreach (var task in join.OutstandingTasks)
        {
            if (FindJoinedChild(connection, transaction, parent.Key, task) is not { Run: { FinishedAtUtc: null } child })
                continue;
            var summary = child.ExecutionStartedAtUtc is null
                ? "The parent ended before the delegated child began executing."
                : "The parent ended while this delegated child was active. Recorded results are preserved.";
            if (TryTransitionRun(connection, transaction, child.Key, child.Epoch, status, summary) is not { } transition)
                continue;
            CancelPendingInputs(connection, transaction, child.Key.SessionId);
            TerminalizeAdmissionPermissions(connection, transaction, child.Key, summary, transition.Checkpoint.CreatedAtUtc);
            TerminalizeParentContinuationWork(connection, transaction, child.Key, summary, transition.Checkpoint.CreatedAtUtc);
            ended.Add(transition);
            ended.AddRange(EndJoinedChildren(connection, transaction, child, status));
        }
        return ended;
    }

    private static AgentChildJoinRunSuspension ActivateChildAdmissions(SqliteConnection connection, SqliteTransaction transaction,
        Guid executionId, AgentChildJoinRunSuspension join)
    {
        var execution = GetToolExecution(connection, transaction, executionId);
        if (execution is not { Status: AgentToolExecutionStatus.Started, OwnerPackageId: AgentDelegationProtocol.SubagentsPackage }
            || HasBackgroundOptIn(connection, transaction, execution)
            || join.ToolId != execution.ToolId || join.CompletedTasks.Count != 0 || join.OutstandingTasks.Count == 0
            || ExpectedChildCount(connection, transaction, execution) != join.OutstandingTasks.Count)
            throw new InvalidOperationException("The delegation did not provide every child receipt.");
        var tasks = new List<AgentChildJoinTask>(join.OutstandingTasks.Count);
        foreach (var task in join.OutstandingTasks)
        {
            if (task.ToolCallId != execution.CallId || task.AdmissionSlot is not { } slot || slot < 0 || slot >= join.OutstandingTasks.Count)
                throw new InvalidOperationException("Invalid child receipt.");
            var run = GetRunByUserTurnId(connection, transaction, ChildAdmissionTurnId(executionId, slot));
            if (run is not { Status: AgentDurableRunStatus.AwaitingParent } || run.Key.SessionId != task.ChildSessionId
                || GetDelegatedSession(connection, transaction, execution, run) is not { AgentKind: "subagent" })
                throw new InvalidOperationException("A child receipt does not belong to this delegation.");
            ActivateStagedChild(connection, transaction, run);
            tasks.Add(task with { ChildRunRevision = run.Key.RunRevision });
        }
        return join with { OutstandingTasks = tasks };
    }

    private static void ActivateStagedChild(SqliteConnection connection, SqliteTransaction transaction, AgentDurableRunRecord run)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE AgentRuns SET Status = 'Preparing', Epoch = Epoch + 1 WHERE RunId = $run AND Status = 'AwaitingParent';";
        command.Parameters.AddWithValue("$run", run.Key.RunId.ToString());
        if (command.ExecuteNonQuery() != 1) throw new AgentRunTranscriptWriteRejectedException();
    }
}
