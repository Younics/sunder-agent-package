extern alias SkillsApp;
extern alias SkillsWorker;

using SkillAppRuntimeGateway = SkillsApp::Sunder.Package.Agent.Skills.Runtime.SkillAppRuntimeGateway;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using SkillsWorker::Sunder.Package.Agent.Skills.Runtime;
using SkillsWorker::Sunder.Package.Agent.Skills.Services;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Logging;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;
using Sunder.Sdk.Storage;
using Xunit;

namespace Sunder.Package.Agent.Skills.Tests;

public sealed class SkillRuntimeTransferTests
{
    [Fact]
    public async Task LocalFolderImport_TransfersBoundedContentWithoutSendingAppPathToRuntime()
    {
        var root = Path.Combine(Path.GetTempPath(), "sunder-skill-transfer-tests", Guid.NewGuid().ToString("N"));
        var source = Path.Combine(root, "app-source");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "SKILL.md"), "---\nname: Transfer Test\n---\nUse transfer test.");
        await File.WriteAllTextAsync(Path.Combine(source, "resource.txt"), "runtime-readable content");
        try
        {
            var files = new MemoryFileStore();
            var runtimeContext = new TestContext(Path.Combine(root, "runtime"), files);
            var store = new SkillStore(runtimeContext);
            var importer = new SkillImportService(store, new UnusedGitHubClient(), runtimeContext);
            var handler = new SkillRuntimeHandler(store, importer, runtimeContext);
            var client = new HandlerRuntimeClient(handler);
            var appContext = new TestContext(Path.Combine(root, "app"), files);
            using var gateway = new SkillAppRuntimeGateway(client, appContext);

            // A second transfer finishes while the first is still reading its manifest.
            SkillsApp::Sunder.Package.Agent.Shared.Importing.ImportPreview? preview = null;
            files.OnNextRead = async () => preview = await gateway.PreviewLocalAsync(source);
            await AssertOwnerOperationFailedAsync(() => gateway.PreviewLocalAsync(source));
            Assert.NotNull(preview);
            Assert.Equal("Transfer Test", Assert.Single(preview.Items).Name);
            Assert.DoesNotContain(source, JsonSerializer.Serialize(preview), StringComparison.Ordinal);
            Assert.Empty(store.ListSkills());
            Assert.Empty(files.Paths);
            await File.WriteAllTextAsync(Path.Combine(source, "resource.txt"), "changed since review");
            var imported = await gateway.ApplyImportAsync(preview.Id, [0]);
            await AssertOwnerOperationFailedAsync(() => gateway.ApplyImportAsync(preview.Id, [0]));
            Assert.Empty(Directory.EnumerateFileSystemEntries(store.ImportStagingRootPath));

            var skill = Assert.Single(imported);
            Assert.Null(skill.SourceUri);
            var stored = Assert.Single(store.ListSkills());
            Assert.Equal(JsonSerializer.Serialize(stored), JsonSerializer.Serialize(skill));
            Assert.Equal("runtime-readable content", await File.ReadAllTextAsync(Path.Combine(store.GetSkillRootPath(stored), "resource.txt")));
            Assert.NotNull(client.LastTransferId);
            Assert.NotEqual(source, client.LastTransferId);
            Assert.Matches("^[0-9a-f]{32}$", client.LastTransferId!);
            Assert.Empty(files.Paths);

            // The transfer root has no folder name on the Worker. A plain
            // SKILL.md must still have a stable identity across transfers.
            await File.WriteAllTextAsync(Path.Combine(source, "SKILL.md"), "# Skill without front matter");
            var unnamed = await gateway.PreviewLocalAsync(source);
            var key = Assert.Single(unnamed.Items).Key;
            Assert.Matches("^skill-[0-9a-f]{12}$", key);
            Assert.Equal(key, Assert.Single(await gateway.ApplyImportAsync(unnamed.Id, [0])).SkillId);
            var repeated = await gateway.PreviewLocalAsync(source);
            Assert.Equal(key, Assert.Single(repeated.Items).Key);
            Assert.True(repeated.Items[0].ReplacesExisting);
            await gateway.DiscardImportAsync(repeated.Id);
            Assert.Empty(Directory.EnumerateFileSystemEntries(store.ImportStagingRootPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PickedFile_ReviewsBytesAndCommitsOnlyTheSelectedSkills(bool zip)
    {
        var root = Directory.CreateTempSubdirectory("sunder-skill-files-").FullName;
        try
        {
            var files = new MemoryFileStore();
            var runtime = new TestContext(Path.Combine(root, "runtime"), files);
            var store = new SkillStore(runtime);
            using var importer = new SkillImportService(store, new UnusedGitHubClient(), runtime);
            var client = new HandlerRuntimeClient(new SkillRuntimeHandler(store, importer, runtime));
            await using var gateway = new SkillAppRuntimeGateway(client, new TestContext(Path.Combine(root, "app"), files));
            using var source = new MemoryStream();
            var markdown = "---\nname: Selected\n---\nSelected bytes."u8.ToArray();
            if (zip)
            {
                using var archive = new ZipArchive(source, ZipArchiveMode.Create, leaveOpen: true);
                using (var first = archive.CreateEntry("one/SKILL.md").Open()) first.Write(markdown);
                using (var resource = archive.CreateEntry("one/notes.txt").Open()) resource.Write("resource"u8);
                using (var second = archive.CreateEntry("two/SKILL.md").Open()) second.Write("---\nname: Other\n---\nUnselected."u8);
            }
            else source.Write(markdown);
            source.Position = 0;
            var name = zip ? "client-location.zip" : "SKILL.md";
            var preview = await gateway.PreviewFileAsync(name, source, default);
            Assert.Equal(zip ? 2 : 1, preview.Items.Count);
            if (!zip) Assert.Equal("SKILL.md", preview.Items[0].Source);
            Assert.DoesNotContain("client-location", JsonSerializer.Serialize(preview), StringComparison.Ordinal);
            Assert.Null(client.LastTransferId);
            Assert.Empty(store.ListSkills());
            Assert.Empty(files.Paths);
            Assert.Empty(Directory.GetFileSystemEntries(runtime.Storage.RoleLocalWorkspace.GetLocalPath("skill-transfer")));
            var index = Array.FindIndex(preview.Items.ToArray(), item => item.Name == "Selected");
            var skill = Assert.Single(await gateway.ApplyImportAsync(preview.Id, [index]));
            Assert.Null(skill.SourceUri);
            var installed = Assert.Single(store.ListSkills());
            Assert.Equal("Selected", installed.Name);
            Assert.Equal(markdown, await File.ReadAllBytesAsync(store.GetSkillMarkdownPath(installed)));
            if (zip) Assert.Equal("resource", await File.ReadAllTextAsync(Path.Combine(store.GetSkillRootPath(installed), "notes.txt")));
            await AssertOwnerOperationFailedAsync(() => gateway.ApplyImportAsync(preview.Id, [index]));
            source.Position = 0;
            var retry = await gateway.PreviewFileAsync(name, source, default);
            Assert.True(retry.Items[index].ReplacesExisting);
            await gateway.DiscardImportAsync(retry.Id);
            Assert.Empty(Directory.GetFileSystemEntries(store.ImportStagingRootPath));

            store.SaveSkill(installed with { SourceUri = root });
            Assert.Null(Assert.Single(await gateway.ListAsync()).SourceUri);
            Assert.Equal(root, Assert.Single(store.ListSkills()).SourceUri);
            store.SaveSkill(installed with { SourceKind = "github", SourceUri = "https://github.com/example/source?private#token" });
            Assert.Equal("https://github.com/example/source", Assert.Single(await gateway.ListAsync()).SourceUri);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("SKILL.md", "text/markdown", 1)]
    [InlineData("archive.ZIP", "application/zip", 8)]
    public async Task PickedFile_BoundsTheReadOnBothSidesAndHidesTheClientFileName(string name, string type, int mib)
    {
        var length = mib * 1024 * 1024;
        var bytes = new byte[length + 100];
        using var stream = new MemoryStream(bytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => SkillFileContent.CreateAsync(name, stream, default));
        Assert.Equal(length + 1, stream.Position);
        await using var tooLarge = SunderContent.FromBytes(bytes, type);
        await Assert.ThrowsAsync<InvalidDataException>(() => SkillFileContent.ReadAsync(tooLarge, default));
        stream.Position = 100;
        await using var file = await SkillFileContent.CreateAsync(name, stream, default);
        Assert.Equal(type, file.MediaType);
        Assert.Equal(mib == 1 ? "SKILL.md" : "skills.zip", file.FileName);
        Assert.Equal(length, (await SkillFileContent.ReadAsync(file, default)).Length);
        stream.Position = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => SkillFileContent.CreateAsync("notes.md", stream, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SkillFileContent.CreateAsync(name, stream, new(true)));
        Assert.Equal(0, stream.Position);
    }

    [Theory]
    [InlineData("oversized")]
    [InlineData("symlink")]
    [InlineData("alternate-data-stream")]
    [InlineData("parent")]
    public async Task RuntimeTransfer_RejectsUnsafeOrOversizedArchiveBeforeImport(string adversary)
    {
        var root = Path.Combine(Path.GetTempPath(), "sunder-skill-transfer-adversarial-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var files = new MemoryFileStore();
            var runtimeRoot = Path.Combine(root, "runtime");
            var runtimeContext = new TestContext(runtimeRoot, files);
            var store = new SkillStore(runtimeContext);
            var importer = new SkillImportService(store, new UnusedGitHubClient(), runtimeContext);
            var handler = new SkillRuntimeHandler(store, importer, runtimeContext);
            var transferId = Guid.NewGuid().ToString("N");
            var archive = CreateAdversarialArchive(adversary);
            var transferRoot = $"skill-import-transfers/{transferId}";
            await files.WriteAsync($"{transferRoot}/chunks/0000.bin", archive);
            await files.WriteAsync(
                $"{transferRoot}/manifest.json",
                JsonSerializer.SerializeToUtf8Bytes(new SkillTransferManifest(
                    1,
                    archive.LongLength,
                    Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant())));

            await AssertOwnerOperationFailedAsync(() => handler.PreviewTransferAsync(transferId).AsTask());
            await using var file = SunderContent.FromBytes(archive, "application/zip");
            await AssertOwnerOperationFailedAsync(() => handler.PreviewFileAsync(file).AsTask());
            Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(runtimeRoot, "skill-transfer")));

            Assert.Empty(store.ListSkills());
            Assert.Empty(files.Paths);
            Assert.False(Directory.Exists(Path.Combine(runtimeRoot, "skill-transfer", transferId)));
            Assert.False(File.Exists(Path.Combine(runtimeRoot, "skill-transfer", transferId + ".zip")));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task PickedFile_InvalidContentFailsBeforeReviewAndCleansStaging()
    {
        var root = Directory.CreateTempSubdirectory("sunder-invalid-skill-").FullName;
        try
        {
            var files = new MemoryFileStore();
            var runtime = new TestContext(root, files);
            var store = new SkillStore(runtime);
            using var importer = new SkillImportService(store, new UnusedGitHubClient(), runtime);
            var handler = new SkillRuntimeHandler(store, importer, runtime);
            foreach (var type in new[] { "application/zip", "application/octet-stream", "text/markdown" })
            {
                await using var file = SunderContent.FromBytes(new byte[] { 0xff, 0xff }, type, "untrusted.bin");
                var failure = await Assert.ThrowsAsync<SunderRpcException>(() => handler.PreviewFileAsync(file).AsTask());
                Assert.Equal("skills.owner.operation-failed", failure.Error.Code);
                Assert.DoesNotContain(root, failure.Error.Message, StringComparison.Ordinal);
                Assert.DoesNotContain("untrusted.bin", failure.Error.Message, StringComparison.Ordinal);
            }
            Assert.Empty(store.ListSkills());
            Assert.Empty(files.Paths);
            Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(root, "skill-transfer")));
            Assert.Empty(Directory.GetFileSystemEntries(store.ImportStagingRootPath));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("{not-json")]
    [InlineData("{\"ChunkCount\":1,\"TotalBytes\":1,\"Sha256\":null}")]
    public async Task RuntimeTransfer_RejectsMalformedManifestAndCleansUploads(string manifestJson)
    {
        var root = Path.Combine(Path.GetTempPath(), "sunder-skill-transfer-manifest-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var files = new MemoryFileStore();
            var runtimeContext = new TestContext(root, files);
            var handler = new SkillRuntimeHandler(
                new SkillStore(runtimeContext),
                new SkillImportService(new SkillStore(runtimeContext), new UnusedGitHubClient(), runtimeContext),
                runtimeContext);
            var transferId = Guid.NewGuid().ToString("N");
            var transferRoot = $"skill-import-transfers/{transferId}";
            await files.WriteAsync($"{transferRoot}/chunks/0000.bin", new byte[] { 1 });
            await files.WriteAsync($"{transferRoot}/manifest.json", System.Text.Encoding.UTF8.GetBytes(manifestJson));

            await AssertOwnerOperationFailedAsync(() => handler.PreviewTransferAsync(transferId).AsTask());

            Assert.Empty(files.Paths);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AppTransfer_AmbiguousChunkWriteIsStillCleanedUp()
    {
        var root = Path.Combine(Path.GetTempPath(), "sunder-skill-transfer-cleanup-tests", Guid.NewGuid().ToString("N"));
        var source = Path.Combine(root, "source");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "SKILL.md"), "---\nname: Cleanup Test\n---\n# Cleanup");
        try
        {
            var files = new MemoryFileStore { FailAfterWriteCall = 1 };
            var runtimeContext = new TestContext(Path.Combine(root, "runtime"), files);
            var handler = new SkillRuntimeHandler(
                new SkillStore(runtimeContext),
                new SkillImportService(new SkillStore(runtimeContext), new UnusedGitHubClient(), runtimeContext),
                runtimeContext);
            using var gateway = new SkillAppRuntimeGateway(
                new HandlerRuntimeClient(handler),
                new TestContext(Path.Combine(root, "app"), files));

            await Assert.ThrowsAsync<IOException>(() => gateway.PreviewLocalAsync(source));

            Assert.Empty(files.Paths);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AppStartup_ReplaysOrphanedTransferCleanupMarker()
    {
        var root = Path.Combine(Path.GetTempPath(), "sunder-skill-transfer-orphan-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var transferId = Guid.NewGuid().ToString("N");
            var transferRoot = $"skill-import-transfers/{transferId}";
            var files = new MemoryFileStore();
            var state = new MemoryStateStore();
            var appContext = new TestContext(Path.Combine(root, "app"), files, state);
            await files.WriteAsync($"{transferRoot}/chunks/0000.bin", new byte[] { 1, 2, 3 });
            await files.WriteAsync($"{transferRoot}/manifest.json", new byte[] { 4, 5, 6 });
            await state.SetValueAsync(SkillAppRuntimeGateway.TransferCleanupKey(transferId), "pending");
            var archive = appContext.Storage.RoleLocalWorkspace.GetLocalPath($"skill-transfer/{transferId}.zip");
            Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
            await File.WriteAllBytesAsync(archive, new byte[] { 7, 8, 9 });

            using var gateway = new SkillAppRuntimeGateway(
                new HandlerRuntimeClient(new SkillRuntimeHandler(
                    new SkillStore(appContext),
                    new SkillImportService(new SkillStore(appContext), new UnusedGitHubClient(), appContext),
                    appContext)),
                appContext);
            Assert.True(File.Exists(archive));
            Assert.Throws<OperationCanceledException>(() => gateway.Start(new CancellationToken(canceled: true)));
            Assert.True(File.Exists(archive));
            gateway.Start(CancellationToken.None);
            await gateway.PendingTransferCleanup.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Empty(files.Paths);
            Assert.False(File.Exists(archive));
            Assert.False(await state.ContainsKeyAsync(SkillAppRuntimeGateway.TransferCleanupKey(transferId)));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task RuntimeStartupCleansOrphanedTransferStaging()
    {
        var root = Path.Combine(Path.GetTempPath(), "sunder-skill-runtime-orphan-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var transferId = Guid.NewGuid().ToString("N");
            var stagingParent = Path.Combine(root, "skill-transfer");
            var abandonedReview = Path.Combine(root, "skill-import", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(abandonedReview);
            await File.WriteAllTextAsync(Path.Combine(abandonedReview, "SKILL.md"), "unconfirmed");
            var staging = Path.Combine(stagingParent, transferId);
            var archive = Path.Combine(stagingParent, transferId + ".zip");
            var unrelated = Path.Combine(stagingParent, "keep.txt");
            Directory.CreateDirectory(staging);
            await File.WriteAllTextAsync(Path.Combine(staging, "partial.txt"), "partial");
            await File.WriteAllTextAsync(archive, "partial archive");
            await File.WriteAllTextAsync(unrelated, "unrelated");
            var context = new TestContext(root, new MemoryFileStore());
            var store = new SkillStore(context);

            var handler = new SkillRuntimeHandler(
                store,
                new SkillImportService(store, new UnusedGitHubClient(), context),
                context);
            await handler.OrphanedTransferCleanup.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.False(Directory.Exists(abandonedReview));
            Assert.False(Directory.Exists(staging));
            Assert.False(File.Exists(archive));
            Assert.True(File.Exists(unrelated));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static byte[] CreateAdversarialArchive(string adversary)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry(adversary switch
            {
                "symlink" => "linked",
                "alternate-data-stream" => "resource.txt:payload",
                "parent" => "../escape",
                _ => "large.bin",
            });
            if (adversary == "symlink")
            {
                entry.ExternalAttributes = unchecked((int)(0xa000u << 16));
                using var writer = new StreamWriter(entry.Open());
                writer.Write("outside");
            }
            else if (adversary is "alternate-data-stream" or "parent")
            {
                using var writer = new StreamWriter(entry.Open());
                writer.Write("hidden payload");
            }
            else
            {
                using var stream = entry.Open();
                var block = new byte[64 * 1024];
                var remaining = 10 * 1024 * 1024 + 1;
                while (remaining > 0)
                {
                    var count = Math.Min(block.Length, remaining);
                    stream.Write(block, 0, count);
                    remaining -= count;
                }
            }
        }
        return output.ToArray();
    }

    private static async Task AssertOwnerOperationFailedAsync(Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<SunderRpcException>(action);
        Assert.Equal("skills.owner.operation-failed", error.Error.Code);
    }

    private sealed class HandlerRuntimeClient(SkillRuntimeHandler handler) : SkillsApp::Sunder.Generated.Packages.Younics_Ai_Agent_Skills_Services.ISkillsManagementService
    {
        public string? LastTransferId { get; private set; }
        public ValueTask<SunderContent> QueryAsync(CancellationToken cancellationToken = default)
            => handler.QueryAsync(cancellationToken);
        public ValueTask<SunderContent> PreviewGitHubAsync(string url, CancellationToken cancellationToken = default)
            => handler.PreviewGitHubAsync(url, cancellationToken);
        public ValueTask<SunderContent> PreviewCommonAsync(CancellationToken cancellationToken = default)
            => handler.PreviewCommonAsync(cancellationToken);
        public ValueTask<SunderContent> PreviewFileAsync(SunderContent file, CancellationToken cancellationToken = default)
            => handler.PreviewFileAsync(file, cancellationToken);
        public ValueTask<SunderContent> ApplyImportAsync(Guid id, IReadOnlyList<int> indexes, CancellationToken cancellationToken = default)
            => handler.ApplyImportAsync(id, indexes, cancellationToken);
        public ValueTask DiscardImportAsync(Guid id, CancellationToken cancellationToken = default)
            => handler.DiscardImportAsync(id, cancellationToken);
        public ValueTask<SunderContent> PreviewTransferAsync(string transferId, CancellationToken cancellationToken = default)
        {
            LastTransferId = transferId;
            return handler.PreviewTransferAsync(transferId, cancellationToken);
        }
        public ValueTask DeleteAsync(string skillId, CancellationToken cancellationToken = default)
            => handler.DeleteAsync(skillId, cancellationToken);
        public IAsyncEnumerable<long> ChangesAsync(CancellationToken cancellationToken = default)
            => handler.ChangesAsync(cancellationToken);
    }

    internal sealed class TestContext(
        string root,
        IPackageFileStore files,
        IPackageKeyValueStore? state = null) : IPackageContext
    {
        public string PackageId => "younics.ai.agent.skills";
        public string Version => "1.0.0";
        public string ContentRootPath => AppContext.BaseDirectory;
        public IPackageStorageContext Storage { get; } = new TestStorage(
            root,
            files,
            state ?? new MemoryStateStore());
        public IPackageSettings Settings { get; } = new EmptySettings();
        public IPackageSecrets Secrets { get; } = new EmptySecrets();
        public IPackageLogging Logging => NullPackageLogging.Instance;
    }

    private sealed class TestStorage(
        string root,
        IPackageFileStore files,
        IPackageKeyValueStore state) : IPackageStorageContext
    {
        public IPackageFileStore Files { get; } = files;
        public IPackageKeyValueStore State { get; } = state;
        public IPackageRoleLocalWorkspace RoleLocalWorkspace { get; } = new TestWorkspace(root);
    }

    private sealed class TestWorkspace : IPackageRoleLocalWorkspace
    {
        public TestWorkspace(string root) { WorkspaceRootPath = root; Directory.CreateDirectory(root); }
        public string WorkspaceRootPath { get; }
        public string GetLocalPath(string relativePath) => Path.Combine(WorkspaceRootPath, relativePath.Replace('/', Path.DirectorySeparatorChar));
    }

    private sealed class MemoryFileStore : IPackageFileStore
    {
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
        private int _writeCount;
        public int? FailAfterWriteCall { get; init; }
        public IReadOnlyCollection<string> Paths => _files.Keys;
        public Func<Task>? OnNextRead { get; set; }
        public async Task<byte[]?> ReadAsync(string relativePath, CancellationToken cancellationToken = default)
        {
            ValidatePath(relativePath);
            if (OnNextRead is { } next)
            {
                OnNextRead = null;
                await next();
            }
            return _files.TryGetValue(relativePath, out var value) ? value.ToArray() : null;
        }
        public Task WriteAsync(string relativePath, ReadOnlyMemory<byte> contents, CancellationToken cancellationToken = default)
        {
            ValidatePath(relativePath);
            if (!PackageStorageValidation.IsValidFileLength(contents.Length)) throw new ArgumentException("Invalid test file length.", nameof(contents));
            _files[relativePath] = contents.ToArray();
            if (Interlocked.Increment(ref _writeCount) == FailAfterWriteCall)
            {
                throw new IOException("Injected ambiguous transfer upload failure.");
            }
            return Task.CompletedTask;
        }
        public Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default)
        {
            ValidatePath(relativePath);
            _files.Remove(relativePath);
            return Task.CompletedTask;
        }
    }

    private sealed class MemoryStateStore : IPackageKeyValueStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public Task<string?> GetValueAsync(string key, CancellationToken cancellationToken = default) { ValidateKey(key); return Task.FromResult(_values.GetValueOrDefault(key)); }
        public Task SetValueAsync(string key, string value, CancellationToken cancellationToken = default) { ValidateKey(key); ValidateValue(value); _values[key] = value; return Task.CompletedTask; }
        public Task<bool> ContainsKeyAsync(string key, CancellationToken cancellationToken = default) { ValidateKey(key); return Task.FromResult(_values.ContainsKey(key)); }
        public Task DeleteValueAsync(string key, CancellationToken cancellationToken = default) { ValidateKey(key); _values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> ListKeysAsync(string? prefix = null, CancellationToken cancellationToken = default)
        {
            ValidatePrefix(prefix);
            return Task.FromResult<IReadOnlyList<string>>(_values.Keys
                .Where(key => prefix is null || key.StartsWith(prefix, StringComparison.Ordinal))
                .Order(StringComparer.Ordinal)
                .ToArray());
        }
    }

    private sealed class EmptySettings : IPackageSettings
    {
        public Task<string?> GetValueAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<string?> GetStoredValueAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task SetValueAsync(string key, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteValueAsync(string key, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class EmptySecrets : IPackageSecrets
    {
        public Task<string?> GetSecretAsync(string key, CancellationToken cancellationToken = default) { ValidateKey(key); return Task.FromResult<string?>(null); }
        public Task SetSecretAsync(string key, string value, CancellationToken cancellationToken = default) { ValidateKey(key); ValidateValue(value); return Task.CompletedTask; }
        public Task DeleteSecretAsync(string key, CancellationToken cancellationToken = default) { ValidateKey(key); return Task.CompletedTask; }
    }

    internal sealed class UnusedGitHubClient : IGitHubSkillClient
    {
        public Task<string?> TryGetDefaultBranchAsync(string owner, string repo, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<GitHubSkillFolder?> TryGetFolderAsync(GitHubSkillFolderRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<GitHubSkillFolder?> TryGetSkillFolderAsync(GitHubSkillFolderRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<GitHubSkillFile>> ListFilesAsync(GitHubSkillFolder folder, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<byte[]> ReadFileAsync(GitHubSkillFolder folder, GitHubSkillFile file, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static void ValidateKey(string? key)
    {
        if (!PackageStorageValidation.IsValidKey(key)) throw new ArgumentException("Invalid test storage key.", nameof(key));
    }

    private static void ValidatePrefix(string? prefix)
    {
        if (prefix is not null && prefix.Length != 0 && !PackageStorageValidation.IsValidKey(prefix)) throw new ArgumentException("Invalid test storage prefix.", nameof(prefix));
    }

    private static void ValidateValue(string? value)
    {
        if (!PackageStorageValidation.IsValidValue(value)) throw new ArgumentException("Invalid test storage value.", nameof(value));
    }

    private static void ValidatePath(string? path)
    {
        if (!PackageStorageValidation.IsValidRelativePath(path)) throw new ArgumentException("Invalid test storage path.", nameof(path));
    }
}
