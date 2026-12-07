extern alias McpWorker;

using System.Text.Json;
using McpWorker::Sunder.Package.Agent.Mcp;
using McpWorker::Sunder.Package.Agent.Mcp.Services;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class McpConfigurationDocumentTests
{
    [Fact]
    public void OpenCodeV2ImportsServersAndReportsUnresolvedCredentialsWithoutTheirValues()
    {
        using var source = JsonDocument.Parse("""
            {"mcp":{"timeout":{"startup":45000},"servers":{
              "local":{"type":"local","command":["example","serve"],"cwd":".","disabled":true,"environment":{"MODE":"test"},"discoveryTimeout":5000,"toolTimeout":0},
              "remote":{"type":"remote","url":"https://example.com/mcp","headers":{"Authorization":"Bearer {env:TEST_ONLY}"}},
              "url":{"type":"remote","url":"https://example.com/mcp","oauth":false}
            }}}
            """);
        var result = McpConfigurationFileParser.Parse(source.RootElement, "opencode.json", null);
        Assert.Equal(["local", "url"], result.Servers.Select(entry => entry.Name));
        Assert.Equal(1, result.SkippedCount);
        var warning = Assert.Single(result.Warnings);
        Assert.Contains("unresolved credential reference", warning);
        Assert.DoesNotContain("TEST_ONLY", warning);
        var local = McpConfigurationDocument.Parse("local", "local", result.Servers[0].Json);
        Assert.False(local.Server.IsEnabled);
        Assert.Equal(".", local.Server.WorkingDirectory);
        Assert.Equal("test", local.EnvironmentVariables["MODE"]);
        Assert.Equal(5000, local.Server.DiscoveryTimeoutMilliseconds);
        Assert.Equal(0, local.Server.ToolTimeoutMilliseconds);
    }

    [Fact]
    public void TemplatesUseRealDiscoveryDefaultsAndDoNotSavePlaceholderCredentials()
    {
        using var localDocument = JsonDocument.Parse(McpConfigurationDocument.CreateLocalTemplate());
        using var remoteDocument = JsonDocument.Parse(McpConfigurationDocument.CreateRemoteTemplate());

        Assert.False(localDocument.RootElement.TryGetProperty("timeout", out _));
        Assert.False(localDocument.RootElement.TryGetProperty("discoveryTimeout", out _));
        Assert.False(localDocument.RootElement.TryGetProperty("env", out _));
        Assert.False(localDocument.RootElement.TryGetProperty("toolTimeout", out _));
        Assert.False(remoteDocument.RootElement.TryGetProperty("timeout", out _));
        Assert.False(remoteDocument.RootElement.TryGetProperty("discoveryTimeout", out _));
        Assert.False(remoteDocument.RootElement.TryGetProperty("headers", out _));
        Assert.False(remoteDocument.RootElement.TryGetProperty("toolTimeout", out _));
    }

    [Fact]
    public void FormatKeepsCredentialEditsAndDoesNotInsertConfigurationDefaults()
    {
        const string json = """{"type":"local","command":["example"],"env":{"KEEP":"","DELETE":null,"REPLACE":"new-value"}}""";
        using var original = JsonDocument.Parse(json);
        var formatted = McpConfigurationDocument.Format(json);
        using var result = JsonDocument.Parse(formatted);
        Assert.Contains('\n', formatted);
        Assert.True(JsonElement.DeepEquals(original.RootElement, result.RootElement));
    }

    [Fact]
    public void LocalTemplateStartsWithPortableNpxCommand()
    {
        var template = McpConfigurationDocument.CreateLocalTemplate();
        using var document = JsonDocument.Parse(template);

        Assert.Equal("npx", document.RootElement.GetProperty("command")[0].GetString());
    }

    [Fact]
    public void Parse_StoresSeparateDiscoveryAndToolTimeouts()
    {
        var parsed = McpConfigurationDocument.Parse(
            "server-1",
            "unity",
            """
            {
              "type": "local",
              "enabled": true,
              "command": ["relay.exe", "--mcp"],
              "discoveryTimeout": 120000,
              "toolTimeout": 300000
            }
            """);

        Assert.Null(parsed.Server.TimeoutMilliseconds);
        Assert.Equal(120000, parsed.Server.DiscoveryTimeoutMilliseconds);
        Assert.Equal(300000, parsed.Server.ToolTimeoutMilliseconds);
        Assert.Equal(120000, McpTimeoutResolver.ResolveDiscoveryTimeoutMilliseconds(parsed.Server));
        Assert.Equal(300000, McpTimeoutResolver.ResolveToolTimeoutMilliseconds(parsed.Server));
    }

    [Fact]
    public void Parse_StoresLocalEnvVariables()
    {
        var parsed = McpConfigurationDocument.Parse(
            "server-1",
            "elevenlabs",
            """
            {
              "type": "local",
              "enabled": true,
              "command": ["uvx", "elevenlabs-mcp"],
              "env": {
                "ELEVENLABS_API_KEY": "test-api-key"
              }
            }
            """);

        Assert.Contains(parsed.Server.EnvironmentVariableNames, name => name == "ELEVENLABS_API_KEY");
        Assert.Equal("test-api-key", parsed.EnvironmentVariables["ELEVENLABS_API_KEY"]);
        Assert.Null(parsed.Server.TimeoutMilliseconds);
        Assert.Null(parsed.Server.DiscoveryTimeoutMilliseconds);
        Assert.Null(parsed.Server.ToolTimeoutMilliseconds);
    }

    [Fact]
    public void BuildEditorText_EmitsEnvForLocalServers()
    {
        var parsed = McpConfigurationDocument.Parse(
            "server-1",
            "local_mcp",
            """
            {
              "type": "local",
              "enabled": true,
              "command": ["uvx", "example-mcp"],
              "env": {
                "MY_API_KEY": "<insert-your-api-key-here>"
              }
            }
            """);

        var editorText = McpConfigurationDocument.BuildEditorText(parsed.Server, parsed.Headers, parsed.EnvironmentVariables);
        using var document = JsonDocument.Parse(editorText);

        Assert.Equal("<insert-your-api-key-here>", document.RootElement.GetProperty("env").GetProperty("MY_API_KEY").GetString());
        Assert.False(document.RootElement.TryGetProperty("environment", out _));
        Assert.Contains("<insert-your-api-key-here>", editorText, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u003C", editorText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_RejectsOldLocalEnvironmentAlias()
    {
        var exception = Assert.Throws<McpManagementOperationException>(() => McpConfigurationDocument.Parse(
            "server-1",
            "legacy_env",
            """
            {
              "type": "local",
              "enabled": true,
              "command": ["uvx", "example-mcp"],
              "environment": {
                "MY_API_KEY": "legacy-api-key"
              }
            }
            """));

        Assert.Contains("'env'", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_AppliesSharedTimeoutToDiscoveryAndToolTimeouts()
    {
        var parsed = McpConfigurationDocument.Parse(
            "server-1",
            "legacy",
            """
            {
              "type": "remote",
              "enabled": true,
              "url": "https://example.com/mcp",
              "timeout": 45000
            }
            """);

        Assert.Equal(45000, parsed.Server.TimeoutMilliseconds);
        Assert.Equal(45000, parsed.Server.DiscoveryTimeoutMilliseconds);
        Assert.Equal(45000, parsed.Server.ToolTimeoutMilliseconds);
    }

    [Fact]
    public void Parse_RejectsOldOAuthClientIdAlias()
    {
        Assert.Throws<McpManagementOperationException>(() => McpConfigurationDocument.Parse(
            "server", "server",
            """{"type":"remote","url":"https://example.com/mcp","oauth":{"client_id":"old"}}"""));
    }

    [Theory]
    [InlineData("toolTimeout")]
    [InlineData("timeout")]
    public void Parse_ZeroToolTimeoutResolvesToNoLocalTimer(string propertyName)
    {
        var parsed = McpConfigurationDocument.Parse(
            "server-1",
            "unlimited",
            $$"""
            {
              "type": "remote",
              "enabled": true,
              "url": "https://example.com/mcp",
              "{{propertyName}}": 0
            }
            """);

        Assert.Equal(15_000, McpTimeoutResolver.ResolveDiscoveryTimeoutMilliseconds(parsed.Server));
        Assert.Null(McpTimeoutResolver.ResolveToolTimeoutMilliseconds(parsed.Server));
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("discoveryTimeout")]
    [InlineData("toolTimeout")]
    public void Parse_RejectsNegativeTimeoutValues(string propertyName)
    {
        var exception = Assert.Throws<McpManagementOperationException>(() => McpConfigurationDocument.Parse(
            "server-1",
            "negative",
            $$"""
            {
              "type": "remote",
              "enabled": true,
              "url": "https://example.com/mcp",
              "{{propertyName}}": -1
            }
            """));

        Assert.Contains("zero or a positive integer", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_ExplicitZeroToolTimeoutOverridesPositiveLegacyTimeout()
    {
        var parsed = McpConfigurationDocument.Parse(
            "server-1",
            "mixed",
            """
            {
              "type": "remote",
              "enabled": true,
              "url": "https://example.com/mcp",
              "timeout": 45000,
              "toolTimeout": 0
            }
            """);

        Assert.Equal(45_000, McpTimeoutResolver.ResolveDiscoveryTimeoutMilliseconds(parsed.Server));
        Assert.Null(McpTimeoutResolver.ResolveToolTimeoutMilliseconds(parsed.Server));
    }

    [Fact]
    public void Parse_NegativeToolTimeoutCannotShadowPositiveLegacyTimeout()
    {
        var exception = Assert.Throws<McpManagementOperationException>(() => McpConfigurationDocument.Parse(
            "server-1",
            "mixed-negative",
            """
            {
              "type": "remote",
              "enabled": true,
              "url": "https://example.com/mcp",
              "timeout": 45000,
              "toolTimeout": -1
            }
            """));

        Assert.Contains("'toolTimeout' must be zero or a positive integer", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_RemoteOAuthRoundTrips()
    {
        var parsed = McpConfigurationDocument.Parse(
            "server-1",
            "higgsfield",
            """
            {
              "type": "remote",
              "enabled": true,
              "url": "https://mcp.higgsfield.ai/mcp",
              "oauth": {
                "enabled": true,
                "scopes": ["openid", "email", "offline_access"],
                "clientId": "sunder-test"
              }
            }
            """);

        Assert.True(parsed.Server.OAuthEnabled);
        Assert.Equal(["openid", "email", "offline_access"], parsed.Server.OAuthScopes);
        Assert.Equal("sunder-test", parsed.Server.OAuthClientId);

        var editorText = McpConfigurationDocument.BuildEditorText(parsed.Server, parsed.Headers, parsed.EnvironmentVariables);
        using var document = JsonDocument.Parse(editorText);
        var oauth = document.RootElement.GetProperty("oauth");
        Assert.True(oauth.GetProperty("enabled").GetBoolean());
        Assert.Equal("openid", oauth.GetProperty("scopes")[0].GetString());
        Assert.Equal("sunder-test", oauth.GetProperty("clientId").GetString());
    }

    [Fact]
    public void CommandResolver_ResolvesBareCommandFromPath()
    {
        var root = Path.Combine(Path.GetTempPath(), "sunder-mcp-command-tests", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var commandPath = Path.Combine(root, OperatingSystem.IsWindows() ? "npx.CMD" : "npx");
            File.WriteAllText(commandPath, string.Empty);
            if (OperatingSystem.IsWindows())
            {
                File.WriteAllText(Path.Combine(root, "npx"), "Unix shim");
            }
            else
            {
                Assert.Null(McpCommandResolver.ResolveBareCommand("npx", root));
                File.SetUnixFileMode(commandPath, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }
            Assert.Equal(commandPath, McpCommandResolver.ResolveBareCommand("npx", root));
            Assert.Equal(commandPath, McpCommandResolver.ResolveBareCommand("npx", ".", workingDirectory: root));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void TimeoutResolver_DefaultsOnlyDiscovery()
    {
        var server = new ConfiguredMcpServerRecord();

        Assert.Equal(15_000, McpTimeoutResolver.ResolveDiscoveryTimeoutMilliseconds(server));
        Assert.Null(McpTimeoutResolver.ResolveToolTimeoutMilliseconds(server));
        Assert.Equal(15_000, McpTimeoutResolver.ResolveEffectiveTimeoutMilliseconds(null));
    }

    [Fact]
    public void TimeoutResolver_PreservesExplicitAndLegacyToolLimitsAndHandlesPersistedNonPositiveValues()
    {
        Assert.Equal(
            120_000,
            McpTimeoutResolver.ResolveToolTimeoutMilliseconds(new ConfiguredMcpServerRecord
            {
                ToolTimeoutMilliseconds = 120_000,
            }));
        Assert.Equal(
            45_000,
            McpTimeoutResolver.ResolveToolTimeoutMilliseconds(new ConfiguredMcpServerRecord
            {
                TimeoutMilliseconds = 45_000,
            }));
        Assert.Null(McpTimeoutResolver.ResolveToolTimeoutMilliseconds(new ConfiguredMcpServerRecord
        {
            ToolTimeoutMilliseconds = 0,
        }));
        Assert.Equal(45_000, McpTimeoutResolver.ResolveToolTimeoutMilliseconds(new ConfiguredMcpServerRecord
        {
            TimeoutMilliseconds = 45_000,
            ToolTimeoutMilliseconds = -1,
        }));
        Assert.Null(McpTimeoutResolver.ResolveToolTimeoutMilliseconds(new ConfiguredMcpServerRecord
        {
            TimeoutMilliseconds = -1,
        }));
    }

    [Fact]
    public void TimeoutResolver_UsesTheShorterServerAndAgentLimit()
    {
        Assert.Null(McpTimeoutResolver.ResolveToolExecutionTimeout(null, null));

        var serverOnly = Assert.IsType<McpToolExecutionTimeout>(
            McpTimeoutResolver.ResolveToolExecutionTimeout(120_000, null));
        Assert.Equal(120_000, serverOnly.Milliseconds);
        Assert.Equal(McpToolTimeoutSource.ServerConfiguration, serverOnly.Source);

        var agentOnly = Assert.IsType<McpToolExecutionTimeout>(
            McpTimeoutResolver.ResolveToolExecutionTimeout(null, 90));
        Assert.Equal(90_000, agentOnly.Milliseconds);
        Assert.Equal(McpToolTimeoutSource.AgentRequest, agentOnly.Source);

        var both = Assert.IsType<McpToolExecutionTimeout>(
            McpTimeoutResolver.ResolveToolExecutionTimeout(120_000, 30));
        Assert.Equal(30_000, both.Milliseconds);
        Assert.Equal(McpToolTimeoutSource.ServerAndAgent, both.Source);
    }

    [Fact]
    public void TimeoutResolver_ClampsConfiguredTimeouts()
    {
        var server = new ConfiguredMcpServerRecord
        {
            DiscoveryTimeoutMilliseconds = int.MaxValue,
            ToolTimeoutMilliseconds = int.MaxValue,
        };

        Assert.Equal(120_000, McpTimeoutResolver.ResolveDiscoveryTimeoutMilliseconds(server));
        Assert.Equal(1_800_000, McpTimeoutResolver.ResolveToolTimeoutMilliseconds(server));
    }

    [Fact]
    public void TransportSecurity_RejectsCredentialsOverRemoteHttp()
    {
        var server = new ConfiguredMcpServerRecord
        {
            TransportType = ConfiguredMcpTransportType.HttpSse,
            EndpointUrl = "http://mcp.example.test/events",
            HeaderNames = ["Authorization"],
        };

        var exception = Assert.Throws<McpManagementOperationException>(() =>
            McpTransportSecurity.ValidateRemoteEndpoint(server));

        Assert.Contains("must use HTTPS", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TransportSecurity_RejectsUrlUserInfo()
    {
        var server = new ConfiguredMcpServerRecord
        {
            TransportType = ConfiguredMcpTransportType.HttpSse,
            EndpointUrl = "https://user:password@mcp.example.test/events",
        };

        var exception = Assert.Throws<McpManagementOperationException>(() =>
            McpTransportSecurity.ValidateRemoteEndpoint(server));

        Assert.Contains("user-info credentials", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TransportSecurity_AllowsCredentialedLoopbackHttp()
    {
        var server = new ConfiguredMcpServerRecord
        {
            TransportType = ConfiguredMcpTransportType.HttpSse,
            EndpointUrl = "http://127.0.0.1:3000/events",
            HeaderNames = ["Authorization"],
        };

        McpTransportSecurity.ValidateRemoteEndpoint(server);
    }
}
