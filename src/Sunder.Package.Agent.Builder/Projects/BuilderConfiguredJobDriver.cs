namespace Sunder.Package.Agent.Builder;

/// <summary>Each finite job selects its own project tools under the project mutation lock.</summary>
internal sealed class BuilderConfiguredJobDriver(IBuilderProjectDriverToolchains toolchains,
    IBuilderLocalProcessRunner processes, BuilderProjectDriverOptions options, BuilderProjectDiscovery? discovery = null,
    Func<string, string, CancellationToken, Task<bool>>? isUnpublished = null) : IBuilderJobDriver
{
    public Task ExecuteAsync(BuilderJobRequest request, IBuilderJobReporter reporter, CancellationToken cancellationToken)
        => new BuilderProjectDriver(toolchains, processes, options, discovery) { PackageSources = new(options, isUnpublished) }
            .ExecuteAsync(request, reporter, cancellationToken);
}
