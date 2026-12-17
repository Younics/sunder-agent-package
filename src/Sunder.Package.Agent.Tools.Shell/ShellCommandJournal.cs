using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sunder.Generated.Packages.Younics_Ai_Agent_Models;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Sdk.Abstractions;

namespace Sunder.Package.Agent.Tools.Shell;

internal sealed record ShellCommandRecord(
    ShellCommandListItem Item, Guid RunId, long Revision, string RequestHash, DateTimeOffset CreatedAt,
    Guid? TicketId = null, string? BindingId = null, string? TargetPackage = null, string? TargetProvider = null,
    string? TargetVersion = null, Guid? TargetActivation = null, long TargetEpoch = 0, long TargetGeneration = 0,
    string Output = "", long NextOffset = 0, bool WasTruncated = false, bool HasCommandFile = false)
{
    internal bool IsFinal => Item.State is "completed" or "failed" or "canceled" or "timed-out" or "unavailable";
}

internal sealed class ShellCommandJournal(IPackageContext package)
{
    private const string Prefix = "shell.command.v1.";
    private const int FinishedLimit = 32;
    private const int PendingLimit = 32;
    private const int InlineCommandLimit = 512;
    internal const int OutputLimit = 51_200;
    private string CommandDirectory => package.Storage.RoleLocalWorkspace.GetLocalPath("shell-commands");

    internal static ShellCommandRecord Create(AgentToolExecutionContext context, string arguments, string command)
    {
        var id = AgentShellCommandReservation.IdFor(context.SessionId!.Value, context.RunId!.Value,
            context.RunRevision!.Value, context.ToolCallId!);
        var hash = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            arguments, context.Workspace!.WorkspaceId, context.ExecutionBinding!.BindingId,
            context.ExecutionTargetConfigurationGeneration,
        })));
        var item = new ShellCommandListItem(id, context.SessionId!.Value, context.Workspace.WorkspaceId,
            command, "starting", null);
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
        var expired = rows.Where(row => row.IsFinal).OrderByDescending(row => row.CreatedAt).Skip(FinishedLimit - 1).ToArray();
        foreach (var old in expired)
            await package.Storage.State.DeleteValueAsync(Key(old.Item.CommandId), token).ConfigureAwait(false);
        PruneCommandFiles(rows.Except(expired).Where(row => row.HasCommandFile).Select(row => row.Item.CommandId).ToHashSet());
        if (request.Item.Command.Length > InlineCommandLimit)
        {
            // Commit the text before publishing the row. Large commands must
            // not fill the state value or be read with every list refresh.
            Directory.CreateDirectory(CommandDirectory);
            var file = CommandFile(request.Item.CommandId);
            await File.WriteAllTextAsync(file + ".tmp", request.Item.Command, token).ConfigureAwait(false);
            File.Move(file + ".tmp", file, overwrite: true);
            request = request with { Item = request.Item with { Command = Preview(request.Item.Command) }, HasCommandFile = true };
        }
        await WriteAsync(request, token).ConfigureAwait(false);
        return (request, true);
    }

    internal async Task<string?> ReadCommandAsync(ShellCommandRecord row, CancellationToken token)
    {
        if (!row.HasCommandFile) return row.Item.Command;
        try { return Encoding.UTF8.GetString(await File.ReadAllBytesAsync(CommandFile(row.Item.CommandId), token).ConfigureAwait(false)); }
        catch (FileNotFoundException) { return null; } // The journal can expire the row during a detail read.
    }

    private void PruneCommandFiles(HashSet<Guid> retained)
    {
        if (!Directory.Exists(CommandDirectory)) return;
        foreach (var file in Directory.EnumerateFiles(CommandDirectory, "*.txt*"))
        {
            var name = Path.GetFileName(file);
            if (name.Length < 32 || !Guid.TryParseExact(name.AsSpan(0, 32), "N", out var id)) continue;
            var canonical = CommandFile(id);
            if (file != canonical + ".tmp" && (file != canonical || retained.Contains(id))) continue;
            try { File.Delete(file); }
            catch (IOException) { } // Retry on the next admission if a detail reader still holds the file.
        }
    }

    private string CommandFile(Guid id) => Path.Combine(CommandDirectory, $"{id:N}.txt");

    internal static string Preview(string command)
    {
        var text = command.AsSpan().TrimStart();
        var end = text.IndexOfAny('\r', '\n');
        if (end < 0) end = text.Length;
        end = Math.Min(end, 160);
        if (end > 0 && char.IsHighSurrogate(text[end - 1])) end--;
        return text[..end].ToString() + (end < text.Length ? "…" : "");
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
