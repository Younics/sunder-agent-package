using Sunder.Sdk.Settings;

namespace Sunder.Package.Agent.Provider.OpenAI;

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
public static class OpenAiProviderConfiguration
{
    public const string ApiKeySecretKey = "auth.apiKey";
    public const string UtilityModelKey = "utility.modelId";
    public const string DefaultUtilityModelId = "openai/gpt-5.6-luna";

    public static IReadOnlyList<PackageSettingsOption> UtilityModelOptions => OpenAiModelCatalog.UtilityModelOptions;

    internal static OpenAiUtilityModelSelection UtilityModelSelection { get; } = new(
        UtilityModelKey,
        DefaultUtilityModelId,
        OpenAiModelCatalog.UtilityModelOptions);

    public static PackageSettingsSchema Schema { get; } = new(
        "Configure how the Agent package authenticates and talks to OpenAI models.",
        [
            new PackageSettingsSection(
                "authentication",
                "Authentication",
                "Choose which connection pays for chat.",
                [
                    new PackageSettingsField(
                        OpenAiAuthMode.ConfigurationKey,
                        "Chat billing",
                        PackageSettingsFieldKind.Select,
                        description: "Use your ChatGPT plan or bill the stored API key.",
                        isRequired: true,
                        defaultValue: OpenAiAuthMode.CodexConnected,
                        options:
                        [
                            new PackageSettingsOption(OpenAiAuthMode.CodexConnected, "Subscription"),
                            new PackageSettingsOption(OpenAiAuthMode.ApiKey, "API key"),
                        ]
                    ),
                    new PackageSettingsField(
                        ApiKeySecretKey,
                        "API key",
                        PackageSettingsFieldKind.Secret,
                        description: "Optional for embeddings. Used for chat only when API-key billing is selected.",
                        placeholder: "sk-..."
                    )
                ]
            ),
            new PackageSettingsSection(
                "utility",
                "Utility model",
                "Choose the model used to name sessions from the first message.",
                [
                    new PackageSettingsField(
                        UtilityModelSelection.ConfigurationKey,
                        "Utility model",
                        PackageSettingsFieldKind.Text,
                        description: "Used for short background tasks, not regular agent replies.",
                        isRequired: true,
                        defaultValue: UtilityModelSelection.DefaultModelId),
                ])
        ]
    );

}
