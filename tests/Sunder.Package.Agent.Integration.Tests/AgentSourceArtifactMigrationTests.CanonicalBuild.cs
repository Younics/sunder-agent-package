using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Sunder.Package.Format;
using Xunit;
using Xunit.Abstractions;

namespace Sunder.Package.Agent.Tests;

public sealed partial class AgentSourceArtifactMigrationTests
{
    // Exercise the actual authored root. The fixture receives copies of its role
    // outputs for collectible probes, never a reconstructed project/owned baseline.
    private async Task<CanonicalFamilyBuild> BuildAndPackCanonicalFamily(
        string root, string family, string fixtureDirectory, string cache, string? ownerArchive = null)
    {
        var repository = BuilderSourceMigrationTests.FindRepository();
        var name = family == "Agent" ? "Sunder.Package.Agent" : "Sunder.Package.Agent." + family;
        var source = Path.Combine(repository, "src", name);
        var project = Path.Combine(source, name + ".csproj");
        Assert.True(File.Exists(project), $"The canonical {family} package root is required: {project}");
        var authored = XDocument.Load(project);
        Assert.Empty(authored.Descendants("SunderPackageAppProject"));
        Assert.DoesNotContain(authored.Descendants("ProjectReference"), reference =>
            ((string?)reference.Attribute("Include"))?.Replace('\\', '/').Contains("/Protocol/", StringComparison.Ordinal) == true
            || ((string?)reference.Attribute("Include"))?.Contains("OwnerProtocol", StringComparison.Ordinal) == true);

        var catalog = Environment.GetEnvironmentVariable("SUNDER_AGENT_SOURCE_PLATFORM_CATALOG");
        Assert.True(!string.IsNullOrWhiteSpace(catalog) && File.Exists(catalog),
            "Set SUNDER_AGENT_SOURCE_PLATFORM_CATALOG to the exact published catalog selected by the family locks. "
            + "This required-input lane never substitutes another release or a conformance catalog.");
        var fixture = Directory.CreateDirectory(Path.Combine(root, fixtureDirectory)).FullName;
        var evidence = new[] { "sunder-contracts.lock.json", "sunder-contracts.owned.json" }
            .ToDictionary(file => file, file => file == "sunder-contracts.owned.json"
                ? CanonicalPackageRoles.ReadOwnedBaseline(source) : File.ReadAllBytes(Path.Combine(source, file)), StringComparer.Ordinal);
        bool hasImports;
        using (var selection = JsonDocument.Parse(evidence["sunder-contracts.lock.json"]!))
        {
            if (ownerArchive is null) AssertLocalSelection(selection.RootElement);
            hasImports = selection.RootElement.GetProperty("packageArtifacts").EnumerateObject().Any()
                || selection.RootElement.GetProperty("platformImports").EnumerateObject().Any();
        }
        var build = new CanonicalFamilyBuild(project, source, fixture, cache, evidence, _output);
        // Imported props participate in the authored configuration. Raw XML is
        // not authoritative for whether the canonical root is a package project.
        using (var evaluation = JsonDocument.Parse(await build.Run("msbuild",
                   ["-getProperty:SunderPackageProject,SunderPackageFamilyId,OutputType,SunderPackageAppProject,SunderPackageRole,MSBuildProjectFullPath,"
                    + "CopyLocalLockFileAssemblies,RuntimeIdentifiers,SelfContained,UseAppHost,PublishSingleFile,PublishTrimmed,EnableRuntimePackDownload,EnableAppHostPackDownload,AvaloniaUseCompiledBindingsByDefault",
                    "-getItem:PackageReference"])))
        {
            var properties = evaluation.RootElement.GetProperty("Properties");
            Assert.Equal("true", properties.GetProperty("SunderPackageProject").GetString(), ignoreCase: true);
            Assert.Equal(string.Empty, properties.GetProperty("SunderPackageFamilyId").GetString());
            Assert.Equal("Library", properties.GetProperty("OutputType").GetString(), ignoreCase: true);
            Assert.Equal("true", properties.GetProperty("CopyLocalLockFileAssemblies").GetString(), ignoreCase: true);
            Assert.Equal("true", properties.GetProperty("AvaloniaUseCompiledBindingsByDefault").GetString(), ignoreCase: true);
            Assert.Equal("win-x64;win-arm64;linux-x64;linux-arm64;osx-x64;osx-arm64", properties.GetProperty("RuntimeIdentifiers").GetString());
            foreach (var flag in new[] { "SelfContained", "UseAppHost", "PublishSingleFile", "PublishTrimmed", "EnableRuntimePackDownload", "EnableAppHostPackDownload" })
                Assert.Equal("false", properties.GetProperty(flag).GetString(), ignoreCase: true);
            var references = evaluation.RootElement.GetProperty("Items").GetProperty("PackageReference").EnumerateArray()
                .Select(item => item.GetProperty("Identity").GetString()).ToArray();
            Assert.Single(references, reference => reference == "Sunder.Sdk.Worker");
            Assert.DoesNotContain("Sunder.Package.Build", references);
            Assert.Equal(string.Empty, properties.GetProperty("SunderPackageAppProject").GetString());
            Assert.Equal(string.Empty, properties.GetProperty("SunderPackageRole").GetString());
            Assert.Equal(Path.GetFullPath(project), properties.GetProperty("MSBuildProjectFullPath").GetString());
        }
        // API selection below is deliberate fixture authoring, not a developer
        // prerequisite. Restore its compiler references without acquiring the old
        // production selection; then exercise ordinary restore for the selected inputs.
        await build.Run("restore", ["--disable-parallel", "--no-dependencies", "-p:SunderRestoreContracts=false"]);
        if (ownerArchive is not null) await build.SelectFixtureOwner(ownerArchive, catalog!);
        var restore = new List<string> { "--disable-parallel", "--no-dependencies" };
        // An independent local family still exercises restore, but has no platform
        // constraints for an offline catalog to satisfy. Core rejects such an override.
        if (hasImports) restore.Add("-p:SunderPlatformCatalogPath=" + Path.GetFullPath(catalog!));
        if (ownerArchive is not null) restore.Add("-p:SunderPackageCandidatePath=" + ownerArchive);
        await build.Run("restore", restore.ToArray(), denyNetwork: true);
        // Core's source pack builds the exact-RID roles, checks the contracts,
        // and composes sunder-dev before writing the archive. Probe those same
        // generated outputs instead of doing a separate build and copying twice.
        await build.Pack();
        using var zip = ZipFile.OpenRead(Path.Combine(fixture, "bin/agent-source.sunderpkg"));
        using var stream = zip.GetEntry(SunderPackageFormat.ManifestPath)!.Open();
        using var manifest = JsonDocument.Parse(stream);
        Assert.Equal(AgentPackageRepositoryInventory.GetRuntimePackageId(name), manifest.RootElement.GetProperty("id").GetString());
        return build;
    }

    private static void AssertLocalSelection(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var property in value.EnumerateObject())
            {
                Assert.NotEqual("registryOrigin", property.Name);
                AssertLocalSelection(property.Value);
            }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) AssertLocalSelection(item);
    }

    private sealed class CanonicalFamilyBuild(
        string project, string source, string fixture, string cache, IReadOnlyDictionary<string, byte[]?> evidence,
        ITestOutputHelper output)
    {
        private string? _fixtureLockPath;
        private byte[]? _fixtureLock;
        internal string Directory => fixture;

        internal async Task SelectFixtureOwner(string archive, string catalog)
        {
            // A fresh source artifact may have a different content identity from
            // the production selection. Update a test-local copy through the
            // real authoring command; never manufacture or rewrite product pins.
            using var candidate = File.OpenRead(archive);
            var candidateSha = Convert.ToHexStringLower(SHA256.HashData(candidate));
            // A selected lock is an authored input to qualification. Keep this
            // tool-generated copy inside the reviewed source root, under obj,
            // instead of weakening the source-root fence to include all of /tmp.
            var selection = System.IO.Directory.CreateDirectory(Path.Combine(source, "obj", "source-artifact-selections", candidateSha)).FullName;
            _fixtureLockPath = Path.Combine(selection, "sunder-contracts.lock.json");
            var fixtureSelection = JsonNode.Parse(evidence["sunder-contracts.lock.json"]!)!.AsObject();
            fixtureSelection["packageArtifacts"]!["younics.ai.agent"]!.AsObject().Remove("registryOrigin");
            // Match the lock format's literal version ranges and \"-escaped ETags.
            var json = new JsonSerializerOptions
            {
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                WriteIndented = true,
                NewLine = "\n",
            };
            File.WriteAllText(_fixtureLockPath, fixtureSelection.ToJsonString(json) + "\n");
            await Run("msbuild",
                ["-t:UpdateSunderPackageApi", "-p:SunderPackageId=younics.ai.agent", "-p:SunderPackageCandidatePath=" + archive,
                    "-p:SunderPlatformCatalogPath=" + Path.GetFullPath(catalog)], denyNetwork: true);
            const string commands = "younics.ai.agent.execution.commands";
            var implementsCommands = Path.GetFileName(source) is "Sunder.Package.Agent.Execution.Local" or "Sunder.Package.Agent.Execution.Docker";
            _fixtureLock = File.ReadAllBytes(_fixtureLockPath);
            using var before = JsonDocument.Parse(evidence["sunder-contracts.lock.json"]!);
            using var after = JsonDocument.Parse(_fixtureLock);
            AssertLocalSelection(after.RootElement);
            foreach (var property in new[] { "packageImports", "platformImports" })
                Assert.True(JsonElement.DeepEquals(before.RootElement.GetProperty(property), after.RootElement.GetProperty(property)), property + " intent changed");
            var oldProviders = before.RootElement.GetProperty("providerImports");
            var providers = after.RootElement.GetProperty("providerImports");
            Assert.True(JsonElement.DeepEquals(oldProviders, providers), "Provider intent changed");
            if (implementsCommands)
                Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(new { packageId = "younics.ai.agent", contractId = commands }),
                    providers.GetProperty("executionCommands")));
            var oldArtifact = before.RootElement.GetProperty("packageArtifacts").GetProperty("younics.ai.agent");
            var newArtifact = after.RootElement.GetProperty("packageArtifacts").GetProperty("younics.ai.agent");
            foreach (var property in new[] { "requestedVersionRange", "includePrerelease" })
                Assert.True(JsonElement.DeepEquals(oldArtifact.GetProperty(property), newArtifact.GetProperty(property)), property + " changed");
            const string submissions = "younics.ai.agent.session.submissions";
            var pinned = oldArtifact.GetProperty("contracts");
            var selected = newArtifact.GetProperty("contracts");
            var added = new[] { commands, submissions }.Where(id => !pinned.TryGetProperty(id, out _)).ToArray();
            Assert.Equal(oldArtifact.GetProperty("publicContractCount").GetInt32() + added.Length, newArtifact.GetProperty("publicContractCount").GetInt32());
            Assert.Equal(pinned.EnumerateObject().Select(value => value.Name).Concat(added).Order(StringComparer.Ordinal),
                selected.EnumerateObject().Select(value => value.Name).Order(StringComparer.Ordinal));
            foreach (var entry in pinned.EnumerateObject())
            {
                var updated = selected.GetProperty(entry.Name);
                foreach (var field in new[] { "artifactSource", "authorityKind", "authorityId", "resolvedContractVersion", "descriptorBytes", "descriptorSha256", "abiSha256" })
                    Assert.True(JsonElement.DeepEquals(entry.Value.GetProperty(field), updated.GetProperty(field)), entry.Name + ": " + field);
            }
            foreach (var contract in new[] { commands, submissions })
            {
                var reviewed = CurrentPublicRpcDescriptors.Get(contract);
                Assert.Equal(reviewed.Sha256, selected.GetProperty(contract).GetProperty("descriptorSha256").GetString());
                Assert.Equal(reviewed.AbiSha256, selected.GetProperty(contract).GetProperty("abiSha256").GetString());
            }
            using var zip = new ZipArchive(candidate, ZipArchiveMode.Read);
            using var manifestStream = zip.GetEntry(SunderPackageFormat.ManifestPath)!.Open();
            using var manifest = JsonDocument.Parse(manifestStream);
            Assert.Equal("younics.ai.agent", manifest.RootElement.GetProperty("id").GetString());
            Assert.Equal(manifest.RootElement.GetProperty("version").GetString(), newArtifact.GetProperty("selectedPackageVersion").GetString());
            using var rawManifest = zip.GetEntry(SunderPackageFormat.ManifestPath)!.Open();
            using var rawIndex = zip.GetEntry(SunderPackageFormat.ContentIndexPath)!.Open();
            var contentIdentity = SHA256.HashData([.. SHA256.HashData(rawManifest), .. SHA256.HashData(rawIndex)]);
            Assert.Equal(Convert.ToHexStringLower(contentIdentity), newArtifact.GetProperty("selectedPackageContentIdentity").GetString());
        }

        internal async Task<string> Run(string command, string[] arguments, bool denyNetwork = false, TimeSpan? timeLimit = null)
        {
            var start = new ProcessStartInfo(BuilderSourceMigrationTests.DotnetBuildHost)
            {
                WorkingDirectory = source,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var argument in new[] { command, project }.Concat(arguments).Concat([
                "-p:Configuration=" + CanonicalPackageRoles.Configuration, "-p:RuntimeIdentifier=" + RuntimeInformation.RuntimeIdentifier,
                "-p:BuildProjectReferences=false", "-p:RestoreLockedMode=true",
                "-p:SunderContractCacheRoot=" + cache, "-nodeReuse:false", "-nologo"]))
                start.ArgumentList.Add(argument);
            start.ArgumentList.Add("-p:SunderPackageRoleInputSourceRoot=" + Path.Combine(BuilderSourceMigrationTests.FindRepository(), "src"));
            if (_fixtureLockPath is not null) start.ArgumentList.Add("-p:SunderContractLockPath=" + _fixtureLockPath);
            if (denyNetwork)
            {
                // NuGet restore above may acquire ordinary SDK dependencies. The
                // local contract-evidence operation must have no network fallback.
                foreach (var key in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy" })
                    start.Environment[key] = "http://127.0.0.1:1";
                start.Environment["NO_PROXY"] = start.Environment["no_proxy"] = "";
            }
            var commandEvidence = BeginCanonicalCommandEvidence(source, command, start.ArgumentList, _fixtureLockPath);
            if (commandEvidence is not null) start.ArgumentList.Add("-bl:" + commandEvidence + ".binlog");
            var family = Path.GetFileName(source);
            var phase = arguments.FirstOrDefault(argument => argument.StartsWith("-t:", StringComparison.Ordinal))?[3..] ?? command;
            var limit = timeLimit ?? TimeSpan.FromMinutes(15);
            var timer = Stopwatch.StartNew();
            output.WriteLine($"Source artifact {family}: {phase} started (limit {limit:c})");
            using var process = Process.Start(start)!;
            using var timeout = new CancellationTokenSource(limit);
            var standardOutput = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (Exception failure)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                output.WriteLine($"Source artifact {family}: {phase} interrupted after {timer.Elapsed:c}");
                EndCanonicalCommandEvidence(commandEvidence, source, _fixtureLockPath, process.ExitCode, await standardOutput, await error);
                if (failure is OperationCanceledException cancelled
                    && cancelled.CancellationToken == timeout.Token && timeout.IsCancellationRequested)
                    throw new TimeoutException($"Source artifact {family}: {phase} exceeded {limit:c}.", failure);
                throw;
            }
            var stdout = await standardOutput;
            var stderr = await error;
            output.WriteLine($"Source artifact {family}: {phase} exited {process.ExitCode} after {timer.Elapsed:c}");
            EndCanonicalCommandEvidence(commandEvidence, source, _fixtureLockPath, process.ExitCode, stdout, stderr);
            Assert.True(process.ExitCode == 0, $"Canonical command failed: {string.Join(' ', start.ArgumentList)}\n{stdout}\n{stderr}");
            AssertEvidenceUnchanged();
            return stdout;
        }

        internal async Task Pack()
        {
            System.IO.Directory.CreateDirectory(Path.Combine(fixture, "bin"));
            // Even the repeat pack builds the roles and checks contracts before writing
            // the archive. On hosted Intel Macs that can consume most of 15 minutes.
            await Run("msbuild",
                ["-t:PackSunderPackage", "-p:SunderPackageOutputPath=" + Path.Combine(fixture, "bin/agent-source.sunderpkg")],
                timeLimit: TimeSpan.FromMinutes(30));
            CopyOutputs();
        }

        private void AssertEvidenceUnchanged()
        {
            foreach (var (file, bytes) in evidence)
                Assert.Equal(bytes, file == "sunder-contracts.owned.json" ? CanonicalPackageRoles.ReadOwnedBaseline(source) : File.ReadAllBytes(Path.Combine(source, file)));
            if (_fixtureLock is not null) Assert.Equal(_fixtureLock, File.ReadAllBytes(_fixtureLockPath!));
        }

        private void CopyOutputs()
        {
            CopyDirectory(Path.Combine(source, "bin", CanonicalPackageRoles.Configuration, "net11.0"),
                Path.Combine(fixture, "bin", CanonicalPackageRoles.Configuration, "net11.0"));
            CopyDirectory(Path.Combine(source, "obj", CanonicalPackageRoles.Configuration, "net11.0/sunder-analysis"),
                Path.Combine(fixture, "obj", CanonicalPackageRoles.Configuration, "net11.0/sunder-analysis"));
            foreach (var (file, bytes) in evidence)
                if (bytes is not null)
                    File.WriteAllBytes(Path.Combine(fixture, file), file == "sunder-contracts.lock.json" ? _fixtureLock ?? bytes : bytes);
                else Assert.False(File.Exists(Path.Combine(fixture, file)), "An absent owned baseline must remain absent in the fixture.");
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Assert.True(Directory.Exists(source), $"Required generated output is missing: {source}");
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            var target = Path.Combine(destination, Path.GetFileName(file));
            if (File.Exists(target))
            {
                // Collectible role probes can retain read-only symbol handles.
                // Reuse only exact bytes; changed output must be copied or fail.
                using var input = File.OpenRead(file);
                using var existing = File.OpenRead(target);
                if (input.Length == existing.Length
                    && SHA256.HashData(input).AsSpan().SequenceEqual(SHA256.HashData(existing))) continue;
            }
            File.Copy(file, target, overwrite: true);
        }
        foreach (var child in Directory.EnumerateDirectories(source)) CopyDirectory(child, Path.Combine(destination, Path.GetFileName(child)));
    }

    private static async Task ProjectCanonicalWorker(string worker)
    {
        var extracted = Path.Combine(worker, "obj/projected-archive");
        var archive = await SunderPackageArchiveInspector.ExtractAndValidateAsync(Path.Combine(worker, "bin/agent-source.sunderpkg"), extracted);
        Assert.True(archive.Success, string.Join(Environment.NewLine, archive.Errors));
        var plan = SunderPackageTargetResolver.CreateProjectionPlan(archive.Manifest!, archive.ContentIndex!, new("runtime", RuntimeInformation.RuntimeIdentifier));
        var projection = Path.Combine(worker, "bin/worker-projection");
        foreach (var file in plan.Files)
        {
            var target = file.LogicalPath.ToPlatformPath(projection);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file.PhysicalPath.ToPlatformPath(extracted), target);
        }
    }
}
