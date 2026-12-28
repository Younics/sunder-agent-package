using Sunder.Sdk.Abstractions;

namespace Sunder.Package.Agent.Builder;

public interface IBuilderProjectStore
{
    Task<IReadOnlyList<BuilderProjectRecord>> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(IReadOnlyList<BuilderProjectRecord> projects, CancellationToken cancellationToken = default);
}

public sealed class BuilderProjectStore(IPackageContext packageContext) : IBuilderProjectStore
{
    public async Task<IReadOnlyList<BuilderProjectRecord>> LoadAsync(CancellationToken cancellationToken = default)
        => BuilderBookmarks.Read(await packageContext.Storage.State.GetValueAsync(BuilderBookmarks.Key, cancellationToken));

    public async Task SaveAsync(IReadOnlyList<BuilderProjectRecord> projects, CancellationToken cancellationToken = default)
    {
        // Refuse to overwrite corruption or a newer document even if a caller skipped/failed loading it.
        _ = await LoadAsync(cancellationToken);
        var json = BuilderBookmarks.Write(projects);
        _ = BuilderBookmarks.Read(json);
        await packageContext.Storage.State.SetValueAsync(BuilderBookmarks.Key, json, cancellationToken);
    }
}
