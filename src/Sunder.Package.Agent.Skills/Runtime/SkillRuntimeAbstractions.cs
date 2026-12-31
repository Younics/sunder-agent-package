using Sunder.Package.Agent.Shared.Importing;
using Sunder.Package.Agent.Skills.Services;

namespace Sunder.Package.Agent.Skills.Runtime;

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
internal interface ISkillManagementGateway
{
    event Action? SkillsChanged;
    Task<IReadOnlyList<InstalledSkillRecord>> ListAsync(CancellationToken cancellationToken = default);
    Task<ImportPreview> PreviewGitHubAsync(
        string url,
        CancellationToken cancellationToken = default);
    Task<ImportPreview> PreviewCommonAsync(
        CancellationToken cancellationToken = default);
    Task<ImportPreview> PreviewLocalAsync(
        string folderPath,
        CancellationToken cancellationToken = default);
    Task<ImportPreview> PreviewFileAsync(string name, Stream source, CancellationToken cancellationToken)
        => throw new NotSupportedException("This connection does not support file imports.");
    Task<IReadOnlyList<InstalledSkillRecord>> ApplyImportAsync(Guid id, IReadOnlyList<int> indexes, CancellationToken cancellationToken = default);
    Task DiscardImportAsync(Guid id, CancellationToken cancellationToken = default);
    Task DeleteAsync(string skillId, CancellationToken cancellationToken = default);
}
