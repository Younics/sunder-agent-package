using System.Security.Cryptography;
using Sunder.Package.Agent.Contracts.Contracts;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Sdk.Abstractions;
using Sunder.Package.Agent.Runtime;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Services;

[SunderServiceProvider(typeof(Rpc.Public.SessionCleanerService), ProviderId = "agent.attachment.cleaner")]
public sealed partial class AgentAttachmentService : IAgentSessionDataCleaner, IAgentAttachmentGateway, Rpc.Public.SessionCleanerService
{
    public const int MaxAttachmentsPerMessage = AgentAttachmentUploadRules.MaxAttachmentsPerMessage;
    public const long MaxAttachmentBytes = AgentAttachmentUploadRules.MaxAttachmentBytes;
    public const int MaxTextAttachmentCharacters = AgentAttachmentUploadRules.MaxTextAttachmentCharacters;

    private readonly string _attachmentRootPath;

    public AgentAttachmentService(IPackageContext packageContext)
    {
        _attachmentRootPath = packageContext.Storage.RoleLocalWorkspace.GetLocalPath("agent/attachments");
        Directory.CreateDirectory(_attachmentRootPath);
    }

    public string CleanerId => "agent.attachments";

    public ValueTask<AgentServiceIdentity> DescribeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new AgentServiceIdentity(CleanerId, CleanerId));
    }

    public ValueTask DeleteSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DeleteSessionData(sessionId);
        return ValueTask.CompletedTask;
    }

    public void DeleteSessionData(Guid sessionId)
    {
        lock (_browserFrames) _browserFrames.RemoveAll(frame => frame.Run.SessionId == sessionId);
        var sessionDirectory = Path.Combine(_attachmentRootPath, sessionId.ToString("N"));
        if (Directory.Exists(sessionDirectory))
        {
            Directory.Delete(sessionDirectory, recursive: true);
        }
    }

    public Task<AgentAttachmentUploadRequest> LoadUploadRequestFromFileAsync(string path, CancellationToken cancellationToken = default)
        => AgentAttachmentUploadRules.LoadFromFileAsync(path, cancellationToken);

    public AgentAttachmentInfo InspectUpload(AgentAttachmentUploadRequest upload)
        => AgentAttachmentUploadRules.Inspect(upload);

    public Task<AgentStoredAttachment> StoreAttachmentAsync(Guid sessionId, AgentAttachmentUploadRequest upload, CancellationToken cancellationToken = default)
        => StoreAttachmentAsync(sessionId, Guid.NewGuid(), upload, cancellationToken);

    internal async Task<AgentStoredAttachment> StoreAttachmentAsync(
        Guid sessionId,
        Guid userTurnId,
        AgentAttachmentUploadRequest upload,
        CancellationToken cancellationToken = default)
    {
        var info = AgentAttachmentUploadRules.Inspect(upload, out var textContent);
        if (info.WasTruncated && textContent is not null)
        {
            textContent = textContent[..MaxTextAttachmentCharacters];
        }
        var attachmentId = Guid.NewGuid();
        var turnDirectory = Path.Combine(
            _attachmentRootPath,
            sessionId.ToString("N"),
            userTurnId.ToString("N"));
        var fileName = $"{attachmentId:N}-{info.FileName}";
        await WriteAttachmentAsync(turnDirectory, fileName, upload.Content, cancellationToken).ConfigureAwait(false);
        var relativePath = Path.Combine(
                sessionId.ToString("N"),
                userTurnId.ToString("N"),
                fileName)
            .Replace(Path.DirectorySeparatorChar, '/');
        var metadata = new AgentAttachmentMetadata(
            attachmentId,
            info.FileName,
            info.MediaType,
            info.Kind,
            info.SizeBytes,
            Convert.ToHexStringLower(SHA256.HashData(upload.Content)),
            relativePath,
            info.IsText,
            info.WasTruncated);

        return new AgentStoredAttachment(metadata, textContent);
    }

    private static async Task WriteAttachmentAsync(string directory, string fileName, byte[] bytes, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(directory);
        var fullPath = Path.Combine(directory, fileName);
        var temporaryPath = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             bufferSize: 64 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, fullPath);
        }
        catch
        {
            // A failed create must never delete a previously published file.
            TryDeleteIncompleteAttachment(temporaryPath, directory);
            throw;
        }
    }

    private static void TryDeleteIncompleteAttachment(string fullPath, string sessionDirectory)
    {
        try
        {
            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }

            if (Directory.Exists(sessionDirectory)
                && !Directory.EnumerateFileSystemEntries(sessionDirectory).Any())
            {
                Directory.Delete(sessionDirectory);
            }
        }
        catch
        {
            // Preserve the storage or cancellation exception that caused the incomplete write.
        }
    }

    public async Task<byte[]> ReadAttachmentBytesAsync(AgentAttachmentMetadata metadata, CancellationToken cancellationToken = default)
    {
        var fullPath = ResolveStoredAttachmentPath(metadata.StorageRelativePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Attachment '{metadata.FileName}' was not found.", fullPath);
        }

        return await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
    }

    internal string GetAttachmentContentPath(AgentAttachmentMetadata metadata)
    {
        var fullPath = ResolveStoredAttachmentPath(metadata.StorageRelativePath);
        var fileInfo = new FileInfo(fullPath);
        if (!fileInfo.Exists)
        {
            throw new FileNotFoundException($"Attachment '{metadata.FileName}' was not found.", fullPath);
        }
        if (fileInfo.Length is <= 0 or > MaxAttachmentBytes
            || fileInfo.Length != metadata.SizeBytes)
        {
            throw new InvalidDataException("Stored attachment length does not match its bounded metadata.");
        }
        return fullPath;
    }

    internal void DeleteStoredAttachment(AgentAttachmentMetadata metadata)
    {
        var fullPath = ResolveStoredAttachmentPath(metadata.StorageRelativePath);
        if (File.Exists(fullPath))
        {
            File.Delete(fullPath);
        }

        DeleteEmptyParentDirectories(Path.GetDirectoryName(fullPath));
    }

    internal int CleanupOrphans(
        IReadOnlySet<string> referencedRelativePaths,
        DateTimeOffset cutoffUtc,
        int maximumFiles = 4096,
        CancellationToken cancellationToken = default)
    {
        var deleted = 0;
        foreach (var path in Directory
                     .EnumerateFiles(_attachmentRootPath, "*", SearchOption.AllDirectories)
                     .Take(Math.Clamp(maximumFiles, 1, 16_384)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativePath = Path.GetRelativePath(_attachmentRootPath, path)
                .Replace(Path.DirectorySeparatorChar, '/');
            if (referencedRelativePaths.Contains(relativePath)
                || File.GetLastWriteTimeUtc(path) > cutoffUtc.UtcDateTime)
            {
                continue;
            }

            try
            {
                File.Delete(path);
                deleted++;
                DeleteEmptyParentDirectories(Path.GetDirectoryName(path));
            }
            catch
            {
                // A later bounded startup sweep retries files that are temporarily unavailable.
            }
        }
        return deleted;
    }

    private string ResolveStoredAttachmentPath(string relativePath)
    {
        var normalizedRelativePath = relativePath.Replace('/', Path.DirectorySeparatorChar);
        var fullPath = Path.GetFullPath(Path.Combine(_attachmentRootPath, normalizedRelativePath));
        var rootPath = Path.GetFullPath(_attachmentRootPath);
        if (!fullPath.StartsWith(rootPath + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Attachment storage path escaped the attachment root.");
        }

        return fullPath;
    }

    private void DeleteEmptyParentDirectories(string? path)
    {
        var root = Path.GetFullPath(_attachmentRootPath);
        while (!string.IsNullOrWhiteSpace(path)
               && !string.Equals(Path.GetFullPath(path), root, StringComparison.Ordinal)
               && Directory.Exists(path)
               && !Directory.EnumerateFileSystemEntries(path).Any())
        {
            var parent = Path.GetDirectoryName(path);
            Directory.Delete(path);
            path = parent;
        }
    }
}
