using System.Security.Cryptography;
using System.Text.Json;
using Sunder.Generated.Packages.Younics_Ai_Agent_Models;
using Sunder.Sdk.Abstractions;

namespace Sunder.Package.Agent.Tools.Shell;

internal sealed record ShellCommandRecord(
    ShellCommandListItem Item, Guid RunId, long Revision, string RequestHash, DateTimeOffset CreatedAt,
    Guid? TicketId = null, string? BindingId = null, string? TargetPackage = null, string? TargetProvider = null,
    string? TargetVersion = null, Guid? TargetActivation = null, long TargetEpoch = 0, long TargetGeneration = 0,
    string Output = "", long NextOffset = 0, bool WasTruncated = false)
{
    internal bool IsFinal => Item.State is "completed" or "failed" or "canceled" or "timed-out";
}

internal sealed class ShellCommandJournal(IPackageContext package)
{
    private const string Prefix = "shell.command.v1.";
    private const int FinishedLimit = 32;
    private const int PendingLimit = 32;
    internal const int OutputLimit = 51_200;

    internal static ShellCommandRecord Create(AgentToolExecutionContext context, string arguments, string command)
    {
        // The command ID identifies a tool execution, not its payload. Reusing it
        // with different arguments must conflict rather than reserve a second job.
        var key = JsonSerializer.SerializeToUtf8Bytes(new { context.SessionId, context.RunId, context.RunRevision, context.ToolCallId });
        var id = new Guid(SHA256.HashData(key).AsSpan(0, 16));
        var hash = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            arguments, context.Workspace!.WorkspaceId, context.ExecutionBinding!.BindingId,
            context.ExecutionTargetConfigurationGeneration,
        })));
        var item = new ShellCommandListItem(id, context.SessionId!.Value, context.Workspace.WorkspaceId,
            command.Length > 512 ? command[..512] + "…" : command, "starting", null);
        return new(item, context.RunId!.Value, context.RunRevision!.Value, hash, DateTimeOffset.UtcNow);
    }

    internal async Task<ShellCommandRecord?> FindAsync(Guid commandId, CancellationToken token)
    {
        var json = await package.Storage.State.GetValueAsync(Key(commandId), token).ConfigureAwait(false);
        if (json is null) return null;
        return JsonSerializer.Deserialize<ShellCommandRecord>(json) is { } row && row.Item.CommandId == commandId
            ? row : throw new InvalidDataException("Stored shell command identity is invalid.");
    }

    internal async Task<(ShellCommandRecord Record, bool Added)> AdmitAsync(ShellCommandRecord request, CancellationToken token)
    {
        using var gate = await EnterAsync(token).ConfigureAwait(false);
        if (await FindAsync(request.Item.CommandId, token).ConfigureAwait(false) is { } existing)
        {
            if (existing.RequestHash != request.RequestHash)
                throw new InvalidOperationException("This shell call ID already has different arguments or workspace ownership.");
            return (existing, false);
        }
        var rows = await RowsAsync(token).ConfigureAwait(false);
        if (rows.Count(row => !row.IsFinal) >= PendingLimit)
            throw new InvalidOperationException("There are too many commands without a confirmed outcome.");
        foreach (var old in rows.Where(row => row.IsFinal).OrderByDescending(row => row.CreatedAt).Skip(FinishedLimit - 1))
            await package.Storage.State.DeleteValueAsync(Key(old.Item.CommandId), token).ConfigureAwait(false);
        await WriteAsync(request, token).ConfigureAwait(false);
        return (request, true);
    }

    internal async Task<ShellCommandRecord> UpdateAsync(Guid id, Func<ShellCommandRecord, ShellCommandRecord> update, CancellationToken token)
    {
        using var gate = await EnterAsync(token).ConfigureAwait(false);
        var row = await FindAsync(id, token).ConfigureAwait(false) ?? throw new KeyNotFoundException("The command is no longer retained.");
        if (row.IsFinal) return row;
        var next = update(row);
        if (next != row) await WriteAsync(next, token).ConfigureAwait(false);
        return next;
    }

    internal async Task<List<ShellCommandRecord>> RowsAsync(CancellationToken token)
    {
        var keys = await package.Storage.State.ListKeysAsync(Prefix, token).ConfigureAwait(false);
        var rows = new List<ShellCommandRecord>();
        foreach (var key in keys)
        {
            if (!Guid.TryParseExact(key[Prefix.Length..], "N", out var id)) throw new InvalidDataException("Invalid shell command key.");
            if (await FindAsync(id, token).ConfigureAwait(false) is { } row) rows.Add(row);
        }
        return rows;
    }

    // The host atomically commits each row. The stable worker-local file lock
    // serializes admission and updates even across overlapping worker activations.
    private async Task<FileStream> EnterAsync(CancellationToken token)
    {
        var path = package.Storage.RoleLocalWorkspace.GetLocalPath("shell-commands.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            budget.Token.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException error) when ((error.HResult & 0xffff) is 11 or 32 or 33 or 35)
            { await Task.Delay(50, budget.Token).ConfigureAwait(false); }
        }
    }

    internal static string Tail(string text)
    {
        if (text.Length <= OutputLimit) return text;
        var start = text.Length - OutputLimit;
        if (char.IsLowSurrogate(text[start])) start++;
        return text[start..];
    }

    private Task WriteAsync(ShellCommandRecord row, CancellationToken token)
        => package.Storage.State.SetValueAsync(Key(row.Item.CommandId), JsonSerializer.Serialize(row), token);

    private static string Key(Guid id) => Prefix + id.ToString("N");
}
