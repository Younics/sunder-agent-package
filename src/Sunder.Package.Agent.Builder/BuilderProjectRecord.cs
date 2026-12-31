using System.Text.Json;
using Sunder.Sdk.Packaging;

namespace Sunder.Package.Agent.Builder;

/// <summary>A local bookmark and last observed source metadata; never an authored project manifest.</summary>
#if !SUNDER_BROWSER
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
#endif
public sealed record BuilderProjectRecord(
    string Id,
    string DisplayName,
    string PackageId,
    string ProjectFolder,
    string? EntryPoint,
    BuilderProjectKind? Kind,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc)
{
    public bool SetupIncomplete { get; init; }
    public BuilderToolchainInstallation? Installation { get; init; }
}

// The native editor and Worker read the same persisted bookmark document.
// A companion gets only the projection of that document, never its paths.
#if !SUNDER_BROWSER
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
#endif
internal static class BuilderBookmarks
{
    internal const string Key = "builder.projects.v1";
    private const int CurrentDocumentVersion = 2;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    // Moving a bookmark or changing its identity invalidates a pending review.
    internal static string Identity(BuilderProjectRecord row) => Convert.ToHexStringLower(
        System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            row.Id, row.CreatedAtUtc, row.Kind, row.EntryPoint, row.ProjectFolder, row.PackageId, row.DisplayName, row.SetupIncomplete,
        })));

    internal static string Write(IReadOnlyList<BuilderProjectRecord> projects)
        => JsonSerializer.Serialize(new { Version = CurrentDocumentVersion, Projects = projects.ToArray() }, JsonOptions);

    internal static IReadOnlyList<BuilderProjectRecord> Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out var value) || !value.TryGetInt32(out var version))
            throw new JsonException("Sunder Package Maker project state is not a recognized document.");
        if (version != CurrentDocumentVersion)
            throw new InvalidOperationException($"Sunder Package Maker project state version {version} is not supported by this package version.");
        if (!root.TryGetProperty("projects", out var projects) || projects.ValueKind != JsonValueKind.Array)
            throw new JsonException("Sunder Package Maker project state does not contain a projects collection.");

        var result = projects.Deserialize<BuilderProjectRecord[]>(JsonOptions) ?? throw new JsonException("Project state is empty.");
        if (result.Any(row => row is null || string.IsNullOrWhiteSpace(row.Id) || row.DisplayName is null
                || row.PackageId is null || row.ProjectFolder is null || row.Kind is { } kind && !Enum.IsDefined(kind))
            || result.Select(row => row.Id).Distinct(StringComparer.Ordinal).Count() != result.Length)
            throw new JsonException("Sunder Package Maker bookmarks are invalid or contain duplicate row identities.");
        return result;
    }
}
