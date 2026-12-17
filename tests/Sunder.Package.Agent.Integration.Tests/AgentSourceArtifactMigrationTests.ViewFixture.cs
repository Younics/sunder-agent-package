using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed partial class AgentSourceArtifactMigrationTests
{
    [AgentPublicSourceMigrationFact]
    public async Task GeneratedAppViewFixture_ExercisesSourceRoles()
    {
        // Shell exercises the same fixture with its separately selected role test.
        string[] families =
        [
            "Agent", "Builder", "Execution.Docker", "Execution.Local", "Mcp", "Memory.Semantic",
            "Provider.Anthropic", "Provider.Gemini", "Provider.LMStudio", "Provider.OpenAI", "Skills", "Subagents",
        ];
        foreach (var family in families)
            await VerifySourceGeneratedAppView(family);
    }

    private static Task VerifySourceGeneratedAppView(string family)
        => VerifyInArtifactDirectory(root =>
        {
            CopyDirectory(SingleProjectRoleOutput(CanonicalPackageRoles.Source(family), "app"), SingleProjectRoleOutput(root, "app"));
            return VerifyGeneratedAppView(root, family);
        });
}
