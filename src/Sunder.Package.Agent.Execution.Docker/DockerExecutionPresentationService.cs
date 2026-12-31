using Microsoft.Extensions.Logging;
using Sunder.Agent.Execution.Common;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Execution.Docker;

[SunderService(Key = "management", ContractId = "younics.ai.agent.execution.docker.presentation", ServiceId = "presentation")]
[SunderServiceProvider(ProviderId = "docker.presentation")]
internal sealed partial class DockerExecutionPresentationService(
    IPackageContext packageContext, DockerCliRunner dockerCliRunner, DockerImageCatalogService imageCatalog)
{
    private const int MaximumPathLength = 1024;
    private readonly ILogger _logger = packageContext.Logging.LoggerFactory.CreateLogger<DockerExecutionPresentationService>();

    [SunderMethod(Idempotency = SunderServiceIdempotency.Idempotent)]
    public ValueTask<SunderContent> GetSettingsAsync(CancellationToken cancellationToken = default)
        => CatalogAsync("GetSettings", async () =>
        {
            var snapshot = await imageCatalog.GetSnapshotAsync(cancellationToken);
            return new(
                TimeoutSeconds: await packageContext.Settings.GetValueAsync(DockerExecutionConfiguration.TimeoutKey, cancellationToken)
                    ?? DockerExecutionConfiguration.DefaultTimeoutSeconds,
                DockerCliPath: await packageContext.Settings.GetValueAsync(DockerCli.ExecutablePathConfigurationKey, cancellationToken) ?? string.Empty,
                Images: snapshot.Images, CatalogRevision: snapshot.Revision);
        }, includeHostDetails: true);

    [SunderMethod(Idempotency = SunderServiceIdempotency.Idempotent)]
    public ValueTask<SunderContent> GetPortableSettingsAsync(CancellationToken cancellationToken = default)
        => CatalogAsync("GetPortableSettings", async () =>
        {
            var snapshot = await imageCatalog.GetSnapshotAsync(cancellationToken);
            var timeout = await DockerExecutionConfiguration.ResolveDefaultTimeoutSecondsAsync(packageContext, cancellationToken);
            return new(TimeoutSeconds: timeout.ToString(), Images: snapshot.Images, CatalogRevision: snapshot.Revision);
        });

    public async ValueTask<DockerExecutionOperationResponse> SaveTimeoutAsync(string? timeoutSeconds,
        CancellationToken cancellationToken = default)
        => (await SaveSettingsAsync(timeoutSeconds, null, cancellationToken)) with { DockerCliPath = null };

    public async ValueTask<DockerExecutionOperationResponse> SaveSettingsAsync(string? timeoutSeconds, string? dockerCliPath,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (!BoundedValue.TryParseInt32(timeoutSeconds, minimum: 1,
                    maximum: BoundedProcessRunner.MaximumTimeoutSeconds, out var parsedTimeout))
                throw new DockerExecutionDomainException("docker.timeout.invalid",
                    $"Docker command timeout must be between 1 and {BoundedProcessRunner.MaximumTimeoutSeconds} seconds.");
            // Null leaves the executable alone. An explicit empty string restores auto-detection.
            var path = dockerCliPath?.Trim();
            if (path is { Length: > 0 } && (path.Length > MaximumPathLength || !Path.IsPathFullyQualified(path) || !File.Exists(path)))
                throw new DockerExecutionDomainException("docker.cli-path.invalid",
                    "Docker CLI path must be a bounded absolute executable path selected from the local filesystem.");
            await packageContext.Settings.SetValueAsync(DockerExecutionConfiguration.TimeoutKey, parsedTimeout.ToString(), cancellationToken);
            if (path is "") await packageContext.Settings.DeleteValueAsync(DockerCli.ExecutablePathConfigurationKey, cancellationToken);
            else if (path is not null) await packageContext.Settings.SetValueAsync(DockerCli.ExecutablePathConfigurationKey, path, cancellationToken);
            return new(TimeoutSeconds: parsedTimeout.ToString(), DockerCliPath: path ?? string.Empty, Message: "Docker execution settings saved.");
        }
        catch (DockerExecutionDomainException exception) { return Failure("SaveSettings", exception); }
    }

    public ValueTask<SunderContent> AddImageAsync(string? imageReference, CancellationToken cancellationToken = default)
        => CatalogAsync("AddImage", async () =>
        {
            var result = await imageCatalog.AddImageAndListAsync(RequireImageReference(imageReference), cancellationToken);
            return new(Images: result.Snapshot.Images,
                Message: $"Added Docker image '{result.Image.ImageReference}'. Pull it before assigning it to workspaces.",
                CatalogRevision: result.Snapshot.Revision);
        });

    public ValueTask<SunderContent> DeleteImageAsync(string? imageReference, CancellationToken cancellationToken = default)
        => CatalogAsync("DeleteImage", async () =>
        {
            var reference = RequireExistingImageReference(imageReference);
            var snapshot = await imageCatalog.DeleteImageAndListAsync(reference, cancellationToken);
            return new(Images: snapshot.Images,
                Message: $"Deleted Docker image '{reference}' from Sunder settings. Existing Docker images on disk were not removed.",
                CatalogRevision: snapshot.Revision);
        });

    public ValueTask<SunderContent> RefreshImageAsync(string? imageReference, CancellationToken cancellationToken = default)
        => CatalogAsync("RefreshImage", async () =>
        {
            var image = await imageCatalog.RefreshImageAsync(RequireImageReference(imageReference), cancellationToken);
            var snapshot = await imageCatalog.GetSnapshotAsync(cancellationToken);
            return new(Images: snapshot.Images, Message: ImageMessage(image) ?? "Docker image status refreshed.",
                CatalogRevision: snapshot.Revision);
        });

    public ValueTask<SunderContent> RefreshImagesAsync(CancellationToken cancellationToken = default)
        => CatalogAsync("RefreshImages", async () =>
        {
            await imageCatalog.RefreshImagesAsync(cancellationToken);
            var snapshot = await imageCatalog.GetSnapshotAsync(cancellationToken);
            return new(Images: snapshot.Images, Message: "Docker image status refreshed.", CatalogRevision: snapshot.Revision);
        });

    public ValueTask<SunderContent> StartPullAsync(string? imageReference, CancellationToken cancellationToken = default)
        => CatalogAsync("StartPull", async () =>
        {
            await imageCatalog.StartPullAsync(RequireImageReference(imageReference), cancellationToken);
            var snapshot = await imageCatalog.GetSnapshotAsync(cancellationToken);
            return new(Images: snapshot.Images, CatalogRevision: snapshot.Revision);
        });

    public ValueTask<SunderContent> CancelPullAsync(Guid pullId, CancellationToken cancellationToken = default)
        => CatalogAsync("CancelPull", async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var found = imageCatalog.Pulls.Cancel(pullId);
            var snapshot = await imageCatalog.GetSnapshotAsync(cancellationToken);
            return new(Images: snapshot.Images, CatalogRevision: snapshot.Revision,
                Message: found ? "Cancellation requested." : "That pull is no longer active.");
        });

    public IAsyncEnumerable<Guid> WatchImagesAsync(CancellationToken cancellationToken = default)
        => imageCatalog.Pulls.WatchAsync(cancellationToken);

    public async ValueTask<DockerExecutionOperationResponse> TestDockerAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await dockerCliRunner.RunAsync(["version", "--format", "{{.Server.Version}}"], 30, cancellationToken);
            if (result.ExitCode == 0) return new(Message: "Docker is available.");
            var correlationId = Guid.NewGuid().ToString("N");
            _logger.LogWarning("Docker availability command failed. CorrelationId: {CorrelationId}; ExitCode: {ExitCode}; Output: {Output}",
                correlationId, result.ExitCode, BoundForLog(result.Output));
            return new(Success: false, Error: new("docker.command.failed",
                "Docker is unavailable or the configured daemon could not be reached.", true, correlationId));
        }
        catch (DockerExecutionDomainException exception) { return Failure("TestDocker", exception); }
    }

    private async ValueTask<SunderContent> CatalogAsync(string operation, Func<ValueTask<DockerExecutionOperationResponse>> invoke,
        bool includeHostDetails = false)
    {
        // Capture the change token before the read. A concurrent change must
        // trigger another read even if it lands between the two snapshots.
        var version = imageCatalog.Pulls.Snapshot().Version;
        DockerExecutionOperationResponse response;
        try { response = await invoke().ConfigureAwait(false); }
        catch (DockerExecutionDomainException exception) { response = Failure(operation, exception); }
        if (response.Images is { } images)
        {
            // Every image mutation returns the whole catalog, including historical
            // diagnostics from unrelated images. Only the native read can return those.
            response = response with
            {
                Images = includeHostDetails ? images : images.Select(image => image with { LastMessage = ImageMessage(image) }).ToArray(),
                ImageVersion = version,
                Pulls = imageCatalog.Pulls.Snapshot().Pulls,
            };
        }
        return DockerPresentationContent.Create(response);
    }

    private static string? ImageMessage(DockerImageDefinition image) => image.Status switch
    {
        DockerImageStatus.Ready => "Image is ready.",
        DockerImageStatus.Pulling => "Pulling image...",
        DockerImageStatus.NeedsAttention => "Choose an explicit image tag or digest.",
        DockerImageStatus.Failed => "Docker could not pull or inspect this image.",
        DockerImageStatus.NotPulled when image.LastMessage == "Image pull cancelled." => "Image pull cancelled.",
        DockerImageStatus.NotPulled when image.LastMessage is not null => "Image is not available locally.",
        _ => null,
    };

    private DockerExecutionOperationResponse Failure(string operation, DockerExecutionDomainException exception)
    {
        var correlationId = Guid.NewGuid().ToString("N");
        _logger.LogWarning(exception, "Expected Docker operation failure. CorrelationId: {CorrelationId}; Operation: {Operation}; Code: {Code}",
            correlationId, operation, exception.Code);
        var message = exception.Code switch
        {
            "docker.timeout.invalid" => $"Docker command timeout must be between 1 and {BoundedProcessRunner.MaximumTimeoutSeconds} seconds.",
            "docker.cli-path.invalid" => "Choose an absolute executable path for the Docker CLI on the Host computer.",
            "docker.image-reference.required" => "Enter a Docker image reference.",
            "docker.image-reference.unpinned" => "Specify an image tag or a SHA-256 digest.",
            "docker.image-reference.invalid-digest" => "Use a complete SHA-256 image digest.",
            "docker.image-reference.invalid" => "Enter a valid Docker image reference.",
            "docker.image.not-configured" => "The selected Docker image is no longer configured.",
            "docker.pull.active" => "Cancel the image pull before deleting this image.",
            "docker.pull.busy" => "The Docker image pull queue is full.",
            "docker.pull.stopping" => "Docker execution is stopping.",
            _ => "Docker could not finish this operation. Check the logs on the Host computer.",
        };
        return new(Success: false, Error: new(exception.Code, message, exception.IsTransient, correlationId));
    }

    private static string RequireImageReference(string? value)
        => DockerImageCatalogService.NormalizeImageReference(value
            ?? throw new DockerExecutionDomainException("docker.image-reference.required", "Docker image reference is required."));

    private static string RequireExistingImageReference(string? value)
    {
        var reference = value ?? throw new DockerExecutionDomainException("docker.image-reference.required", "Docker image reference is required.");
        try { return DockerImageCatalogService.NormalizeImageReference(reference); }
        catch (DockerExecutionDomainException exception) when (exception.Code == "docker.image-reference.unpinned")
        { return DockerImageCatalogService.NormalizeAttentionImageReference(reference); }
    }

    private static string BoundForLog(string? value)
        => string.IsNullOrWhiteSpace(value) ? string.Empty : value.Length <= 2048 ? value : value[..2048];
}
