extern alias DockerWorker;

using DockerWorker::Sunder.Package.Agent.Execution.Docker;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class BrowserDockerPreviewTests
{
    [DockerIntegrationFact]
    [Trait("Category", "System")]
    [Trait("Capability", "Docker")]
    [Trait("Size", "Large")]
    public async Task NestedPreviewUsesSelectedLocalAndDockerWorkspaces()
    {
        await using var fixture = await BrowserFixture.CreateAsync();
        using var lifecycle = new DockerContainerLifecycleService();
        var state = Path.Combine(fixture.Root, "docker-state");
        var dockerContext = TestPackageContext.CreateFileBacked(BrowserFixture.DockerPackage, state);
        var runner = new OwnedDockerContainerRunner(dockerContext, Path.Combine(state, "container.cid"));
        var image = Environment.GetEnvironmentVariable("SUNDER_DOCKER_INTEGRATION_IMAGE") ?? "node:22-alpine";
        var inspected = await runner.RunAsync(["image", "inspect", "--format", "{{.Id}}", image], 30, CancellationToken.None);
        Assert.True(inspected.ExitCode == 0 && !inspected.TimedOut,
            $"Provision the selected integration image explicitly before running this test. {inspected.Output}");
        var images = new DockerImageCatalogService(dockerContext, runner);
        await images.AddImageAsync(image);
        var config = new DockerExecutionWorkspaceConfigService(dockerContext, images);
        await using var docker = new DockerExecutionTarget(dockerContext, config, lifecycle, images, runner);
        var containerName = "sunder-browser-preview-" + Guid.NewGuid().ToString("N");
        await config.SaveConfigAsync(BrowserFixture.DockerBindingId, new DockerExecutionWorkspaceConfig(image, containerName, "/bin/sh"));
        fixture.AddExecutionTarget(BrowserFixture.DockerPackage, docker);

        var localRoot = Directory.CreateDirectory(Path.Combine(fixture.Root, "local-workspace")).FullName;
        var dockerRoot = Directory.CreateDirectory(Path.Combine(fixture.Root, "docker-workspace")).FullName;
        await WritePreviewAsync(localRoot, "Local workspace content");
        await WritePreviewAsync(dockerRoot, "Docker workspace content");
        var args = new
        {
            action = "preview",
            path = "spike/rapids/index.html",
            assets = new[] { "spike/rapids/play.js" },
            assetPathBase = "workspace",
        };

        try
        {
            var localTab = BrowserFixture.TabId(await fixture.InvokeAsync(args, "local", localRoot));
            var dockerTab = BrowserFixture.TabId(await fixture.InvokeAsync(args, "docker", dockerRoot));
            Assert.NotEqual(localTab, dockerTab);
            var local = await fixture.InvokeAsync(new { action = "read", tabId = localTab });
            var container = await fixture.InvokeAsync(new { action = "read", tabId = dockerTab });
            Assert.Contains("Local workspace content", local.Content);
            Assert.Contains("Docker workspace content", container.Content);
            Assert.NotNull(runner.CreatedContainerId);
        }
        finally
        {
            lifecycle.Dispose();
            if (runner.CreatedContainerId is { } id)
            {
                var removed = await runner.RunAsync(["rm", "-f", id], 30, CancellationToken.None);
                Assert.True(removed.ExitCode == 0 && !removed.TimedOut, removed.Output);
            }
        }
    }

    private static async Task WritePreviewAsync(string root, string label)
    {
        var entry = Directory.CreateDirectory(Path.Combine(root, "spike/rapids")).FullName;
        await File.WriteAllTextAsync(Path.Combine(entry, "index.html"),
            """<!doctype html><title>Preview</title><p id="content">Waiting</p><script src="play.js"></script>""");
        await File.WriteAllTextAsync(Path.Combine(entry, "play.js"),
            $"document.querySelector('#content').textContent = '{label}';");
    }
}
