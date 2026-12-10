using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed partial class AgentSourceArtifactMigrationTests
{
    // Shared owner/import preparation happens once. Each selected canonical root
    // is built and packed once; combined family assertions consume those exact outputs.
    private async Task VerifySelectedPackageArtifacts(
        string root, string core, string driver, string archive, string cache,
        IReadOnlySet<string> selected)
    {
        var scenarios = new (string PackageId, Func<Task> Verify)[]
        {
            ("younics.ai.agent.tools.browser", () => VerifyBrowserArtifact(root, archive, cache)),
            ("younics.ai.agent.tools.web", () => VerifyWebArtifact(root, core, driver, archive, cache)),
            ("younics.ai.agent.execution.local", () => VerifyLocalArtifact(root, core, driver, archive, cache)),
            ("younics.ai.agent.tools.files", () => VerifyFilesArtifact(root, core, driver, archive, cache)),
            ("younics.ai.agent.tools.shell", () => VerifyShellArtifact(root, core, driver, archive, cache)),
            ("younics.sunder.package.maker", () => VerifyBuilderArtifact(root, core, driver, archive, cache)),
            ("younics.ai.agent.subagents", () => VerifySubagentsArtifact(root, core, driver, archive, cache)),
            ("younics.ai.agent.skills", () => VerifySkillsArtifact(root, core, driver, archive, cache)),
            ("younics.ai.agent.memory.semantic", () => VerifyMemoryWorkerArtifact(root, core, driver, cache)),
            ("younics.ai.agent.mcp", () => VerifyMcpArtifact(root, core, driver, archive, cache)),
            ("younics.ai.agent.provider.openai", () => VerifyOpenAiArtifact(root, core, driver, archive, cache)),
            ("younics.ai.agent.execution.docker", () => VerifyDockerArtifact(root, core, driver, archive, cache)),
            ("younics.ai.agent.provider.gemini", () => VerifyGeminiArtifact(root, core, driver, archive, cache)),
            ("younics.ai.agent.provider.anthropic", () => VerifyAnthropicArtifact(root, core, driver, archive, cache)),
            ("younics.ai.agent.provider.lmstudio", () => VerifyLMStudioArtifact(root, core, driver, archive, cache)),
        };
        Assert.Equal(CurrentContractInventory.Packages.Select(package => package.PackageId).Order(StringComparer.Ordinal),
            scenarios.Select(scenario => scenario.PackageId).Append("younics.ai.agent").Order(StringComparer.Ordinal));
        Assert.Subset(scenarios.Select(scenario => scenario.PackageId).Append("younics.ai.agent").ToHashSet(StringComparer.Ordinal),
            selected.ToHashSet(StringComparer.Ordinal));
        var required = selected.ToHashSet(StringComparer.Ordinal);
        // Files and Shell behavior probes use the real Local execution boundary.
        if (required.Overlaps(["younics.ai.agent.tools.files", "younics.ai.agent.tools.shell"]))
            required.Add("younics.ai.agent.execution.local");
        foreach (var scenario in scenarios.Where(scenario => required.Contains(scenario.PackageId)))
        {
            var timer = Stopwatch.StartNew();
            _output.WriteLine($"Source artifact {scenario.PackageId}: verification started");
            try { await scenario.Verify(); }
            finally { _output.WriteLine($"Source artifact {scenario.PackageId}: verification ended after {timer.Elapsed:c}"); }
        }
    }

    private async Task VerifyBrowserArtifact(string root, string ownerArchive, string cache)
    {
        var canonical = await BuildAndPackCanonicalFamily(root, "Tools.Browser", "BrowserWorker", cache, ownerArchive);
        var browser = canonical.Directory;
        await ProjectCanonicalWorker(browser);
        using var archive = ZipFile.OpenRead(Path.Combine(browser, "bin/agent-source.sunderpkg"));
        using var stream = archive.GetEntry("manifest/sunder-package.json")!.Open();
        using var manifest = JsonDocument.Parse(stream);
        var workspace = Directory.CreateDirectory(Path.Combine(root, "BrowserProcessWorkspace")).FullName;
        await using var worker = new PackageWorkerPeer(root, Path.Combine(browser, "bin/worker-projection"), workspace, manifest.RootElement);
        await worker.Prepare();
        await worker.Activate();
        var tools = await worker.Invoke("browser.tools", "tool-source", "describe", new { });
        Assert.Equal("browser", tools.GetProperty("sourceId").GetString());
        var permissions = await worker.Invoke("browser.permissions", "permission-surface", "describe", new { });
        Assert.Equal("browser.use", Assert.Single(permissions.GetProperty("actions").EnumerateArray()).GetProperty("actionId").GetString());
        var cleaner = await worker.Invoke("browser.session.cleaner", "session-cleaner", "describe", new { });
        Assert.Equal("browser.session.cleaner", cleaner.GetProperty("id").GetString());
        await worker.Shutdown();
    }
}
