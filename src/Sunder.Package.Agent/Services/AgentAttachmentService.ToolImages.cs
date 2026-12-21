using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Protocol;

namespace Sunder.Package.Agent.Services;

public sealed partial class AgentAttachmentService
{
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

    internal Task<AgentStoredAttachment> StoreToolImageAsync(Guid session, Guid call, byte[] png, CancellationToken token)
        => StoreToolMediaAsync(session, call, new("package-view.png", "image/png", png), token);

    internal async Task<AgentStoredAttachment> StoreToolMediaAsync(Guid session, Guid call, AgentAttachmentUploadRequest upload, CancellationToken token)
    {
        await _toolImageAdmission.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var folder = Path.Combine(_attachmentRootPath, session.ToString("N"));
            var files = Directory.Exists(folder)
                ? Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                    .Where(path => path.EndsWith("-package-view.png", StringComparison.Ordinal)
                        || Path.GetFileNameWithoutExtension(path).EndsWith("-tool-output", StringComparison.Ordinal))
                    .Take(64).ToArray()
                : [];
            if (files.Length >= 64 || files.Sum(path => new FileInfo(path).Length) + upload.Content.Length > 32 * 1024 * 1024)
                throw new InvalidOperationException("This session's tool media storage budget is full.");
            return await StoreAttachmentAsync(session, call, upload, token).ConfigureAwait(false);
        }
        finally { _toolImageAdmission.Release(); }
    }
}
