using System.IO.Compression;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using Sunder.Sdk.Rpc;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Sunder.Package.Agent.Tests;

public sealed partial class AgentSourceArtifactMigrationTests
{
    private readonly ITestOutputHelper _output;

    public AgentSourceArtifactMigrationTests(ITestOutputHelper output) => _output = output;

    [AgentPublicSourceMigrationFact]
    public Task CompleteOwnerArtifact_DerivesConsumerAndProviderLocksFromFreshSourcePayload()
    {
        var repository = BuilderSourceMigrationTests.FindRepository();
        var core = repository; // Fixture root, not a dependency checkout.
        var driver = BuilderSourceMigrationTests.BuildTaskAssembly;
        return VerifyInArtifactDirectory(async root =>
        {
            var cache = Path.Combine(root, "fixture-cache");
            var canonical = await PrepareOwnerArtifact(root, cache);
            var worker = canonical.Directory;
            var selected = File.ReadAllBytes(Path.Combine(worker, "sunder-contracts.lock.json"));
            var owned = File.ReadAllBytes(Path.Combine(worker, "sunder-contracts.owned.json"));
            var archive = Path.Combine(worker, "bin/agent-source.sunderpkg");
            var before = File.ReadAllBytes(archive);
            await PrepareOwnerImports(root, core, driver, archive, cache);
            await VerifySelectedPackageArtifacts(root, core, driver, archive, cache,
                CurrentContractInventory.Packages.Select(package => package.PackageId).ToHashSet(StringComparer.Ordinal));
            // Full acceptance requires every family archive before cross-package
            // probes run. Component selections cannot stand in for this gate.
            VerifyFamilyPolicies(root, repository);
            await VerifyCombinedImports(root, core, driver, archive, cache);
            await VerifyAgentWorkspaceAndPermissionConsumers(root);
            await canonical.Pack();
            Assert.Equal(before, File.ReadAllBytes(archive));
            Assert.Equal(selected, File.ReadAllBytes(Path.Combine(worker, "sunder-contracts.lock.json")));
            Assert.Equal(owned, File.ReadAllBytes(Path.Combine(worker, "sunder-contracts.owned.json")));
            Assert.True(Directory.Exists(Path.Combine(worker, "bin", CanonicalPackageRoles.Configuration, "net11.0/sunder-dev")));
            RetainArtifactEvidence(root);
        }, RetainArtifactAttempt);
    }

    [Fact]
    public async Task ArtifactDirectory_PreservesVerificationAndRetentionErrorsWhenCleanupFails()
    {
        var verification = new InvalidOperationException("Probe failed.");
        var retention = new IOException("Could not retain evidence.");
        var error = await Assert.ThrowsAsync<AggregateException>(() => VerifyInArtifactDirectory(
            _ => Task.FromException(verification),
            (root, completed) =>
            {
                Assert.False(completed);
                Directory.Delete(root); // Make the subsequent cleanup fail on every platform.
                throw retention;
            }));
        Assert.Collection(error.InnerExceptions,
            first => Assert.Same(verification, first),
            second => Assert.Same(retention, second),
            third => Assert.IsType<DirectoryNotFoundException>(third));
    }

    private static async Task VerifyInArtifactDirectory(Func<string, Task> verify, Action<string, bool>? retainAttempt = null)
    {
        var root = Directory.CreateTempSubdirectory("sunder-agent-source-artifact-").FullName;
        var errors = new ExceptionAggregator();
        await errors.RunAsync(() => verify(root));
        if (retainAttempt is not null)
        {
            var completed = !errors.HasExceptions;
            errors.Run(() => retainAttempt(root, completed));
        }
        errors.Run(() => Directory.Delete(root, recursive: true));
        if (errors.ToException() is { } failure) ExceptionDispatchInfo.Throw(failure);
    }

    private async Task<CanonicalFamilyBuild> PrepareOwnerArtifact(string root, string cache)
    {
        var canonical = await BuildAndPackCanonicalFamily(root, "Agent", "Worker", cache);
        var worker = canonical.Directory;
        await VerifyGeneratedAppView(worker, "Agent");
        await VerifyOwnerAppRole(worker);
        var archive = Path.Combine(worker, "bin/agent-source.sunderpkg");
        Assert.True(File.Exists(archive));
        VerifyArchive(archive);
        await ProjectCanonicalWorker(worker);
        await VerifyOwnerProcess(root, worker, archive);
        return canonical;
    }

    private static void RetainArtifactEvidence(string root)
    {
        var destination = Environment.GetEnvironmentVariable("SUNDER_AGENT_SOURCE_ARTIFACT_EVIDENCE");
        if (string.IsNullOrWhiteSpace(destination)) return;
        Directory.CreateDirectory(destination);
        var records = new List<object>();
        foreach (var path in Directory.EnumerateFiles(root, "agent-source.sunderpkg", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            using var archive = ZipFile.OpenRead(path);
            using var stream = archive.GetEntry("manifest/sunder-package.json")!.Open();
            using var manifest = JsonDocument.Parse(stream);
            var package = manifest.RootElement;
            var id = package.GetProperty("id").GetString()!;
            var name = id + "." + package.GetProperty("version").GetString() + ".sunderpkg";
            File.Copy(path, Path.Combine(destination, name), overwrite: false);
            using var bytes = File.OpenRead(path);
            records.Add(new { packageId = id, archive = name, size = bytes.Length,
                sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
                bundles = package.GetProperty("contractBundles").Clone(), targets = package.GetProperty("targets").Clone() });
        }
        Assert.Equal(CurrentContractInventory.Packages.Count, records.Count);
        File.WriteAllText(Path.Combine(destination, "source-artifact-evidence.json"),
            JsonSerializer.Serialize(new { schemaVersion = 1, packages = records }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void VerifyArchive(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        using var manifestStream = Assert.Single(archive.Entries, entry => entry.FullName == "manifest/sunder-package.json").Open();
        using var manifest = JsonDocument.Parse(manifestStream);
        var root = manifest.RootElement;
        Assert.Equal("younics.ai.agent", root.GetProperty("id").GetString());
        Assert.Equal(23, root.GetProperty("contractBundles").GetArrayLength());
        Assert.Equal(14, root.GetProperty("provides").GetArrayLength());
        Assert.Contains(root.GetProperty("provides").EnumerateArray(), provider => provider.GetProperty("providerId").GetString() == "agent.questions");
        Assert.Equal(new[]
        {
            "app:younics.ai.agent.agent.profile",
            "app:younics.ai.agent.child.run.executor", "app:younics.ai.agent.owner.runtime",
            "app:younics.ai.agent.runtime.catalog", "app:younics.ai.agent.workspace.editor",
            "runtime:younics.ai.agent.behavior.loop", "runtime:younics.ai.agent.chat.provider",
            "runtime:younics.ai.agent.durable.lifecycle.observer", "runtime:younics.ai.agent.embedding.provider",
            "runtime:younics.ai.agent.execution.commands", "runtime:younics.ai.agent.execution.target", "runtime:younics.ai.agent.permission.surface",
            "runtime:younics.ai.agent.profile.capability.consumer", "runtime:younics.ai.agent.prompt.context.contributor",
            "runtime:younics.ai.agent.run.control", "runtime:younics.ai.agent.runtime.catalog",
            "runtime:younics.ai.agent.selectable.capability.provider", "runtime:younics.ai.agent.session.cleaner",
            "runtime:younics.ai.agent.system.prompt.contributor", "runtime:younics.ai.agent.tool.execution.observed",
            "runtime:younics.ai.agent.tool.source"
        }, root.GetProperty("usesContracts").EnumerateArray()
            .Select(use => use.GetProperty("role").GetString() + ":" + use.GetProperty("contractId").GetString())
            .Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(2, AgentPackageRepositoryInventory.NativeTargets(root).Length);
        Assert.Contains(archive.Entries, entry => entry.FullName.EndsWith("/Sunder.Package.Agent.dll", StringComparison.Ordinal));
        Assert.Contains(archive.Entries, entry => entry.FullName.EndsWith("/Sunder.Package.Agent.App.dll", StringComparison.Ordinal));
        var appAssembly = Assert.Single(archive.Entries, entry => entry.FullName.EndsWith("/Sunder.Package.Agent.App.dll", StringComparison.Ordinal));
        var appDirectory = appAssembly.FullName[..appAssembly.FullName.LastIndexOf('/')];
        Assert.DoesNotContain(archive.Entries, entry => entry.FullName == appDirectory + "/Sunder.Package.Agent.Protocol.dll");
        Assert.DoesNotContain(archive.Entries, entry => entry.FullName.EndsWith("/Sunder.Package.Agent.OwnerProtocol.dll", StringComparison.Ordinal)
            || entry.FullName.EndsWith("/Sunder.Package.Agent.Protocol.dll", StringComparison.Ordinal));
        foreach (var entry in archive.Entries.Where(entry => entry.FullName.EndsWith(".deps.json", StringComparison.Ordinal)))
        {
            using var dependencies = new StreamReader(entry.Open());
            var text = dependencies.ReadToEnd();
            Assert.DoesNotContain("Sunder.Package.Agent.OwnerProtocol", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Sunder.Package.Agent.Protocol", text, StringComparison.Ordinal);
        }
        Assert.Contains(archive.Entries, entry => entry.FullName.Contains("sqlite", StringComparison.OrdinalIgnoreCase) && entry.FullName.EndsWith(OperatingSystem.IsWindows() ? ".dll" : OperatingSystem.IsMacOS() ? ".dylib" : ".so", StringComparison.Ordinal));
        Assert.DoesNotContain(archive.Entries, entry => entry.FullName.EndsWith("/Sunder.Package.Build.dll", StringComparison.Ordinal));
        // Ordinary App composition includes its own managed symbols;
        // Worker publication strips symbols from every runtime payload.
        Assert.DoesNotContain(archive.Entries, entry => entry.FullName.StartsWith("payload/runtime/", StringComparison.Ordinal)
            && (entry.FullName.EndsWith(".pdb", StringComparison.Ordinal) || entry.FullName.EndsWith(".mdb", StringComparison.Ordinal)));
        Assert.All(archive.Entries.Where(entry => entry.FullName.EndsWith(".pdb", StringComparison.Ordinal)), entry =>
            Assert.Equal(appAssembly.FullName[..^4] + ".pdb", entry.FullName));
    }

    private static Task<string> Run(string root, params string[] arguments) => BuilderSourceMigrationTests.Run(root, arguments);

    private static SunderRpcContractDescriptor StackContributorDescriptor()
    {
        var path = Environment.GetEnvironmentVariable("SUNDER_AGENT_SOURCE_PLATFORM_CATALOG");
        Assert.True(File.Exists(path), "Supply the catalog selected by the Agent family.");
        using var document = JsonDocument.Parse(File.ReadAllBytes(path!));
        var record = Assert.Single(document.RootElement.GetProperty("contracts").EnumerateArray(),
            value => value.GetProperty("contractId").GetString() == "sunder.stack.contributor");
        return SunderRpcContractDescriptor.Parse(System.Text.Encoding.UTF8.GetBytes(record.GetProperty("canonicalDescriptor").GetString()!));
    }

    private static string Escape(string value) => System.Security.SecurityElement.Escape(value)!;
}
