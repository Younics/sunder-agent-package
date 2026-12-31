using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Sunder.Package.Agent.Shared.Importing;
using Sunder.Package.Agent.Skills.Runtime;
using Sunder.Sdk.Abstractions;

namespace Sunder.Package.Agent.Skills.Services;

public sealed partial class SkillImportService : IDisposable
{
    internal static readonly TimeSpan DefaultGitHubImportTimeout = TimeSpan.FromMinutes(2);
    private readonly SkillStore _store;
    private readonly IGitHubSkillClient _gitHubClient;
    private readonly IPackageContext _packageContext;
    private readonly Action<SkillImportFaultPoint>? _faultInjector;
    private readonly SkillSourceAcquirer _sourceAcquirer;
    private readonly TimeSpan _gitHubImportTimeout;
    private readonly TimeProvider _gitHubImportTimeProvider;
    private readonly PendingImport<PreparedSkillReplacement> _pending = new(
        message => new SkillOwnerOperationException(message), item => SkillImportFileSystem.TryDeleteDirectory(item.StagingRoot));

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public SkillImportService(SkillStore store, IGitHubSkillClient gitHubClient, IPackageContext packageContext)
        : this(store, gitHubClient, packageContext, null, null)
    {
    }

    internal SkillImportService(
        SkillStore store,
        IGitHubSkillClient gitHubClient,
        IPackageContext packageContext,
        Action<SkillImportFaultPoint>? faultInjector)
        : this(store, gitHubClient, packageContext, faultInjector, null)
    {
    }

    internal SkillImportService(
        SkillStore store,
        IGitHubSkillClient gitHubClient,
        IPackageContext packageContext,
        Action<SkillImportFaultPoint>? faultInjector,
        TimeSpan? gitHubImportTimeout,
        TimeProvider? gitHubImportTimeProvider = null)
    {
        if (gitHubImportTimeout is { } timeout && timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(gitHubImportTimeout));
        }
        _store = store;
        _gitHubClient = gitHubClient;
        _packageContext = packageContext;
        _faultInjector = faultInjector;
        _sourceAcquirer = new SkillSourceAcquirer(gitHubClient, packageContext);
        _gitHubImportTimeout = gitHubImportTimeout ?? DefaultGitHubImportTimeout;
        _gitHubImportTimeProvider = gitHubImportTimeProvider ?? TimeProvider.System;
    }

    public Task<InstalledSkillRecord> ImportLocalFolderAsync(string folderPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            throw new SkillOwnerOperationException("Select an existing skill folder.");
        }

        return InstallFromFolderAsync(
            folderPath,
            sourceKind: "local",
            sourceUri: folderPath,
            sourceRef: null,
            resolvedCommitSha: null,
            cancellationToken);
    }

    internal Guid BeginTransfer(CancellationToken token) => _pending.BeginScan(token);

    internal Task<ImportPreview> PreviewTransferAsync(Guid id, string root, CancellationToken token,
        string? rootLabel = null)
    {
        var folders = DiscoverFolders(root, token);
        if (folders.Length == 0)
            throw new SkillOwnerOperationException("Transferred folder does not contain any skill folders with SKILL.md files.");
        return PreviewLocalAsync(id, folders, root, token, rootLabel);
    }

    private static string[] DiscoverFolders(string root, CancellationToken token)
        => File.Exists(Path.Combine(root, "SKILL.md")) ? [root] : FindSkillFolders(root, token);

    internal Task<ImportPreview> PreviewCommonAsync(CancellationToken token)
    {
        var id = _pending.BeginScan(token);
        var folders = new List<string>();
        foreach (var folder in EnumerateCommonSkillRoots().Distinct(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if ((File.GetAttributes(folder) & FileAttributes.Directory) == 0) continue;
            }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            catch (Exception error) when (SkillImportOperationException.IsSourceFailure(error))
            {
                throw new SkillImportOperationException("inspect common skill folder", folder, error);
            }
            folders.AddRange(DiscoverFolders(folder, token));
        }
        return PreviewLocalAsync(id, folders, null, token);
    }

    private Task<ImportPreview> PreviewLocalAsync(Guid id, IReadOnlyList<string> folders, string? transferRoot,
        CancellationToken token, string? rootLabel = null)
        => PrepareBatchAsync(id, async batch =>
        {
            var root = transferRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (var path in folders)
            {
                var relative = Path.GetRelativePath(root, path);
                var source = transferRoot is null ? "~/" + relative : relative == "." ? rootLabel ?? "Selected folder" : relative;
                var staged = await _sourceAcquirer.AcquireLocalAsync(path, token).ConfigureAwait(false);
                await batch.AddAsync(staged, source, transferRoot is null ? path : relative, "local",
                    transferRoot is null ? path : null, null, null, token).ConfigureAwait(false);
            }
        }, token);

    internal async Task<ImportPreview> PreviewGitHubAsync(string githubUrl, CancellationToken token)
    {
        var id = _pending.BeginScan(token);
        try
        {
            return await RunGitHubImportWithDeadlineAsync(deadline =>
                PrepareBatchAsync(id, batch => PrepareGitHubAsync(batch, githubUrl, deadline), deadline), token).ConfigureAwait(false);
        }
        catch (TimeoutException error)
        {
            throw new SkillOwnerOperationException("The GitHub scan timed out. Try again or choose a smaller folder.", error);
        }
    }

    private async Task PrepareGitHubAsync(SkillBatch batch,
        string githubUrl,
        CancellationToken cancellationToken)
    {
        var parsedUrl = ParseGitHubUrl(githubUrl) ?? throw new SkillOwnerOperationException(
            "Enter a GitHub repository, skill folder or SKILL.md URL.");
        try
        {
            var parent = await ResolveGitHubReferenceAsync(parsedUrl, requireSkill: false, cancellationToken).ConfigureAwait(false);
            var files = await _gitHubClient.ListFilesAsync(parent, cancellationToken).ConfigureAwait(false);
            if (files.Any(file => file.RelativePath == "SKILL.md"))
            {
                await StageGitHubAsync(parent, parsedUrl.SourceUri, files).ConfigureAwait(false);
                return;
            }

            var skillRoots = files
                .Where(file => file.RelativePath.EndsWith("/SKILL.md", StringComparison.Ordinal))
                .Select(file => TrimSkillMarkdown(file.RelativePath))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(path => path, StringComparer.Ordinal);
            foreach (var skillRoot in skillRoots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // The complete recursive listing is pinned to parent.CommitSha. Rebase the
                // local paths only; downloads still verify each original repository path.
                var prefix = skillRoot + "/";
                var folder = parent with { FolderPath = CombineGitHubPath(parent.FolderPath, skillRoot), TreeSha = null };
                var children = files.Where(file => file.RelativePath.StartsWith(prefix, StringComparison.Ordinal))
                    .Select(file => file with { RelativePath = file.RelativePath[prefix.Length..] }).ToArray();
                await StageGitHubAsync(folder,
                    $"https://github.com/{folder.Owner}/{folder.Repo}/tree/{folder.Ref}/{folder.FolderPath}", children).ConfigureAwait(false);
            }
            if (batch.Entries.Count == 0)
                throw new SkillOwnerOperationException("The selected GitHub folder does not contain any skills with SKILL.md files.");
        }
        catch (Exception error) when (SkillImportOperationException.IsSourceFailure(error))
        {
            throw new SkillOwnerOperationException("Could not read the GitHub folder. Check the URL and repository access.", error);
        }

        async Task StageGitHubAsync(GitHubSkillFolder folder, string url, IReadOnlyList<GitHubSkillFile> files)
        {
            var source = $"GitHub · {folder.Owner}/{folder.Repo}/{folder.FolderPath}".TrimEnd('/');
            var staged = await _sourceAcquirer.AcquireGitHubAsync(folder, cancellationToken, files).ConfigureAwait(false);
            await batch.AddAsync(staged, source, folder.FolderPath, "github", url, folder.Ref,
                folder.CommitSha, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task<InstalledSkillRecord> ImportGitHubFolderAsync(
        string githubUrl,
        CancellationToken cancellationToken = default)
        => RunGitHubImportWithDeadlineAsync(
            token => ImportGitHubFolderCoreAsync(githubUrl, token),
            cancellationToken);

    private async Task<InstalledSkillRecord> ImportGitHubFolderCoreAsync(
        string githubUrl,
        CancellationToken cancellationToken)
    {
        var parsedUrl = ParseGitHubUrl(githubUrl) ?? throw new InvalidOperationException("Enter a GitHub tree/blob/raw URL that points to a skill folder or SKILL.md.");
        var reference = await ResolveGitHubReferenceAsync(parsedUrl, requireSkill: true, cancellationToken);
        using var staged = await _sourceAcquirer.AcquireGitHubAsync(reference, cancellationToken).ConfigureAwait(false);
        return await InstallStagedAsync(
                staged,
                reference.FolderPath,
                sourceKind: "github",
                sourceUri: parsedUrl.SourceUri,
                sourceRef: reference.Ref,
                resolvedCommitSha: reference.CommitSha,
                cancellationToken).ConfigureAwait(false);
    }

    private async Task<T> RunGitHubImportWithDeadlineAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        using var timer = new CancellationTokenSource(_gitHubImportTimeout, _gitHubImportTimeProvider);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        try
        {
            return await operation(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"GitHub skill import exceeded the {_gitHubImportTimeout.TotalSeconds:0.###}-second deadline.");
        }
    }

    public Task<InstalledSkillRecord> ImportStackFolderAsync(string folderPath, CancellationToken cancellationToken = default)
        => InstallFromFolderAsync(
            folderPath,
            sourceKind: "stack",
            sourceUri: null,
            sourceRef: null,
            resolvedCommitSha: null,
            cancellationToken);

    private async Task<InstalledSkillRecord> InstallFromFolderAsync(
        string folderPath,
        string sourceKind,
        string? sourceUri,
        string? sourceRef,
        string? resolvedCommitSha,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var staged = await _sourceAcquirer.AcquireLocalAsync(folderPath, cancellationToken).ConfigureAwait(false);
        return await InstallStagedAsync(
            staged,
            folderPath,
            sourceKind,
            sourceUri,
            sourceRef,
            resolvedCommitSha,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<ImportPreview> PrepareBatchAsync(Guid id, Func<SkillBatch, Task> stage, CancellationToken token)
    {
        var batch = new SkillBatch(this);
        try
        {
            await stage(batch).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return _pending.Publish(id, batch.Entries);
        }
        catch
        {
            foreach (var entry in batch.Entries) SkillImportFileSystem.TryDeleteDirectory(entry.Value.StagingRoot);
            throw;
        }
    }

    private sealed class SkillBatch(SkillImportService owner)
    {
        internal List<(ImportCandidate Item, PreparedSkillReplacement Value)> Entries { get; } = [];
        private readonly Dictionary<string, InstalledSkillRecord> _installed =
            owner._store.ListSkills().ToDictionary(skill => skill.SkillId, StringComparer.OrdinalIgnoreCase);
        private long _totalBytes;
        private int _fileCount;

        internal async Task AddAsync(StagedSkillSource staged, string source, string identity, string kind,
            string? uri, string? sourceRef, string? commit, CancellationToken token)
        {
            try
            {
                _totalBytes += staged.TotalBytes;
                _fileCount += staged.FileCount;
                if (_totalBytes > SkillSourceAcquirer.Limits.MaxTotalBytes || _fileCount > SkillSourceAcquirer.Limits.MaxFiles)
                    throw new SkillOwnerOperationException("The scan exceeds 2,048 files or 50 MiB. Select a smaller folder.");
                var item = await owner.PrepareReplacementAsync(staged, identity, kind, uri, sourceRef, commit, token, _installed).ConfigureAwait(false);
                var name = SkillStore.ResolveDisplayName(item.Record);
                Entries.Add((new(item.Record.SkillId, name.Length > 256 ? item.Record.SkillId : name, source,
                    item.ExpectedUpdate.HasValue), item));
            }
            catch
            {
                staged.Dispose();
                throw;
            }
        }
    }

    internal Task<IReadOnlyList<InstalledSkillRecord>> ApplyImportAsync(Guid id, IReadOnlyList<int> indexes, CancellationToken token)
        => _pending.ApplyAsync(id, indexes, async (selected, _) =>
        {
            foreach (var item in selected)
                if (await SkillContentHasher.ComputeAsync(item.StagingRoot, token).ConfigureAwait(false) != item.Record.ContentHash)
                    throw new SkillOwnerOperationException("A staged skill changed. Scan again.");
            token.ThrowIfCancellationRequested();
            return new SkillBatchReplacementCommitter(_store, _faultInjector).Commit(selected, reviewed: true, token);
        }, token);

    internal void DiscardImport(Guid id) => _pending.Discard(id);
    public void Dispose() => _pending.Dispose();

    private async Task<InstalledSkillRecord> InstallStagedAsync(
        StagedSkillSource staged,
        string identityPath,
        string sourceKind,
        string? sourceUri,
        string? sourceRef,
        string? resolvedCommitSha,
        CancellationToken cancellationToken)
    {
        var replacement = await PrepareReplacementAsync(
            staged,
            identityPath,
            sourceKind,
            sourceUri,
            sourceRef,
            resolvedCommitSha,
            cancellationToken).ConfigureAwait(false);
        return new SkillBatchReplacementCommitter(_store, _faultInjector).Commit([replacement]).Single();
    }

    private async Task<PreparedSkillReplacement> PrepareReplacementAsync(
        StagedSkillSource staged,
        string identityPath,
        string sourceKind,
        string? sourceUri,
        string? sourceRef,
        string? resolvedCommitSha,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, InstalledSkillRecord>? installed = null)
    {
        var parsed = await SkillManifestReader.ReadAsync(staged.RootPath, cancellationToken).ConfigureAwait(false);
        var skillId = ResolveSkillId(parsed.Name, identityPath, parsed.RawContent);
        var relativeRoot = string.Concat(SkillConstants.SkillsRelativeRoot, "/", skillId);
        var targetRoot = _packageContext.Storage.RoleLocalWorkspace.GetLocalPath(relativeRoot);
        var contentHash = await SkillContentHasher.ComputeAsync(staged.RootPath, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var now = DateTimeOffset.UtcNow;
        var existing = installed is null ? _store.GetSkill(skillId) : installed.GetValueOrDefault(skillId);
        var record = new InstalledSkillRecord(
            skillId,
            relativeRoot,
            parsed.Name,
            parsed.Description,
            parsed.Version,
            parsed.Author,
            sourceKind,
            sourceUri,
            sourceRef,
            resolvedCommitSha,
            contentHash,
            existing?.InstalledAtUtc ?? now,
            now,
            parsed.Metadata,
            staged.Warnings);
        cancellationToken.ThrowIfCancellationRequested();
        return new PreparedSkillReplacement(staged.RootPath, targetRoot, record, existing?.UpdatedAtUtc);
    }

    private static string ResolveSkillId(string? name, string folderPath, string rawContent)
    {
        var slug = Slugify(name) ?? Slugify(Path.GetFileName(Path.TrimEndingDirectorySeparator(folderPath)));
        if (!string.IsNullOrWhiteSpace(slug))
        {
            return slug;
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(rawContent));
        return "skill-" + Convert.ToHexStringLower(hash.AsSpan(0, 6));
    }

    private static string? Slugify(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = SkillIdInvalidCharactersRegex().Replace(value.Trim().ToLowerInvariant(), "-").Trim('-');
        normalized = ConsecutiveHyphenRegex().Replace(normalized, "-");
        if (normalized.Length > 64) normalized = normalized[..64].TrimEnd('-');
        // A transferred root has the relative path "." and no App-side folder name.
        return normalized is "" or "." or ".." ? null : normalized;
    }

    private static string NormalizeGitHubPath(string path)
        => path.Trim().Trim('/');

    private static string CombineGitHubPath(string left, string right)
    {
        left = NormalizeGitHubPath(left);
        right = NormalizeGitHubPath(right);
        return string.IsNullOrWhiteSpace(left) ? right : string.IsNullOrWhiteSpace(right) ? left : left + "/" + right;
    }

    private static string[] FindSkillFolders(string rootPath, CancellationToken cancellationToken)
    {
        try
        {
            return BoundedImportIO.ValidateTree(rootPath, SkillSourceAcquirer.Limits, cancellationToken)
                .Where(file => string.Equals(Path.GetFileName(file.RelativePath), "SKILL.md", StringComparison.Ordinal)
                               && !file.RelativePath.Split('/').Any(segment => segment is ".git" or ".svn" or ".hg"))
                .Select(file => Path.GetDirectoryName(file.SourcePath)!)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(path => path, StringComparer.Ordinal).ToArray();
        }
        catch (Exception error) when (SkillImportOperationException.IsSourceFailure(error))
        {
            throw new SkillImportOperationException("discover skills", rootPath, error);
        }
    }

    private static IEnumerable<string> EnumerateCommonSkillRoots()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
        {
            yield break;
        }

        yield return Path.Combine(home, ".agents", "skills");
        yield return Path.Combine(home, ".config", "opencode", "skills");
        yield return Path.Combine(home, ".claude", "skills");
        yield return Path.Combine(home, "Library", "Application Support", "Claude", "skills");
    }

    private async Task<GitHubSkillFolder> ResolveGitHubReferenceAsync(
        ParsedGitHubSkillUrl parsedUrl, bool requireSkill, CancellationToken cancellationToken)
    {
        var segments = parsedUrl.RefAndPathSegments;
        if (segments.Length == 0)
        {
            var defaultBranch = await _gitHubClient.TryGetDefaultBranchAsync(parsedUrl.Owner, parsedUrl.Repo, cancellationToken).ConfigureAwait(false)
                                ?? throw new SkillOwnerOperationException("Could not determine the GitHub repository default branch.");
            segments = [defaultBranch];
        }

        foreach (var refSegmentCount in EnumerateRefSegmentCounts(segments))
        {
            var refName = string.Join('/', segments.Take(refSegmentCount));
            var folderPath = TrimSkillMarkdown(string.Join('/', segments.Skip(refSegmentCount)));
            var request = new GitHubSkillFolderRequest(parsedUrl.Owner, parsedUrl.Repo, refName, folderPath);
            var folder = requireSkill
                ? await _gitHubClient.TryGetSkillFolderAsync(request, cancellationToken).ConfigureAwait(false)
                : await _gitHubClient.TryGetFolderAsync(request, cancellationToken).ConfigureAwait(false);
            if (folder is not null)
            {
                return folder;
            }
        }

        throw new SkillOwnerOperationException(requireSkill
            ? "The selected GitHub folder does not contain a root SKILL.md file."
            : "The selected GitHub folder could not be read.");
    }

    private static IEnumerable<int> EnumerateRefSegmentCounts(string[] segments)
    {
        if (GitShaRegex().IsMatch(segments[0]))
        {
            yield return 1;
            yield break;
        }

        for (var refSegmentCount = segments.Length; refSegmentCount >= 1; refSegmentCount--)
        {
            yield return refSegmentCount;
        }
    }

    internal static string? PublicSourceUri(InstalledSkillRecord skill)
        => skill is { SourceKind: "github", SourceUri: { } url } ? ParseGitHubUrl(url)?.SourceUri : null;

    private static ParsedGitHubSkillUrl? ParseGitHubUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0
            || uri.Scheme is not ("http" or "https") || !uri.IsDefaultPort)
        {
            return null;
        }

        // The source can later be shared through a stack. Never persist signed
        // query parameters or fragments from a copied download link.
        var sourceUri = uri.GetLeftPart(UriPartial.Path);
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (string.Equals(uri.Host, "raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            && segments.Length >= 4)
        {
            if (segments.Length >= 6
                && string.Equals(segments[2], "refs", StringComparison.Ordinal)
                && segments[3] is "heads" or "tags")
            {
                return new ParsedGitHubSkillUrl(segments[0], segments[1], segments[4..], sourceUri);
            }

            return new ParsedGitHubSkillUrl(segments[0], segments[1], segments[2..], sourceUri);
        }

        if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) || segments.Length < 2)
        {
            return null;
        }

        if (segments.Length == 2)
        {
            return new ParsedGitHubSkillUrl(segments[0], segments[1], [], sourceUri);
        }

        if (segments.Length < 4)
        {
            return null;
        }

        if (segments[2] is not ("tree" or "blob"))
        {
            return null;
        }

        return new ParsedGitHubSkillUrl(segments[0], segments[1], segments[3..], sourceUri);
    }

    private static string TrimSkillMarkdown(string path)
        => path.EndsWith("/SKILL.md", StringComparison.OrdinalIgnoreCase)
            ? path[..^"/SKILL.md".Length]
            : string.Equals(path, "SKILL.md", StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : path;

    [GeneratedRegex("[^a-z0-9._-]+")]
    private static partial Regex SkillIdInvalidCharactersRegex();

    [GeneratedRegex("-+")]
    private static partial Regex ConsecutiveHyphenRegex();

    [GeneratedRegex("^[a-fA-F0-9]{40}$")]
    private static partial Regex GitShaRegex();

    private sealed record ParsedGitHubSkillUrl(string Owner, string Repo, string[] RefAndPathSegments, string SourceUri);
}

internal enum SkillImportFaultPoint
{
    AfterBackup,
    AfterStagedMove,
    AfterIndexCommitted,
}
