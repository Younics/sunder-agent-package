using System.Security.Cryptography;
using System.Text;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Protocol;

namespace Sunder.Package.Agent.Services;

internal sealed class ToolMediaQuotaException(string limit)
    : InvalidOperationException($"Attachment omitted: this session's tool media limit is {limit}. Start a new session to inspect additional media.");

public sealed partial class AgentAttachmentService
{
    private const int MaxToolFiles = 64;
    private const long MaxToolBytes = 32 * 1024 * 1024;
    private readonly SemaphoreSlim _toolImageAdmission = new(1, 1);

    // Browser observations are short-lived. Keep their bytes separate from
    // durable uploads and tool media, even when that quota is already full.
    private const int FramesPerSession = 4;
    private const int FramesPerWorker = 16; // At most 32 MiB of validated PNGs.
    private readonly List<BrowserFrame> _browserFrames = [];
    private sealed record BrowserFrame(AgentDurableRunKey Run, string CallId, string Reference, byte[] Png);

    internal void RememberBrowserFrame(AgentDurableRunKey run, string callId, string reference, byte[] png, CancellationToken token)
    {
        lock (_browserFrames)
        {
            token.ThrowIfCancellationRequested();
            if (_browserFrames.Count(frame => frame.Run.SessionId == run.SessionId) >= FramesPerSession)
                _browserFrames.RemoveAt(_browserFrames.FindIndex(frame => frame.Run.SessionId == run.SessionId));
            else if (_browserFrames.Count >= FramesPerWorker)
                _browserFrames.RemoveAt(0);
            _browserFrames.Add(new(run, callId, reference, png));
        }
    }

    internal byte[]? ReadBrowserFrame(AgentDurableRunKey run, string callId, string reference)
    {
        BrowserFrame? match;
        lock (_browserFrames)
        {
            match = _browserFrames.Find(frame => frame.Run == run && frame.CallId == callId && frame.Reference == reference);
        }
        return match?.Png.ToArray();
    }

    internal async Task<byte[]> ReadToolImageAsync(AgentAttachmentMetadata metadata, CancellationToken token)
    {
        if (metadata.SizeBytes is < 1 or > AgentToolMedia.MaximumBytes) throw new InvalidDataException("Invalid stored tool media size.");
        var path = GetAttachmentContentPath(metadata);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        var bytes = new byte[(int)metadata.SizeBytes];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        if (await stream.ReadAsync(new byte[1], token).ConfigureAwait(false) != 0) throw new InvalidDataException("Stored tool image grew beyond its original bytes.");
        return bytes;
    }

    internal async Task<AgentStoredAttachment> StoreToolImageAsync(Guid session, Guid call, byte[] png, CancellationToken token)
    {
        await _toolImageAdmission.WaitAsync(token).ConfigureAwait(false);
        try
        {
            CheckToolBudget(ToolFiles(session), png.Length);
            return await StoreAttachmentAsync(session, call, new("package-view.png", "image/png", png), token).ConfigureAwait(false);
        }
        finally { _toolImageAdmission.Release(); }
    }

    private FileInfo[] ToolFiles(Guid session)
    {
        var folder = new DirectoryInfo(Path.Combine(_attachmentRootPath, session.ToString("N")));
        return folder.Exists
            ? folder.EnumerateFiles("*", new EnumerationOptions
                { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false })
                .Where(file => file.Name.EndsWith("-package-view.png", StringComparison.Ordinal)
                    || Path.GetFileNameWithoutExtension(file.Name).EndsWith("-tool-output", StringComparison.Ordinal))
                .Take(MaxToolFiles).ToArray()
            : [];
    }

    private static void CheckToolBudget(FileInfo[] files, int bytes)
    {
        if (files.Length >= MaxToolFiles) throw new ToolMediaQuotaException("64 files");
        if (files.Sum(file => file.Length) > MaxToolBytes - bytes) throw new ToolMediaQuotaException("32 MiB");
    }

    // The host creates the reference only after validating the fresh result.
    // Keep ownership in the durable turn, independently of the shared file.
    private static Guid MediaReference(Guid owner, long? revision, string path, string digest)
        => new(SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"tool-media\n{owner:N}\n{revision}\n{path}\n{digest}"))).AsSpan(0, 16));

    internal static bool OwnsToolImage(Guid session, Guid owner, long? revision, AgentAttachmentMetadata image)
    {
        var name = AgentToolMedia.FileName(image.MediaType);
        if (image.FileName != name && image is not { FileName: "package-view.png", MediaType: "image/png" }) return false;
        // Screenshots and attachments written before content sharing use a call directory.
        if (image.StorageRelativePath == $"{session:N}/{owner:N}/{image.AttachmentId:N}-{image.FileName}") return true;
        if (name is null || image.FileName != name || !image.Sha256.All(char.IsAsciiHexDigitLower)) return false;
        var path = image.StorageRelativePath;
        return (path == $"{session:N}/tool-media/{image.Sha256}-{name}" || IsLegacyMediaPath(session, path, name))
            && image.AttachmentId == MediaReference(owner, revision, path, image.Sha256);
    }

    private static bool IsLegacyMediaPath(Guid session, string path, string name)
        => path.Split('/') is [var folder, var owner, var file] && folder == session.ToString("N")
            && Guid.TryParseExact(owner, "N", out _) && file.Length == 33 + name.Length
            && Guid.TryParseExact(file.AsSpan(0, 32), "N", out _) && file.EndsWith("-" + name, StringComparison.Ordinal);

    internal async Task<(AgentAttachmentMetadata Metadata, bool Reused)> StoreToolMediaAsync(
        Guid session, Guid owner, long? revision, AgentAttachmentUploadRequest upload, CancellationToken token)
    {
        var info = InspectUpload(upload);
        if (info.SizeBytes is < 1 or > AgentToolMedia.MaximumBytes || AgentToolMedia.FileName(info.MediaType) != info.FileName)
            throw new InvalidDataException("Invalid tool media.");
        var hash = Convert.ToHexStringLower(SHA256.HashData(upload.Content));
        var leaf = $"{hash}-{info.FileName}";
        AgentAttachmentMetadata Reference(string path) => new(MediaReference(owner, revision, path, hash),
            info.FileName, info.MediaType, info.Kind, info.SizeBytes, hash, path, false, false);
        var metadata = Reference($"{session:N}/tool-media/{leaf}");
        await _toolImageAdmission.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (File.Exists(ResolveStoredAttachmentPath(metadata.StorageRelativePath)))
            {
                var existing = await ReadToolImageAsync(metadata, token).ConfigureAwait(false);
                if (!existing.AsSpan().SequenceEqual(upload.Content))
                    throw new InvalidDataException("Stored tool media does not match the verified result.");
                return (metadata, true);
            }

            // A session upgraded with all 64 slots occupied can still reuse
            // its old bytes. Never move a file that a previous turn references.
            var files = ToolFiles(session);
            foreach (var file in files)
            {
                if (file.Length != info.SizeBytes || !file.Name.EndsWith("-" + info.FileName, StringComparison.Ordinal)) continue;
                var path = Path.GetRelativePath(_attachmentRootPath, file.FullName).Replace('\\', '/');
                if (!IsLegacyMediaPath(session, path, info.FileName)) continue;
                var legacy = Reference(path);
                var existing = await ReadToolImageAsync(legacy, token).ConfigureAwait(false);
                if (existing.AsSpan().SequenceEqual(upload.Content)) return (legacy, true);
            }
            CheckToolBudget(files, upload.Content.Length);
            await WriteAttachmentAsync(Path.Combine(_attachmentRootPath, session.ToString("N"), "tool-media"),
                leaf, upload.Content, token).ConfigureAwait(false);
            return (metadata, false);
        }
        finally { _toolImageAdmission.Release(); }
    }
}
