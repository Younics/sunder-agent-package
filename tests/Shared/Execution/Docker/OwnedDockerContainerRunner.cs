extern alias DockerWorker;

using DockerWorker::Sunder.Package.Agent.Execution.Docker;
using Sunder.Sdk.Abstractions;
using Xunit;

namespace Sunder.Package.Agent.Tests;

internal sealed class OwnedDockerContainerRunner(IPackageContext context, string idFile) : DockerCliRunner(context)
{
    internal string? CreatedContainerId
    {
        get
        {
            if (!File.Exists(idFile)) return null;
            var id = File.ReadAllText(idFile).Trim();
            if (id.Length == 0) return null;
            Assert.Equal(64, id.Length);
            Assert.All(id, value => Assert.True(char.IsAsciiHexDigit(value)));
            return id;
        }
    }

    protected override Task<DockerCliRunResult> RunCoreAsync(IReadOnlyList<string> args, int timeoutSeconds,
        CancellationToken cancellationToken, string? standardInput = null, IProgress<string>? progress = null)
    {
        var command = args.Count >= 2 && args[0] == "--host" ? 2 : 0;
        if (args.Count > command && args[command] == "run")
        {
            // Keep the ID in a private file outside the container mount.
            var run = args.ToList();
            run.InsertRange(command + 1, ["--cidfile", idFile]);
            args = run;
        }
        return base.RunCoreAsync(args, timeoutSeconds, cancellationToken, standardInput, progress);
    }
}
