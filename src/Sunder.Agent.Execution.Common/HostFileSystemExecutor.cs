using System.Text;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Protocol;

namespace Sunder.Agent.Execution.Common;

internal sealed record HostFileSystemPathContext(
    IReadOnlyList<string> ConfiguredRoots,
    string HostPath,
    string ReportedPath,
    LocalSecureApprovalLease? ApprovedAuthority = null,
    HostReportedPathStyle ReportedPathStyle = HostReportedPathStyle.Native,
    Action<LocalSecureApprovalLease>? PostMutationAuthoritySink = null);

internal enum HostReportedPathStyle
{
    Native,
    Posix,
}

internal static partial class HostFileSystemExecutor
{
    internal static int MutationGateCount => HostMutationCoordinator.Count;

    public static async ValueTask<AgentFileReadResult> ReadFileAsync(
        HostFileSystemPathContext pathContext,
        AgentFileReadRequest request,
        CancellationToken cancellationToken,
        ILocalSecureFileSystemHooks? hooks = null)
    {
        using var approvedAuthority = pathContext.ApprovedAuthority;
        if (!FileOperation.TryValidateRange(request.Offset, request.Limit, out var rangeError))
        {
            return FileOperation.ReadFailure(pathContext.ReportedPath, AgentFileReadErrorCodes.InvalidRange, rangeError!);
        }

        var displayPath = pathContext.ReportedPath;
        try
        {
            using var session = HostSecurePathEngine.OpenAuthorized(
                pathContext.ConfiguredRoots,
                pathContext.HostPath,
                approvedAuthority,
                createParents: false,
                hooks,
                cancellationToken);
            using var target = session.OpenTarget();
            if (target.Handle.Kind == LocalSecureNodeKind.Directory)
            {
                return ListDirectory(session, target.Handle, displayPath, request, cancellationToken);
            }

            await using var stream = OpenReadStream(target.Handle);
            var openedLength = stream.Length;
            if ((request.Offset is not null || request.Limit is not null)
                && openedLength > HostFileSystemLimits.MaxRangedReadBytes)
            {
                return FileOperation.ReadFailure(
                    displayPath,
                    AgentFileReadErrorCodes.TooLarge,
                    $"Ranged reads support at most {HostFileSystemLimits.MaxRangedReadBytes} bytes.");
            }
            var prefix = new byte[(int)Math.Min(openedLength, 8192)];
            await stream.ReadExactlyAsync(prefix, cancellationToken).ConfigureAwait(false);
            stream.Position = 0;
            if (AgentToolMedia.DetectType(prefix) is { } mediaType)
            {
                return await ReadMediaAsync(stream, displayPath, openedLength, mediaType, request, cancellationToken).ConfigureAwait(false);
            }
            if (prefix.AsSpan().Contains((byte)0))
            {
                return FileOperation.ReadFailure(
                    displayPath,
                    AgentFileReadErrorCodes.BinaryFile,
                    $"Binary file reads are not supported: {displayPath}");
            }

            var result = request.Offset is not null || request.Limit is not null
                ? await ReadRangeAsync(stream, displayPath, request, cancellationToken).ConfigureAwait(false)
                : await ReadFullAsync(stream, displayPath, cancellationToken).ConfigureAwait(false);
            if (!result.IsError && stream.Length != openedLength)
            {
                return FileOperation.ReadFailure(
                    displayPath,
                    AgentFileReadErrorCodes.ReadFailed,
                    $"File changed while it was being read: {displayPath}");
            }
            return result;
        }
        catch (DecoderFallbackException)
        {
            return FileOperation.ReadFailure(displayPath, AgentFileReadErrorCodes.BinaryFile, "The file is not valid UTF-8 text. Its bytes were not modified.");
        }
        catch (LocalSecurePathNotFoundException)
        {
            return FileOperation.ReadFailure(
                displayPath,
                AgentFileReadErrorCodes.FileNotFound,
                $"File not found: {displayPath}");
        }
        catch (InvalidOperationException ex)
        {
            return FileOperation.ReadFailure(displayPath, AgentFileReadErrorCodes.OutsideConfiguredScope, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return FileOperation.ReadFailure(
                displayPath,
                AgentFileReadErrorCodes.PathCanonicalizationFailed,
                ex.Message);
        }
    }

    public static async ValueTask<AgentFileMutationResult> WriteFileAsync(
        HostFileSystemPathContext pathContext,
        AgentFileWriteRequest request,
        CancellationToken cancellationToken,
        ILocalFileWriteFaultInjector? faultInjector = null,
        ILocalSecureFileSystemHooks? hooks = null)
    {
        if (!LocalSecureNative.StrictMutationsAvailable)
        {
            pathContext.ApprovedAuthority?.Dispose();
            return FileOperation.Failure(pathContext.ReportedPath,
                FileOperation.StrictPlatformMutationUnavailableMessage,
                FileOperation.StrictPlatformMutationUnavailableErrorCode);
        }
        try
        {
            return await WriteFileCoreAsync(
                pathContext,
                request,
                cancellationToken,
                faultInjector,
                hooks).ConfigureAwait(false);
        }
        catch (LocalSecureMutationRecoveryException)
        {
            return FileOperation.Failure(
                pathContext.ReportedPath,
                "File mutation or operation-owned directory cleanup could not be confirmed. File contents may have changed; inspect the target before retrying.",
                FileOperation.StrictMutationRecoveryRequiredErrorCode);
        }
    }

    public static async ValueTask<AgentFileMutationResult> DeleteFileAsync(
        HostFileSystemPathContext pathContext,
        AgentFileDeleteRequest request,
        CancellationToken cancellationToken = default,
        ILocalSecureFileSystemHooks? hooks = null)
    {
        var path = pathContext.ReportedPath;
        using var approvedAuthority = pathContext.ApprovedAuthority;
        if (!LocalSecureNative.StrictMutationsAvailable)
        {
            return FileOperation.Failure(
                path,
                FileOperation.StrictPlatformMutationUnavailableMessage,
                FileOperation.StrictPlatformMutationUnavailableErrorCode);
        }
        try
        {
            using var session = HostSecurePathEngine.OpenAuthorized(
                pathContext.ConfiguredRoots,
                pathContext.HostPath,
                approvedAuthority,
                createParents: false,
                hooks,
                cancellationToken);
            using var target = session.OpenTarget(writable: true);
            var kind = target.Handle.Kind;
            if (kind == LocalSecureNodeKind.RegularFile)
            {
                if (!ExpectedContentMatches(target.Handle, request.ExpectedContentHash, cancellationToken))
                {
                    return FileOperation.ContentChanged(path);
                }
                using var reservation = session.ReserveMutationSlots(session.Parent, 2, cancellationToken);
                session.DeleteTarget(
                    target.Handle,
                    request.ExpectedContentHash is null
                        ? null
                        : handle => ExpectedContentMatches(handle, request.ExpectedContentHash, CancellationToken.None),
                    reservation: reservation,
                    cancellationToken: cancellationToken);
                CaptureDeletedPostMutationAuthority(pathContext, session);
                return FileOperation.FileDeleted(path);
            }

            if (request.ExpectedContentHash is not null)
            {
                return FileOperation.ContentChanged(path);
            }
            if (!request.Recursive)
            {
                return FileOperation.Failure(
                    path,
                    "Unix structured directory deletion requires Recursive=true, including for empty directories.",
                    "recursive-directory-delete-required");
            }
            using var configuredRoots = HostSecurePathEngine.OpenRootIdentitySet(
                pathContext.ConfiguredRoots,
                hooks,
                cancellationToken);
            if (configuredRoots.Contains(target.Handle.Identity))
            {
                return FileOperation.Failure(
                    path,
                    "A configured workspace root or its ancestor cannot be deleted by a structured file operation.",
                    AgentFileReadErrorCodes.OutsideConfiguredScope);
            }
            await DeleteDirectoryContentsAsync(
                session,
                target.Handle,
                new HostTraversalBudget(cancellationToken),
                depth: 0,
                cancellationToken).ConfigureAwait(false);
            using var directoryReservation = session.ReserveMutationSlots(session.Parent, 2, cancellationToken);
            session.DeleteTarget(
                target.Handle,
                reservation: directoryReservation,
                cancellationToken: cancellationToken);
            CaptureDeletedPostMutationAuthority(pathContext, session);
            return FileOperation.DirectoryDeleted(path);
        }
        catch (LocalSecurePathNotFoundException)
        {
            return FileOperation.Failure(path, "Path does not exist.", FileOperation.PathNotFoundErrorCode);
        }
        catch (LocalSecureApprovalChangedException)
        {
            return request.ExpectedContentHash is not null
                ? FileOperation.ContentChanged(path)
                : FileOperation.Failure(
                    path,
                    "The path identity changed before deletion.",
                    AgentFileReadErrorCodes.PathCanonicalizationFailed);
        }
        catch (LocalSecureContentChangedException)
        {
            return FileOperation.ContentChanged(path);
        }
        catch (LocalSecureMutationRecoveryException)
        {
            return FileOperation.Failure(
                path,
                FileOperation.StrictMutationRecoveryRequiredMessage,
                FileOperation.StrictMutationRecoveryRequiredErrorCode);
        }
        catch (InvalidOperationException ex)
        {
            return FileOperation.Failure(path, ex.Message, AgentFileReadErrorCodes.OutsideConfiguredScope);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return FileOperation.Failure(path, ex.Message, AgentFileReadErrorCodes.PathCanonicalizationFailed);
        }
    }

    private static AgentFileReadResult ListDirectory(
        LocalSecurePathSession session,
        LocalSecureHandle directory,
        string path,
        AgentFileReadRequest request,
        CancellationToken cancellationToken)
    {
        var budget = new HostTraversalBudget(cancellationToken);
        var entries = new List<string>(HostFileSystemLimits.MaxDirectoryEntries + 1);
        foreach (var name in session.EnumerateRawNames(directory))
        {
            budget.Visit(depth: 0, name);
            if (HostSecurePathEngine.IsReservedName(name))
            {
                continue;
            }
            if (entries.Count == HostFileSystemLimits.MaxDirectoryEntries)
            {
                return FileOperation.ReadFailure(path, AgentFileReadErrorCodes.TooLarge,
                    $"Directory contains more than {HostFileSystemLimits.MaxDirectoryEntries} entries; choose a narrower directory. A complete paged listing is unavailable.");
            }
            try
            {
                using var child = session.OpenChild(directory, name);
                entries.Add(EscapeEntryName(name)
                            + (child.Kind == LocalSecureNodeKind.Directory ? GetDirectorySuffix(path) : string.Empty));
            }
            catch (LocalSecureSymbolicLinkException)
            {
                // Only disclose the entry name already obtained from the pinned directory.
                entries.Add(EscapeEntryName(name) + " [link, not followed]");
            }
            catch (LocalSecurePathNotFoundException) { } // An enumerated entry disappeared.
        }

        var offset = checked((int)(request.Offset ?? 1));
        var limit = checked((int)(request.Limit ?? FileOperation.DefaultReadLimit));
        if (offset > entries.Count && !(offset == 1 && entries.Count == 0))
            return FileOperation.ReadFailure(path, AgentFileReadErrorCodes.RangeOutsideFile,
                $"Entry offset {offset} is outside the directory's {entries.Count} entries.");
        var selected = entries.OrderBy(entry => entry, StringComparer.Ordinal)
            .Skip(offset - 1).Take(limit).ToArray();
        return FileOperation.ReadResult(
            path,
            string.Join(
                Environment.NewLine,
                selected),
            isDirectory: true,
            wasTruncated: (long)offset - 1 + selected.Length < entries.Count,
            startLine: offset, endLine: selected.Length == 0 ? 0 : offset + selected.Length - 1, totalLines: entries.Count);
    }

    private static void CaptureDeletedPostMutationAuthority(
        HostFileSystemPathContext pathContext,
        LocalSecurePathSession session)
    {
        if (pathContext.PostMutationAuthoritySink is not { } sink)
        {
            return;
        }

        LocalSecureApprovalLease? authority = session.TakeDeletedPostMutationAuthority();
        try
        {
            sink(authority);
            authority = null;
        }
        finally
        {
            authority?.Dispose();
        }
    }

    private static async Task DeleteDirectoryContentsAsync(
        LocalSecurePathSession session,
        LocalSecureHandle directory,
        HostTraversalBudget budget,
        int depth,
        CancellationToken cancellationToken)
    {
        var names = new List<string>();
        foreach (var name in session.EnumerateRawNames(directory))
        {
            budget.Visit(depth, name);
            if (HostSecurePathEngine.IsReservedName(name))
            {
                continue;
            }
            names.Add(name);
        }
        using var reservation = session.ReserveMutationSlots(directory, checked(names.Count + 1), cancellationToken);
        foreach (var name in names)
        {
            using var child = session.OpenChild(directory, name, writable: true);
            if (child.Kind == LocalSecureNodeKind.Directory)
            {
                await DeleteDirectoryContentsAsync(session, child, budget, depth + 1, cancellationToken).ConfigureAwait(false);
            }
            session.DeleteChild(
                directory,
                name,
                child,
                finalTargetValidator: null,
                reservation,
                cancellationToken);
        }
    }

    private static string GetDirectorySuffix(string path)
        => path.Length > 0 && path[0] == '/' ? "/" : Path.DirectorySeparatorChar.ToString();

    private static bool ExpectedContentMatches(
        LocalSecureHandle handle,
        string? expectedContentHash,
        CancellationToken cancellationToken)
        => ExpectedContentMatchesAsync(handle, expectedContentHash, cancellationToken).GetAwaiter().GetResult();

    private static async Task<bool> ExpectedContentMatchesAsync(
        LocalSecureHandle handle,
        string? expectedContentHash,
        CancellationToken cancellationToken)
    {
        if (expectedContentHash is null)
        {
            return true;
        }
        await using var stream = OpenReadStream(handle);
        var content = await ReadBoundedTextAsync(stream, cancellationToken).ConfigureAwait(false);
        return content is not null
               && string.Equals(
                   FileOperation.ComputeContentHash(content),
                   expectedContentHash,
                   StringComparison.OrdinalIgnoreCase);
    }

    internal static FileStream OpenReadStream(LocalSecureHandle handle)
        => new(handle.DuplicateHandle(), FileAccess.Read, 64 * 1024, isAsync: false);

    private static async Task<AgentFileReadResult> ReadMediaAsync(FileStream stream, string path, long length,
        string mediaType, AgentFileReadRequest request, CancellationToken cancellationToken)
    {
        // Null/null is the existing complete-text snapshot used by edit and write.
        // Explicit line offsets always request text; neither may receive media.
        if (request.Offset is not null || request.Limit is null)
            return FileOperation.ReadFailure(path, AgentFileReadErrorCodes.BinaryFile,
                $"This is a {mediaType} file. Read it without a line range to request its attachment.");
        if (length > AgentToolMedia.MaximumBytes)
            return FileOperation.ReadFailure(path, AgentFileReadErrorCodes.TooLarge, "Image and PDF attachments must be at most 2 MiB.");

        var bytes = new byte[(int)length];
        await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        if (stream.Length != length || AgentToolMedia.DetectType(bytes) != mediaType)
            return FileOperation.ReadFailure(path, AgentFileReadErrorCodes.ReadFailed, $"File changed while it was being read: {path}");
        return FileOperation.ReadFailure(path, AgentFileReadErrorCodes.MediaAvailable,
            $"The file contains {mediaType} media instead of text.") with { Content = AgentToolMedia.Encode(mediaType, bytes) };
    }

    private static async Task<AgentFileReadResult> ReadFullAsync(
        FileStream stream,
        string path,
        CancellationToken cancellationToken)
    {
        var content = await ReadBoundedTextAsync(stream, cancellationToken).ConfigureAwait(false);
        if (content is null)
        {
            return FileOperation.ReadFailure(
                path,
                AgentFileReadErrorCodes.TooLarge,
                $"File exceeds the {HostFileSystemLimits.MaxFullFileReadBytes}-byte full-read limit; use offset and limit.");
        }
        var totalLines = FileOperation.CountLines(content);
        return FileOperation.ReadResult(path, content, startLine: 1, endLine: totalLines, totalLines: totalLines);
    }

    private static async Task<string?> ReadBoundedTextAsync(FileStream stream, CancellationToken cancellationToken)
    {
        var maximumBytes = HostFileSystemLimits.MaxFullFileReadBytes;
        if (stream.Length > maximumBytes)
        {
            return null;
        }
        var bytes = new byte[checked((int)stream.Length)];
        stream.Position = 0;
        var offset = 0;
        while (offset < bytes.Length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            offset += read;
        }
        var text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes, 0, offset);
        if (text.Contains('\0')) throw new DecoderFallbackException("Binary content is not editable text.");
        // Keep a UTF-8 BOM as U+FEFF in complete mutation snapshots. Its UTF-8
        // content hash then covers the original bytes, including the BOM.
        return text;
    }

    private static bool HasUtf8Bom(LocalSecureHandle handle)
    {
        using var stream = OpenReadStream(handle);
        stream.Position = 0;
        Span<byte> prefix = stackalloc byte[3];
        return stream.Read(prefix) == 3 && prefix.SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF });
    }

    private static async Task<AgentFileReadResult> ReadRangeAsync(
        FileStream stream,
        string path,
        AgentFileReadRequest request,
        CancellationToken cancellationToken)
    {
        var offset = checked((int)(request.Offset ?? 1));
        var limit = checked((int)(request.Limit ?? FileOperation.DefaultReadLimit));
        var lines = new List<string>(limit);
        var pageBytes = 0;
        var pageBound = false;
        var shortened = false;
        var scan = await HostBoundedLineReader.ScanAsync(
            stream,
            HostFileSystemLimits.MaxRangedReadBytes,
            HostFileSystemLimits.MaxLineCharacters,
            throwOnInvalidBytes: true,
            (lineNumber, line) =>
            {
                if (lineNumber >= offset && lines.Count < limit && !pageBound)
                {
                    var length = Math.Min(line.Length, 2000);
                    if (length < line.Length && length > 0 && char.IsHighSurrogate(line[length - 1])) length--;
                    var selected = length < line.Length ? line[..length] + " [line shortened; use grep]" : line;
                    shortened |= length < line.Length;
                    var bytes = Encoding.UTF8.GetByteCount(selected) + 16;
                    if (pageBytes + bytes > 50 * 1024) { pageBound = true; return; }
                    lines.Add(selected);
                    pageBytes += bytes;
                }
            },
            cancellationToken).ConfigureAwait(false);
        if (scan.ExceededByteLimit || scan.ExceededLineLimit)
        {
            return FileOperation.ReadFailure(
                path,
                AgentFileReadErrorCodes.TooLarge,
                $"Ranged reads support at most {HostFileSystemLimits.MaxRangedReadBytes} bytes and {HostFileSystemLimits.MaxLineCharacters} characters per line.");
        }
        var totalLines = scan.TotalLines;
        if (scan.ContainsNull || scan.InvalidEncoding)
            return FileOperation.ReadFailure(path, AgentFileReadErrorCodes.BinaryFile, "The file is not valid UTF-8 text.");
        if (offset > totalLines && !(offset == 1 && totalLines == 0))
        {
            return FileOperation.ReadFailure(
                path,
                AgentFileReadErrorCodes.RangeOutsideFile,
                $"Line offset {offset} is outside the file's {totalLines} line(s).") with
            {
                TotalLines = totalLines,
            };
        }

        var endLine = lines.Count == 0 ? 0 : offset + lines.Count - 1;
        return FileOperation.ReadResult(path, string.Join('\n', lines), wasTruncated: endLine < totalLines || pageBound || shortened,
            startLine: offset, endLine: endLine, totalLines: totalLines);
    }

    private static string EscapeEntryName(string name)
        => name.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);
}

internal interface ILocalFileWriteFaultInjector
{
    void OnFaultPoint(LocalFileWriteFaultPoint faultPoint);
}

internal enum LocalFileWriteFaultPoint
{
    ContentPrepared,
}
