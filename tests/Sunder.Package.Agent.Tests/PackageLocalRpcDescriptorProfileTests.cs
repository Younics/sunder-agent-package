using System.Text.Json;
using System.Text.Json.Nodes;
using Sunder.Sdk.Rpc;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class PackageLocalRpcDescriptorProfileTests
{
    public static TheoryData<string> ContractIds => new(CurrentContractInventory.Contracts
        .Where(value => value.Exposure == "package" && value.PackageId != CurrentContractInventory.AgentId)
        .Select(value => value.ContractId));

    [Theory]
    [MemberData(nameof(ContractIds))]
    public void Descriptor_UsesStrictSemanticValueProfile(string contractId)
    {
        var relativePath = CurrentContractInventory.Find(contractId).Source;
        var descriptor = CurrentPrivateRpcDescriptors.Get(contractId);
        var bytes = descriptor.GetCanonicalUtf8();
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;

        Assert.Equal(SunderRpcProtocol.ValueSchemaProfile, descriptor.SchemaProfile);
        Assert.Equal(CurrentContractInventory.Find(contractId).Version, descriptor.Version);
        Assert.Equal(SunderRpcProtocol.ValueSchemaProfile, root.GetProperty("schemaProfile").GetString());

        var definitions = root.GetProperty("$defs");
        foreach (var definition in definitions.EnumerateObject())
        {
            Assert.DoesNotMatch("^(String|Boolean|Int32|Int64|SunderRpc.*|Nullable.*|.*List)$", definition.Name);
            InspectSchema(definition.Value, descriptor.ContractId, "#/$defs/" + definition.Name, relativePath);
        }

        Assert.Equal(
            definitions.EnumerateObject().Select(static definition => definition.Name).Order().ToArray(),
            ReachableDefinitions(root).Order().ToArray());

        var reviewed = CurrentContractRecords.Get(contractId);
        var projected = CurrentContractRecords.ProjectPrivateVersion(reviewed, "2.3.1-rc.2+Build.7");
        Assert.Equal("2.3.1-rc.2+Build.7", projected.Version);
        Assert.Equal(reviewed.AbiSha256, projected.AbiSha256);
        var restored = JsonNode.Parse(projected.GetCanonicalUtf8())!;
        restored["version"] = reviewed.Version;
        Assert.Equal(reviewed.GetCanonicalUtf8(), SunderRpcContractDescriptor.Parse(JsonSerializer.SerializeToUtf8Bytes(restored)).GetCanonicalUtf8());

        if (relativePath.Contains("Mcp", StringComparison.Ordinal))
        {
            Assert.DoesNotContain("\"chunks\"", document.RootElement.GetRawText(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PublicDescriptorVersionCannotFollowAnAutomaticPackageVersionProjection()
    {
        var id = CurrentContractInventory.Contracts.First(contract => contract.Exposure == "public").ContractId;
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => CurrentContractRecords.ProjectPrivateVersion(CurrentContractRecords.Get(id), "99.0.0"));
    }

    [Fact]
    public void DockerPresentationDescriptor_PreservesApprovedNumericStatusAndImageReferenceBounds()
    {
        var descriptor = CurrentPrivateRpcDescriptors.Get("younics.ai.agent.execution.docker.presentation");
        const string statusReference = "#/$defs/DockerImageStatus";
        const string imageDefinitionReference = "#/$defs/DockerImageDefinition";

        Assert.True(descriptor.IsValid(statusReference, JsonSerializer.SerializeToElement(0), out var firstStatusError), firstStatusError);
        Assert.True(descriptor.IsValid(statusReference, JsonSerializer.SerializeToElement(4), out var lastStatusError), lastStatusError);
        Assert.False(descriptor.IsValid(statusReference, JsonSerializer.SerializeToElement(-1), out _));
        Assert.False(descriptor.IsValid(statusReference, JsonSerializer.SerializeToElement(5), out _));
        Assert.False(descriptor.IsValid(statusReference, JsonSerializer.SerializeToElement("ready"), out _));

        foreach (var length in new[] { 1, 128, 129, 256, 511, 512 })
            Assert.True(descriptor.IsValid(imageDefinitionReference, DockerImage(new string('i', length)), out var maximumError), maximumError);
        Assert.False(descriptor.IsValid(imageDefinitionReference, DockerImage(string.Empty), out _));
        Assert.False(descriptor.IsValid(imageDefinitionReference, DockerImage(new string('i', 513)), out _));
    }

    [Fact]
    public void DescriptorInventory_UsesUnreleasedVersionsAndOnlySemanticFiniteBounds()
    {
        var descriptors = CanonicalDescriptorInventory.Read();
        var retainedMaximums = new List<string>();

        Assert.Equal(35, descriptors.Count);
        foreach (var entry in descriptors)
        {
            var descriptor = entry.Descriptor;
            var bytes = descriptor.GetCanonicalUtf8();
            using var document = JsonDocument.Parse(bytes);

            if (entry.Exposure == "public") CurrentPublicRpcDescriptors.AssertCurrent(descriptor);
            else CurrentPrivateRpcDescriptors.AssertCurrent(descriptor);
            InspectFiniteConstraints(
                document.RootElement,
                descriptor.ContractId,
                "#",
                retainedMaximums);
        }

        Assert.Equal(
            new[]
            {
                "younics.ai.agent.behavior.loop:#/$defs/CYounics_Ai_Agent_Run_Control_RunControl_ServiceReference/properties/activationEpoch=9007199254740991",
                "younics.ai.agent.behavior.loop:#/$defs/CYounics_Ai_Agent_Run_Control_RunControl_ServiceReference/properties/sessionGeneration=9007199254740991",
                "younics.ai.agent.chat.provider:#/$defs/AgentChatErrorEvent/properties/retryAfterMilliseconds/oneOf/1=900000",
                "younics.ai.agent.execution.commands:#/$defs/ExecutionCommandsReadCommandRequest/properties/maximumCharacters=51200",
                "younics.ai.agent.execution.commands:#/$defs/ExecutionCommandsReadCommandRequest/properties/waitMilliseconds=20000",
                "younics.ai.agent.execution.target:#/$defs/AgentFileReadRequest/properties/limit/oneOf/1=2000",
                "younics.ai.agent.execution.target:#/$defs/AgentFileSearchRequest/properties/limit/oneOf/1=1000",
                "younics.ai.agent.owner.runtime:#/$defs/AgentChatSnapshotRequest/properties/initialTranscriptLimit=500",
                "younics.ai.agent.owner.runtime:#/$defs/AgentCompactTranscriptRequest/properties/limit=500",
                "younics.ai.agent.owner.runtime:#/$defs/AgentRunRetryState/properties/attempt=11",
                "younics.ai.agent.owner.runtime:#/$defs/AgentSessionInputStatus/properties/pendingSteers=32",
                "younics.ai.agent.owner.runtime:#/$defs/AgentSessionInputStatus/properties/queuedTurns=32",
                "younics.ai.agent.owner.runtime:#/$defs/AgentTranscriptActivityMembersRequest/properties/limit=200",
                "younics.ai.agent.owner.runtime:#/$defs/AgentTranscriptAroundTurnRequest/properties/afterLimit=30",
                "younics.ai.agent.owner.runtime:#/$defs/AgentTranscriptAroundTurnRequest/properties/beforeLimit=30",
                "younics.ai.agent.owner.runtime:#/$defs/AgentTranscriptPageRequest/properties/limit=500",
                "younics.ai.agent.owner.runtime:#/$defs/HistorySearchRequest/properties/limit=100",
                "younics.ai.agent.owner.runtime:#/$defs/HistorySearchStateRequest/properties/limit=200",
                "younics.ai.agent.prompt.context.contributor:#/$defs/CYounics_Ai_Agent_Execution_Target_ExecutionTarget_ServiceReference/properties/activationEpoch=9007199254740991",
                "younics.ai.agent.prompt.context.contributor:#/$defs/CYounics_Ai_Agent_Execution_Target_ExecutionTarget_ServiceReference/properties/sessionGeneration=9007199254740991",
                "younics.ai.agent.run.control:#/$defs/AgentChatErrorEvent/properties/retryAfterMilliseconds/oneOf/1=900000",
                "younics.ai.agent.run.control:#/$defs/RunControlListRecentTurnsRequest/properties/limit=100",
                "younics.ai.agent.runtime.catalog:#/$defs/AgentCompactTranscriptRequest/properties/limit=500",
                "younics.ai.agent.runtime.catalog:#/$defs/AgentRunRetryState/properties/attempt=11",
                "younics.ai.agent.runtime.catalog:#/$defs/AgentTranscriptActivityMembersRequest/properties/limit=200",
                "younics.ai.agent.runtime.catalog:#/$defs/RuntimeCatalogListRecentTranscriptHeadersRequest/properties/limit=1000",
                "younics.ai.agent.runtime.catalog:#/$defs/RuntimeCatalogListRecentTurnsRequest/properties/limit=1000",
                "younics.ai.agent.runtime.catalog:#/$defs/RuntimeCatalogListTranscriptHeadersAfterRequest/properties/limit=1000",
                "younics.ai.agent.runtime.catalog:#/$defs/RuntimeCatalogListTranscriptHeadersBeforeRequest/properties/limit=1000",
                "younics.ai.agent.runtime.catalog:#/$defs/RuntimeCatalogListTurnsAfterRequest/properties/limit=1000",
                "younics.ai.agent.runtime.catalog:#/$defs/RuntimeCatalogListTurnsBeforeRequest/properties/limit=1000",
                "younics.ai.agent.tool.execution.observed:#/$defs/CYounics_Ai_Agent_Execution_Target_ExecutionTarget_ServiceReference/properties/activationEpoch=9007199254740991",
                "younics.ai.agent.tool.execution.observed:#/$defs/CYounics_Ai_Agent_Execution_Target_ExecutionTarget_ServiceReference/properties/sessionGeneration=9007199254740991",
                "younics.ai.agent.tool.source:#/$defs/CYounics_Ai_Agent_Execution_Target_ExecutionTarget_ServiceReference/properties/activationEpoch=9007199254740991",
                "younics.ai.agent.tool.source:#/$defs/CYounics_Ai_Agent_Execution_Target_ExecutionTarget_ServiceReference/properties/sessionGeneration=9007199254740991",
                "younics.ai.agent.tools.browser.surface:#/$defs/BrowserRequest/properties/height/oneOf/1=2048",
                "younics.ai.agent.tools.browser.surface:#/$defs/BrowserRequest/properties/width/oneOf/1=2048",
                "younics.ai.agent.workspace.execution.resolver:#/$defs/CYounics_Ai_Agent_Execution_Target_ExecutionTarget_ServiceReference/properties/activationEpoch=9007199254740991",
                "younics.ai.agent.workspace.execution.resolver:#/$defs/CYounics_Ai_Agent_Execution_Target_ExecutionTarget_ServiceReference/properties/sessionGeneration=9007199254740991",
                "younics.ai.agent.subagents.owner:#/$defs/Imported_9f4995b4605e57b98b9f7161dee20b198d95eb47c2127fec7024762fcb173cd0/properties/limit=200",
                "younics.ai.agent.subagents.owner:#/$defs/Imported_d38fa909840b57f7d589b4ccf9958cce60e6ea719f595b3ea5917b7588d86eba/properties/limit=500",
                "younics.ai.agent.subagents.owner:#/$defs/ManagementAroundTurnRequest/properties/afterLimit=30",
                "younics.ai.agent.subagents.owner:#/$defs/ManagementAroundTurnRequest/properties/beforeLimit=30",
                "younics.ai.agent.subagents.owner:#/$defs/ManagementRecentTurnsRequest/properties/limit=500",
                "younics.ai.agent.subagents.owner:#/$defs/ManagementTurnsAfterRequest/properties/limit=500",
                "younics.ai.agent.subagents.owner:#/$defs/ManagementTurnsBeforeRequest/properties/limit=500",
            }.Order(StringComparer.Ordinal),
            retainedMaximums.Order(StringComparer.Ordinal));
    }

    private static void InspectSchema(JsonElement value, string contractId, string schemaPath, string relativePath)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            if (value.TryGetProperty("logicalType", out var logicalType))
            {
                Assert.Equal("content-reference", logicalType.GetString());
            }
            if (value.TryGetProperty("type", out var type)
                && type.ValueKind == JsonValueKind.String
                && type.GetString() == "number")
            {
                Assert.True(
                    value.TryGetProperty("format", out var format)
                    && format.GetString() is "float32" or "float64",
                    $"Bare number schema in {relativePath}: {value.GetRawText()}");
            }
            if (value.TryGetProperty("enum", out var enumValues))
            {
                AssertExactEnum(value, enumValues, contractId, schemaPath);
            }
            foreach (var limitName in new[] { "maxItems", "maxProperties", "maxDecodedBytes" })
            {
                Assert.False(
                    value.TryGetProperty(limitName, out _),
                    $"Transport limit '{limitName}' in {relativePath}: {value.GetRawText()}");
            }
            if (value.TryGetProperty("maxLength", out var maximumLength))
            {
                AssertExactTextBounds(value, contractId, schemaPath, maximumLength);
            }
            Assert.False(
                value.TryGetProperty("minLength", out var minimumLength) && minimumLength.GetInt32() == 0,
                $"Tautological minLength in {relativePath}: {value.GetRawText()}");
            Assert.False(
                value.TryGetProperty("minItems", out var minimumItems) && minimumItems.GetInt32() == 0,
                $"Tautological minItems in {relativePath}: {value.GetRawText()}");
            Assert.False(
                value.TryGetProperty("minProperties", out var minimumProperties) && minimumProperties.GetInt32() == 0,
                $"Tautological minProperties in {relativePath}: {value.GetRawText()}");
            foreach (var property in value.EnumerateObject())
            {
                InspectSchema(property.Value, contractId, $"{schemaPath}/{property.Name}", relativePath);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                InspectSchema(item, contractId, schemaPath, relativePath);
            }
        }
    }

    private static void InspectFiniteConstraints(
        JsonElement value,
        string contractId,
        string schemaPath,
        List<string> retainedMaximums)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var limitName in new[] { "maxItems", "maxProperties", "maxDecodedBytes" })
            {
                Assert.False(
                    value.TryGetProperty(limitName, out _),
                    $"Transport limit '{limitName}' at {contractId}:{schemaPath}.");
            }
            if (value.TryGetProperty("maxLength", out var maximumLength))
            {
                AssertExactTextBounds(value, contractId, schemaPath, maximumLength);
            }
            Assert.False(
                value.TryGetProperty("minLength", out var minimumLength) && minimumLength.GetInt32() == 0,
                $"Tautological minLength at {contractId}:{schemaPath}.");
            Assert.False(
                value.TryGetProperty("minItems", out var minimumItems) && minimumItems.GetInt32() == 0,
                $"Tautological minItems at {contractId}:{schemaPath}.");
            Assert.False(
                value.TryGetProperty("minProperties", out var minimumProperties) && minimumProperties.GetInt32() == 0,
                $"Tautological minProperties at {contractId}:{schemaPath}.");
            if (value.TryGetProperty("maximum", out var maximum))
            {
                // Natural CLR integers retain representation bounds; additional
                // finite paging bounds come from the reviewed owning source models.
                if (value.TryGetProperty("enum", out var enumeration))
                {
                    Assert.Equal(enumeration.EnumerateArray().Max(item => item.GetInt64()), maximum.GetInt64());
                    Assert.Equal(enumeration.EnumerateArray().Min(item => item.GetInt64()), value.GetProperty("minimum").GetInt64());
                }
                else if (!(maximum.TryGetInt64(out var bound) && bound == int.MaxValue
                    && value.TryGetProperty("minimum", out var minimum) && minimum.GetInt64() == int.MinValue))
                    retainedMaximums.Add($"{contractId}:{schemaPath}={maximum.GetRawText()}");
            }
            foreach (var property in value.EnumerateObject())
            {
                InspectFiniteConstraints(
                    property.Value,
                    contractId,
                    $"{schemaPath}/{property.Name}",
                    retainedMaximums);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in value.EnumerateArray())
            {
                InspectFiniteConstraints(item, contractId, $"{schemaPath}/{index++}", retainedMaximums);
            }
        }
    }

    private static void AssertExactEnum(
        JsonElement value,
        JsonElement enumValues,
        string contractId,
        string schemaPath)
    {
        if (contractId == "younics.ai.agent.subagents.owner" && schemaPath == "#/$defs/WorkspaceSubagentOperation")
        {
            Assert.Equal("integer", value.GetProperty("type").GetString());
            Assert.Equal([0, 1, 2, 3], enumValues.EnumerateArray().Select(static item => item.GetInt32()));
            return;
        }

        if (contractId == "younics.ai.agent.execution.docker.presentation"
            && schemaPath == "#/$defs/DockerImageStatus"
            || contractId == "younics.ai.agent.subagents.owner"
            && schemaPath == "#/$defs/Imported_a64c14b66d1fcf1c01a5f2626a91c30c5bcc47b2d5bfd7cb24efb806eb73775a")
        {
            Assert.Equal("integer", value.GetProperty("type").GetString());
            Assert.Equal([0, 1, 2, 3, 4], enumValues.EnumerateArray().Select(static item => item.GetInt32()));
            return;
        }

        Assert.Equal("string", value.GetProperty("type").GetString());
        Assert.All(enumValues.EnumerateArray(), static item =>
            Assert.Equal(JsonValueKind.String, item.ValueKind));
    }

    private static void AssertExactTextBounds(
        JsonElement value,
        string contractId,
        string schemaPath,
        JsonElement maximumLength)
    {
        if (contractId == "younics.ai.agent.owner.runtime"
            && schemaPath.StartsWith("#/$defs/AgentChat", StringComparison.Ordinal))
        {
            Assert.False(value.TryGetProperty("minLength", out _));
            Assert.Equal(schemaPath switch
            {
                "#/$defs/AgentChatPreferencesUpdate/properties/expectedRuntimeInstanceId" => 32,
                "#/$defs/AgentChatPreferencesRequest/properties/workspaceId/oneOf/1" or
                "#/$defs/AgentChatSelection/properties/profileId/oneOf/1" or
                "#/$defs/AgentChatSelection/properties/workspaceId/oneOf/1" => 4096,
                _ => throw new InvalidOperationException("Unreviewed owner text bound: " + schemaPath),
            }, maximumLength.GetInt32());
            return;
        }
        if (contractId == "younics.ai.agent.provider.openai.management"
            && schemaPath == "#/$defs/ManagementRenameAccountRequest/properties/nickname")
        {
            // An empty nickname restores the account's default label.
            Assert.False(value.TryGetProperty("minLength", out _));
            Assert.Equal(64, maximumLength.GetInt32());
            return;
        }
        var expected = (Minimum: 64, Maximum: 64);
        if (contractId == "younics.ai.agent.session.submissions")
        {
            if (schemaPath == "#/$defs/AgentSubmissionStatus/properties/responsePreview/oneOf/1")
            {
                Assert.False(value.TryGetProperty("minLength", out _));
                Assert.Equal(8000, maximumLength.GetInt32());
                return;
            }
            expected = schemaPath switch
            {
                "#/$defs/AgentSubmissionRequest/properties/workspaceId" or "#/$defs/AgentSubmissionRequest/properties/profileId" => (1, 256),
                "#/$defs/AgentSubmissionRequest/properties/message" => (1, 65536),
                _ => throw new InvalidOperationException("Unreviewed submission text bound: " + schemaPath),
            };
        }
        if (contractId == "younics.ai.agent.execution.docker.presentation"
            && schemaPath == "#/$defs/DockerImageDefinition/properties/imageReference")
            expected = (1, 512);
        if (schemaPath.Contains("_ServiceReference/properties/", StringComparison.Ordinal))
        {
            Assert.Contains(contractId, new[] { "younics.ai.agent.behavior.loop", "younics.ai.agent.prompt.context.contributor",
                "younics.ai.agent.tool.execution.observed", "younics.ai.agent.tool.source", "younics.ai.agent.workspace.execution.resolver" });
            var reference = contractId == "younics.ai.agent.behavior.loop"
                ? "CYounics_Ai_Agent_Run_Control_RunControl_ServiceReference"
                : "CYounics_Ai_Agent_Execution_Target_ExecutionTarget_ServiceReference";
            Assert.StartsWith("#/$defs/" + reference + "/properties/", schemaPath, StringComparison.Ordinal);
            expected = schemaPath.Split('/').Last() switch
            {
                "abiSha256" or "descriptorSha256" => (64, 64),
                "contractId" or "packageId" or "providerId" => (1, 128),
                "contractVersion" or "packageVersion" => (5, 256),
                "endpoint" => (1, 256),
                _ => throw new InvalidOperationException("Unreviewed service-reference text bound: " + schemaPath),
            };
        }
        Assert.Equal(expected.Maximum, maximumLength.GetInt32());
        Assert.Equal(expected.Minimum, value.GetProperty("minLength").GetInt32());
    }

    private static JsonElement DockerImage(string imageReference)
        => JsonSerializer.SerializeToElement(new
        {
            imageReference,
            status = 0,
            lastPulledAtUtc = (string?)null,
            lastMessage = (string?)null,
        });

    private static HashSet<string> ReachableDefinitions(JsonElement root)
    {
        var definitions = root.GetProperty("$defs");
        var reachable = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<string>();
        foreach (var service in root.GetProperty("services").EnumerateObject())
        {
            foreach (var method in service.Value.GetProperty("methods").EnumerateObject())
            {
                AddReferences(method.Value, pending);
            }
        }

        while (pending.TryDequeue(out var name))
        {
            Assert.True(definitions.TryGetProperty(name, out var definition), $"Missing definition '{name}'.");
            if (reachable.Add(name))
            {
                AddReferences(definition, pending);
            }
        }
        return reachable;
    }

    private static void AddReferences(JsonElement value, Queue<string> pending)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            if (value.TryGetProperty("$ref", out var reference))
            {
                const string prefix = "#/$defs/";
                var text = reference.GetString();
                Assert.StartsWith(prefix, text, StringComparison.Ordinal);
                pending.Enqueue(text![prefix.Length..]);
            }
            foreach (var property in value.EnumerateObject())
            {
                AddReferences(property.Value, pending);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                AddReferences(item, pending);
            }
        }
    }
}
