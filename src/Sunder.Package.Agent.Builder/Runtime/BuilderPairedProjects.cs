using Sunder.Sdk.Packaging;

namespace Sunder.Package.Agent.Builder;

// Deliberately separate from inspections, bookmarks, job snapshots and SDK installations.
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
public sealed record BuilderPairedProjects(string BackendId, string? DotnetSdk, string? Node, string? Npm, BuilderPairedProject[] Projects);

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
public sealed record BuilderPairedProject(string Key, string Name, string PackageId, BuilderProjectKind? Kind,
    bool CanRequest, string? LastSdk, BuilderProjectActivity? Activity, BuilderBuildRequest? Request);

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
public sealed record BuilderProjectActivity(string Operation, string State, BuilderJobPhase Phase, DateTimeOffset? LastSuccessfulBuildAtUtc);

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
public sealed record BuilderBuildRequest(string Id, string Operation, string State, DateTimeOffset ExpiresAtUtc);

/// <summary>Short-lived suggestions. Only local review can hand a suggestion to native job admission.</summary>
internal sealed class BuilderBuildRequests(TimeProvider clock)
{
    private const int MaximumPending = 64;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private readonly Dictionary<string, (BuilderBuildRequest Request, long Since)> _entries = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal async Task<BuilderPairedProject[]> ReadAsync(Func<Task<IReadOnlyList<BuilderProjectRecord>>> read,
        Func<BuilderJobManager?> jobs, CancellationToken token, string? key = null, string? operation = null,
        string? requestId = null, bool approve = false)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var bookmarks = await read().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (bookmarks.Count > 256) throw new InvalidOperationException("Too many project bookmarks.");
            var rows = bookmarks.Select(row => (Key: BuilderBookmarks.Identity(row), Project: row)).ToArray();
            var current = rows.Select(row => row.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var old in _entries.Where(entry => !current.Contains(entry.Key) ||
                         clock.GetElapsedTime(entry.Value.Since) >= Lifetime).Select(entry => entry.Key).ToArray())
                _entries.Remove(old);

            var activities = jobs()?.ProjectActivity();
            BuilderProjectActivity? Activity(BuilderProjectRecord row)
                => row.EntryPoint is { } entry ? activities?.GetValueOrDefault(entry) : null;
            var pendingCount = _entries.Values.Count(entry => entry.Request.State == "pending");
            if (key is not null)
            {
                var project = rows.SingleOrDefault(row => row.Key == key).Project;
                if (project is null || !Eligible(project) || operation is not ("build" or "archive"))
                    throw new ArgumentException("Select a current project and operation.");
                var pending = _entries.GetValueOrDefault(key).Request;
                if (requestId is null)
                {
                    if (pending?.State == "pending" || Activity(project)?.State == "running" || pendingCount >= MaximumPending)
                        throw new BuilderJobBusyException("Review pending requests on the Host first.");
                    _entries[key] = (new(Guid.NewGuid().ToString("N"), operation, "pending", clock.GetUtcNow() + Lifetime), clock.GetTimestamp());
                    pendingCount++;
                }
                else
                {
                    if (pending is not { State: "pending" } || pending.Id != requestId || pending.Operation != operation)
                        throw new ArgumentException("The original request expired or was already reviewed.");
                    _entries[key] = (pending with { State = approve ? "approved" : "declined" }, _entries[key].Since);
                    pendingCount--;
                }
            }

            return rows.Select(row =>
            {
                var project = row.Project;
                var activity = Activity(project);
                var request = _entries.GetValueOrDefault(row.Key).Request;
                var version = project.Installation is { } sdk && sdk.Kind == project.Kind
                    && BuilderToolchainPolicy.IsKnownVersion(sdk.Kind, sdk.Version) ? sdk.Version : null;
                var id = PackageId.TryParse(project.PackageId, out _) ? project.PackageId : "";
                var name = project.DisplayName is { Length: > 0 and <= 128 } text && !text.Any(char.IsControl)
                    && !text.Contains('/') && !text.Contains('\\') ? BuilderJobText.Safe(text, 128) : "Package project";
                return new BuilderPairedProject(row.Key, name, id, project.Kind,
                    pendingCount < MaximumPending && Eligible(project) && request?.State != "pending" && activity?.State != "running",
                    version, activity, request);
            }).ToArray();
        }
        finally { _gate.Release(); }
    }

    private static bool Eligible(BuilderProjectRecord row)
        => row.Kind is not null && !row.SetupIncomplete && PackageId.TryParse(row.PackageId, out _)
            && row.EntryPoint is { } path && Path.IsPathFullyQualified(path) && Path.GetDirectoryName(path) == row.ProjectFolder;
}
