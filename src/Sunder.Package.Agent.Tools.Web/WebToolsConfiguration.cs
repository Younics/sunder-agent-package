using Sunder.Sdk.Settings;

namespace Sunder.Package.Agent.Tools.Web;

public static class WebToolsConfiguration
{
    public static PackageSettingsSchema Schema { get; } = new(
        "Configure web search providers, defaults, and optional credentials for the Agent web tools.",
        [
            new PackageSettingsSection(
                "search",
                "Search Defaults",
                "Set shared defaults for the canonical web_search tool.",
                [
                    new PackageSettingsField(
                        "search.provider",
                        "Search provider",
                        PackageSettingsFieldKind.Select,
                        description: "Auto can send a query to Parallel, Exa, Tavily, Firecrawl or TinyFish. It keeps a working provider for this chat and switches on a confirmed limit. Choose one provider to keep every search with it.",
                        defaultValue: "auto",
                        options:
                        [
                            new PackageSettingsOption("auto", "Auto"),
                            new PackageSettingsOption("exa", "Exa"),
                            new PackageSettingsOption("parallel", "Parallel"),
                            new PackageSettingsOption("tavily", "Tavily"),
                            new PackageSettingsOption("firecrawl", "Firecrawl"),
                            new PackageSettingsOption("tinyfish", "TinyFish"),
                        ]),
                    new PackageSettingsField(
                        "search.maxResults.default",
                        "Default max results",
                        PackageSettingsFieldKind.Text,
                        description: "Default maximum number of web search results returned when a request does not specify one.",
                        defaultValue: "5",
                        placeholder: "5"
                    )
                ]
            ),
            new PackageSettingsSection(
                "secrets",
                "Secrets",
                "Optional credentials for higher search limits. Each service also offers limited search without a key.",
                [
                    new PackageSettingsField(
                        "search.exa.apiKey",
                        "Optional Exa API key",
                        PackageSettingsFieldKind.Secret,
                        description: "Optional. Uses your Exa account for Exa searches and makes Exa the preferred provider in Auto mode.",
                        placeholder: "exa_..."
                    ),
                    new PackageSettingsField(
                        "search.parallel.apiKey",
                        "Optional Parallel API key",
                        PackageSettingsFieldKind.Secret,
                        description: "Optional. Uses your Parallel account for Parallel searches; otherwise searches use Parallel's free MCP allowance."),
                    new PackageSettingsField("search.tavily.apiKey", "Optional Tavily API key", PackageSettingsFieldKind.Secret,
                        description: "Uses your Tavily account for Tavily searches."),
                    new PackageSettingsField("search.firecrawl.apiKey", "Optional Firecrawl API key", PackageSettingsFieldKind.Secret,
                        description: "Uses your Firecrawl account for Firecrawl searches."),
                    new PackageSettingsField("search.tinyfish.apiKey", "Optional TinyFish API key", PackageSettingsFieldKind.Secret,
                        description: "Uses your TinyFish account for TinyFish searches.")
                ]
            )
        ]
    );
}
