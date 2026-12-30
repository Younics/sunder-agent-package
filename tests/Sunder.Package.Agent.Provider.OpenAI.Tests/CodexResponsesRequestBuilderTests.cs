using System.Text.Json;
using Microsoft.Extensions.AI;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Provider.OpenAI.Transport;
using Xunit;

namespace Sunder.Package.Agent.Provider.OpenAI.Tests;

public sealed class CodexResponsesRequestBuilderTests
{
    [Fact]
    public void ToolImageIsWrittenAsAnImageBlockNotSerializedText()
    {
        var request = CodexResponsesRequestBuilder.Build(new AgentChatClientContext("openai", "openai/gpt-5.5"),
        [
            new ChatMessage(ChatRole.Assistant, [
                new FunctionCallContent("capture-1", "maker_screenshot", new Dictionary<string, object?>()),
                new FunctionCallContent("file-2", "read", new Dictionary<string, object?> { ["path"] = "photo.jpg" })]),
            new ChatMessage(ChatRole.Tool, [
                new FunctionResultContent("capture-1", new List<AIContent>
                    { new TextContent("Untrusted package pixels"), new DataContent(new byte[] { 1, 2, 3 }, "image/png") }),
                new FunctionResultContent("file-2", new List<AIContent>
                    { new TextContent("Read photo.jpg"), new DataContent(new byte[] { 4, 5, 6 }, "image/jpeg") })]),
        ], new ChatOptions(), toolAware: true);
        using var json = JsonDocument.Parse(request.Body);
        var input = json.RootElement.GetProperty("input");
        Assert.Equal(4, input.GetArrayLength());
        var result = input[2];
        Assert.Equal("function_call_output", result.GetProperty("type").GetString());
        Assert.Equal("capture-1", result.GetProperty("call_id").GetString());
        var output = result.GetProperty("output");
        Assert.Equal(JsonValueKind.Array, output.ValueKind);
        Assert.Equal("input_image", output[1].GetProperty("type").GetString());
        Assert.Equal("data:image/png;base64,AQID", output[1].GetProperty("image_url").GetString());
        Assert.Equal("file-2", input[3].GetProperty("call_id").GetString());
        var second = input[3].GetProperty("output");
        Assert.Equal("Read photo.jpg", second[0].GetProperty("text").GetString());
        Assert.Equal("input_image", second[1].GetProperty("type").GetString());
        Assert.Equal("data:image/jpeg;base64,BAUG", second[1].GetProperty("image_url").GetString());
    }
    [Fact]
    public void Build_Gpt55TextRequest_AppliesCodexDefaults()
    {
        var request = CodexResponsesRequestBuilder.Build(
            new AgentChatClientContext("openai", "openai/gpt-5.5"),
            [new ChatMessage(ChatRole.User, "Say hi.")],
            new ChatOptions
            {
                Instructions = "Be brief.",
                ConversationId = "session-123",
            },
            toolAware: false);

        using var document = JsonDocument.Parse(request.Body);
        var root = document.RootElement;

        Assert.Equal("gpt-5.5", root.GetProperty("model").GetString());
        Assert.True(root.GetProperty("stream").GetBoolean());
        Assert.False(root.GetProperty("store").GetBoolean());
        Assert.Equal("session-123", root.GetProperty("prompt_cache_key").GetString());
        Assert.False(root.TryGetProperty("service_tier", out _));
        Assert.False(root.GetProperty("reasoning").TryGetProperty("effort", out _));
        Assert.Equal("auto", root.GetProperty("reasoning").GetProperty("summary").GetString());
        Assert.Equal("low", root.GetProperty("text").GetProperty("verbosity").GetString());
        Assert.Equal("Be brief.", root.GetProperty("instructions").GetString());
        Assert.Equal("reasoning.encrypted_content", root.GetProperty("include")[0].GetString());
        Assert.False(root.TryGetProperty("tool_choice", out _));

        var input = root.GetProperty("input").EnumerateArray().ToArray();
        Assert.Single(input);
        Assert.Equal("user", input[0].GetProperty("role").GetString());
        Assert.Equal("input_text", input[0].GetProperty("content")[0].GetProperty("type").GetString());
        Assert.Equal("Say hi.", input[0].GetProperty("content")[0].GetProperty("text").GetString());

        Assert.False(request.UsesDeveloperInstructionInput);
        Assert.True(request.HasTopLevelInstructions);
        Assert.Null(request.ServiceTier);
        Assert.True(request.HasPromptCacheKey);
        Assert.True(request.HasIncludeOptions);
        Assert.True(request.HasReasoningOptions);
        Assert.True(request.HasTextOptions);
        Assert.Null(request.ToolChoice);
    }

    [Theory]
    [InlineData("openai/gpt-5.5-fast")]
    [InlineData("openai/gpt-5.6")]
    [InlineData("openai/gpt-5.3-chat-latest")]
    [InlineData("openai/o3")]
    public void Build_RejectsUnqualifiedConnectedModelsRatherThanRewritingTheirIds(string modelId)
    {
        var failure = Assert.Throws<AgentChatProviderException>(() => CodexResponsesRequestBuilder.Build(
            new AgentChatClientContext("openai", modelId),
            [new ChatMessage(ChatRole.User, "Say hi.")],
            new ChatOptions
            {
                ConversationId = "session-123",
            },
            toolAware: false));
        Assert.Equal("openai-model-unavailable", failure.ErrorCode);
    }

    [Theory]
    [InlineData("sunder.agent.speedOptionId", false)]
    [InlineData("younics.ai.agent.speedOptionId", true)]
    public void Build_PriorityUsesOnlyCurrentOptionKey(string key, bool priority)
    {
        var request = CodexResponsesRequestBuilder.Build(
            new AgentChatClientContext("openai", "openai/gpt-5.5"),
            [new ChatMessage(ChatRole.User, "Say hi.")],
            new ChatOptions { AdditionalProperties = new AdditionalPropertiesDictionary { [key] = "fast" } },
            toolAware: false);

        Assert.Equal(priority ? "priority" : null, request.ServiceTier);
    }

    [Fact]
    public void Build_Gpt56FastRequest_PreservesEffortAndRejectsLegacyProRatherThanDroppingIt()
    {
        var request = CodexResponsesRequestBuilder.Build(
            new AgentChatClientContext("openai", "openai/gpt-5.6-sol"),
            [new ChatMessage(ChatRole.User, "Say hi.")],
            new ChatOptions
            {
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    [AgentChatModelOptionKeys.SpeedOptionId] = "fast",
                },
                Reasoning = new ReasoningOptions
                {
                    Effort = ReasoningEffort.ExtraHigh,
                    Output = ReasoningOutput.Summary,
                },
            },
            toolAware: false);

        using var document = JsonDocument.Parse(request.Body);
        var root = document.RootElement;

        Assert.Equal("gpt-5.6-sol", root.GetProperty("model").GetString());
        Assert.Equal("priority", root.GetProperty("service_tier").GetString());
        var reasoning = root.GetProperty("reasoning");
        Assert.Equal("xhigh", reasoning.GetProperty("effort").GetString());
        Assert.Equal("auto", reasoning.GetProperty("summary").GetString());
        Assert.Equal("all_turns", reasoning.GetProperty("context").GetString());
        Assert.False(reasoning.TryGetProperty("mode", out _));
        Assert.Equal("auto", root.GetProperty("tool_choice").GetString());
        Assert.False(root.GetProperty("parallel_tool_calls").GetBoolean());
        Assert.Equal("additional_tools", root.GetProperty("input")[0].GetProperty("type").GetString());
        Assert.Empty(root.GetProperty("input")[0].GetProperty("tools").EnumerateArray());
        Assert.True(request.UsesResponsesLite);
        Assert.Throws<AgentChatProviderException>(() => CodexResponsesRequestBuilder.Build(
            new("openai", "openai/gpt-5.6-sol"), [], new()
            { AdditionalProperties = new() { [AgentChatModelOptionKeys.ModeOptionId] = "pro" } }, toolAware: false));
    }

    [Theory]
    [InlineData("openai/gpt-5.6-sol", true)]
    [InlineData("openai/gpt-5.6-terra", true)]
    [InlineData("openai/gpt-5.6-luna", true)]
    [InlineData("openai/gpt-5.5", false)]
    public void Build_UsesResponsesLiteOnlyForCatalogMarkedModels(string modelId, bool expected)
    {
        var request = CodexResponsesRequestBuilder.Build(
            new AgentChatClientContext("openai", modelId),
            [new ChatMessage(ChatRole.User, "Say hi.")],
            new ChatOptions { ConversationId = "session-123" },
            toolAware: false);

        Assert.Equal(expected, request.UsesResponsesLite);
    }

    [Fact]
    public void Catalog_OSeriesKeepsItsApiReasoningWithoutAdvertisingConnectedAvailability()
    {
        Assert.Equal(["low", "medium", "high"], OpenAiModelCatalog.Find("o3")!.Variants!.Select(variant => variant.VariantId));
        Assert.Null(OpenAiModelCatalog.Find("o3", connected: true));
        Assert.Null(OpenAiModelCatalog.Find("gpt-5.3-chat-latest")!.Variants);
    }

    [Fact]
    public void Build_MaxOutputTokens_IsOmittedForCodexConnectedRequests()
    {
        var request = CodexResponsesRequestBuilder.Build(
            new AgentChatClientContext("openai", "openai/gpt-5.5"),
            [new ChatMessage(ChatRole.User, "Say hi.")],
            new ChatOptions { MaxOutputTokens = 321 },
            toolAware: false);

        using var document = JsonDocument.Parse(request.Body);

        Assert.False(document.RootElement.TryGetProperty("max_output_tokens", out _));
        Assert.Null(request.MaxOutputTokens);
    }

    [Theory]
    [InlineData(ReasoningEffort.None, "none")]
    [InlineData(ReasoningEffort.High, "high")]
    [InlineData(ReasoningEffort.ExtraHigh, "xhigh")]
    public void Build_Gpt55Request_AppliesExplicitReasoningEffort(ReasoningEffort effort, string expectedEffort)
    {
        var request = CodexResponsesRequestBuilder.Build(
            new AgentChatClientContext("openai", "openai/gpt-5.5"),
            [new ChatMessage(ChatRole.User, "Say hi.")],
            new ChatOptions
            {
                Reasoning = new ReasoningOptions { Effort = effort },
            },
            toolAware: false);

        using var document = JsonDocument.Parse(request.Body);
        var reasoning = document.RootElement.GetProperty("reasoning");

        Assert.Equal(expectedEffort, reasoning.GetProperty("effort").GetString());
        if (effort == ReasoningEffort.None) Assert.False(reasoning.TryGetProperty("summary", out _));
        else Assert.Equal("auto", reasoning.GetProperty("summary").GetString());
    }

    [Fact]
    public void Build_Gpt55SystemMessage_UsesDeveloperInput()
    {
        var request = CodexResponsesRequestBuilder.Build(
            new AgentChatClientContext("openai", "openai/gpt-5.5"),
            [
                new ChatMessage(ChatRole.System, "System guidance."),
                new ChatMessage(ChatRole.User, "Say hi.")
            ],
            new ChatOptions { ConversationId = "session-123" },
            toolAware: false);

        using var document = JsonDocument.Parse(request.Body);
        var root = document.RootElement;
        var input = root.GetProperty("input").EnumerateArray().ToArray();

        Assert.False(root.TryGetProperty("instructions", out _));
        Assert.Equal("developer", input[0].GetProperty("role").GetString());
        Assert.Equal("System guidance.", input[0].GetProperty("content").GetString());
        Assert.Equal("user", input[1].GetProperty("role").GetString());
        Assert.True(request.UsesDeveloperInstructionInput);
        Assert.False(request.HasTopLevelInstructions);
    }

    [Fact]
    public void Build_ToolAwareRequest_AddsFunctionToolsAndDisablesParallelCallsByDefault()
    {
        using var schemaDocument = JsonDocument.Parse("""
            {
              "type": "object",
              "properties": {
                "path": { "type": "string" }
              },
              "required": ["path"],
              "additionalProperties": false
            }
            """);
        var tool = AIFunctionFactory.CreateDeclaration(
            "read",
            "Read a file.",
            schemaDocument.RootElement.Clone(),
            returnJsonSchema: null);

        var request = CodexResponsesRequestBuilder.Build(
            new AgentChatClientContext("openai", "openai/gpt-5.5"),
            [new ChatMessage(ChatRole.User, "Read the file.")],
            new ChatOptions
            {
                ConversationId = "session-123",
                ToolMode = new AutoChatToolMode(),
                Tools = [tool],
            },
            toolAware: true);

        using var document = JsonDocument.Parse(request.Body);
        var root = document.RootElement;
        var toolJson = root.GetProperty("tools")[0];

        Assert.False(root.GetProperty("parallel_tool_calls").GetBoolean());
        Assert.Equal("auto", root.GetProperty("tool_choice").GetString());
        Assert.Equal("function", toolJson.GetProperty("type").GetString());
        Assert.Equal("read", toolJson.GetProperty("name").GetString());
        Assert.False(toolJson.GetProperty("strict").GetBoolean());
        Assert.False(toolJson.GetProperty("parameters").GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(["path"], toolJson.GetProperty("parameters").GetProperty("required").EnumerateArray().Select(item => item.GetString()!).ToArray());
        Assert.Equal(1, request.ToolCount);
        Assert.Equal("auto", request.ToolChoice);
        Assert.False(request.ParallelToolCalls);
    }

    [Fact]
    public void Build_ToolAwareRequest_EnablesParallelCallsWhenAllowed()
    {
        using var schemaDocument = JsonDocument.Parse("""
            {
              "type": "object",
              "properties": {
                "path": { "type": "string" }
              }
            }
            """);
        var tool = AIFunctionFactory.CreateDeclaration(
            "read",
            "Read a file.",
            schemaDocument.RootElement.Clone(),
            returnJsonSchema: null);

        var request = CodexResponsesRequestBuilder.Build(
            new AgentChatClientContext("openai", "openai/gpt-5.5"),
            [new ChatMessage(ChatRole.User, "Read the file.")],
            new ChatOptions
            {
                ConversationId = "session-123",
                ToolMode = new AutoChatToolMode(),
                Tools = [tool],
                AllowMultipleToolCalls = true,
            },
            toolAware: true);

        using var document = JsonDocument.Parse(request.Body);

        Assert.True(document.RootElement.GetProperty("parallel_tool_calls").GetBoolean());
        Assert.True(request.ParallelToolCalls);
    }

    [Fact]
    public void Build_Gpt56LunaToolRequest_UsesResponsesLiteEnvelope()
    {
        using var schemaDocument = JsonDocument.Parse("""{"type":"object","properties":{"path":{"type":"string"}}}""");
        var tool = AIFunctionFactory.CreateDeclaration("read", "Read a file.", schemaDocument.RootElement);

        var request = CodexResponsesRequestBuilder.Build(
            new AgentChatClientContext("openai", "openai/gpt-5.6-luna"),
            [new ChatMessage(ChatRole.User, "Read the file.")],
            new ChatOptions
            {
                Instructions = "Follow the workspace instructions.",
                ConversationId = "session-123",
                ToolMode = ChatToolMode.Auto,
                Tools = [tool],
                AllowMultipleToolCalls = true,
            },
            toolAware: true);

        using var document = JsonDocument.Parse(request.Body);
        var root = document.RootElement;
        var input = root.GetProperty("input").EnumerateArray().ToArray();

        Assert.Equal("gpt-5.6-luna", root.GetProperty("model").GetString());
        Assert.Equal(string.Empty, root.GetProperty("instructions").GetString());
        Assert.False(root.TryGetProperty("tools", out _));
        Assert.Equal("auto", root.GetProperty("tool_choice").GetString());
        Assert.False(root.GetProperty("parallel_tool_calls").GetBoolean());
        Assert.False(root.GetProperty("reasoning").TryGetProperty("effort", out _));
        Assert.Equal("all_turns", root.GetProperty("reasoning").GetProperty("context").GetString());
        Assert.Equal("additional_tools", input[0].GetProperty("type").GetString());
        Assert.Equal("developer", input[0].GetProperty("role").GetString());
        Assert.Equal("read", input[0].GetProperty("tools")[0].GetProperty("name").GetString());
        Assert.Equal("message", input[1].GetProperty("type").GetString());
        Assert.Equal("developer", input[1].GetProperty("role").GetString());
        Assert.Equal("Follow the workspace instructions.", input[1].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("user", input[2].GetProperty("role").GetString());
        Assert.True(request.UsesResponsesLite);
        Assert.True(request.UsesDeveloperInstructionInput);
        Assert.False(request.HasTopLevelInstructions);
        Assert.False(request.ParallelToolCalls);
        Assert.False(request.HasPreviousResponseId);
    }

    [Fact]
    public void Build_Gpt56LunaRequest_UsesProviderPromptCacheKeyOverride()
    {
        const string providerSessionId = "019f4860-9ca3-7000-81e9-08939c58b0fa";
        var request = CodexResponsesRequestBuilder.Build(
            new AgentChatClientContext("openai", "openai/gpt-5.6-luna"),
            [new ChatMessage(ChatRole.User, "Say hi.")],
            new ChatOptions { ConversationId = "source-session" },
            toolAware: false,
            promptCacheKeyOverride: providerSessionId);

        using var document = JsonDocument.Parse(request.Body);
        var root = document.RootElement;

        Assert.Equal(providerSessionId, root.GetProperty("prompt_cache_key").GetString());
        Assert.Equal("auto", root.GetProperty("tool_choice").GetString());
        Assert.False(root.GetProperty("parallel_tool_calls").GetBoolean());
        Assert.False(root.TryGetProperty("max_output_tokens", out _));
        Assert.Equal("additional_tools", root.GetProperty("input")[0].GetProperty("type").GetString());
        Assert.Empty(root.GetProperty("input")[0].GetProperty("tools").EnumerateArray());
    }

    [Fact]
    public void Build_Gpt56LunaRequest_ToolModeNoneDoesNotExposeSuppliedTools()
    {
        using var schemaDocument = JsonDocument.Parse("""{"type":"object"}""");
        var tool = AIFunctionFactory.CreateDeclaration("read", "Read a file.", schemaDocument.RootElement);
        var request = CodexResponsesRequestBuilder.Build(
            new AgentChatClientContext("openai", "openai/gpt-5.6-luna"),
            [new ChatMessage(ChatRole.User, "Say hi.")],
            new ChatOptions
            {
                ConversationId = "session-123",
                ToolMode = ChatToolMode.None,
                Tools = [tool],
            },
            toolAware: false);

        using var document = JsonDocument.Parse(request.Body);
        var root = document.RootElement;

        Assert.Equal("auto", root.GetProperty("tool_choice").GetString());
        Assert.False(root.GetProperty("parallel_tool_calls").GetBoolean());
        Assert.Empty(root.GetProperty("input")[0].GetProperty("tools").EnumerateArray());
        Assert.Equal(0, request.ToolCount);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("auto")]
    [InlineData("required")]
    [InlineData("specific")]
    public void Build_MapsAllToolModes(string modeName)
    {
        using var schemaDocument = JsonDocument.Parse("""{"type":"object"}""");
        var tool = AIFunctionFactory.CreateDeclaration("read", "Read", schemaDocument.RootElement);
        ChatToolMode mode = modeName switch
        {
            "none" => ChatToolMode.None,
            "auto" => ChatToolMode.Auto,
            "required" => ChatToolMode.RequireAny,
            _ => ChatToolMode.RequireSpecific("read"),
        };
        var request = CodexResponsesRequestBuilder.Build(
            new AgentChatClientContext("openai", "openai/gpt-5.5"),
            [new ChatMessage(ChatRole.User, "Read.")],
            new ChatOptions { ToolMode = mode, Tools = [tool] },
            toolAware: mode != ChatToolMode.None);

        using var document = JsonDocument.Parse(request.Body);
        var choice = document.RootElement.GetProperty("tool_choice");
        if (modeName == "specific")
        {
            Assert.Equal("function", choice.GetProperty("type").GetString());
            Assert.Equal("read", choice.GetProperty("name").GetString());
        }
        else
        {
            Assert.Equal(modeName, choice.GetString());
        }
    }

    [Fact]
    public void Build_ToolContinuation_UsesResponsesFunctionCallItems()
    {
        var request = CodexResponsesRequestBuilder.Build(
            new AgentChatClientContext("openai", "openai/gpt-5.5"),
            [
                new ChatMessage(ChatRole.Assistant,
                [
                    new FunctionCallContent("call-1", "read", new Dictionary<string, object?>
                    {
                        ["path"] = "README.md",
                    })
                ]),
                new ChatMessage(ChatRole.Tool,
                [
                    new FunctionResultContent("call-1", "file's contents\nsecond line")
                ])
            ],
            new ChatOptions { ConversationId = "session-123" },
            toolAware: false);

        using var document = JsonDocument.Parse(request.Body);
        var input = document.RootElement.GetProperty("input").EnumerateArray().ToArray();

        Assert.Equal("function_call", input[0].GetProperty("type").GetString());
        Assert.Equal("call-1", input[0].GetProperty("call_id").GetString());
        Assert.Equal("read", input[0].GetProperty("name").GetString());
        Assert.Equal("README.md", JsonDocument.Parse(input[0].GetProperty("arguments").GetString()!).RootElement.GetProperty("path").GetString());
        Assert.Equal("function_call_output", input[1].GetProperty("type").GetString());
        Assert.Equal("call-1", input[1].GetProperty("call_id").GetString());
        Assert.Equal("file's contents\nsecond line", input[1].GetProperty("output").GetString());
    }

    [Fact]
    public void Build_PdfToolResultUsesInputFileWithOriginalData()
    {
        var pdf = "%PDF-1.7\nfixture\n%%EOF\n"u8.ToArray();
        var request = CodexResponsesRequestBuilder.Build(new AgentChatClientContext("openai", "openai/gpt-5.5"),
            [
                new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("read1", "read", new Dictionary<string, object?>())]),
                new ChatMessage(ChatRole.Tool, [new FunctionResultContent("read1", new List<AIContent>
                {
                    new TextContent("Report"), new DataContent(pdf, "application/pdf") { Name = "report.pdf" },
                })]),
            ], new ChatOptions(), toolAware: false);
        using var document = JsonDocument.Parse(request.Body);
        var output = document.RootElement.GetProperty("input")[1].GetProperty("output");
        Assert.Equal("Report", output[0].GetProperty("text").GetString());
        Assert.Equal("input_file", output[1].GetProperty("type").GetString());
        Assert.Equal("report.pdf", output[1].GetProperty("filename").GetString());
        Assert.Equal("data:application/pdf;base64," + Convert.ToBase64String(pdf), output[1].GetProperty("file_data").GetString());
    }

    [Fact]
    public void Build_OrphanToolResult_SkipsResponsesFunctionCallOutput()
    {
        var request = CodexResponsesRequestBuilder.Build(
            new AgentChatClientContext("openai", "openai/gpt-5.5"),
            [
                new ChatMessage(ChatRole.Tool,
                [
                    new FunctionResultContent("missing-call", "orphaned result")
                ]),
                new ChatMessage(ChatRole.User, "Continue.")
            ],
            new ChatOptions { ConversationId = "session-123" },
            toolAware: false);

        using var document = JsonDocument.Parse(request.Body);
        var input = document.RootElement.GetProperty("input").EnumerateArray().ToArray();

        Assert.DoesNotContain(input, item => item.TryGetProperty("type", out var type) && type.GetString() == "function_call_output");
        Assert.Single(input);
        Assert.Equal("user", input[0].GetProperty("role").GetString());
    }

    [Fact]
    public void Build_MatchingContinuation_UsesPreviousResponseIdAndOnlyNewInput()
    {
        var priorRequest = CodexResponsesRequestBuilder.Build(
            new AgentChatClientContext("openai", "openai/gpt-5.5"),
            [new ChatMessage(ChatRole.User, "First.")],
            new ChatOptions
            {
                Instructions = "Be brief.",
                ConversationId = "session-123",
            },
            toolAware: false);
        var priorOutput = CodexResponsesRequestBuilder.BuildAssistantOutputFingerprints("Done.", []);
        var continuationState = new CodexResponseContinuationState(
            "session-123",
            priorRequest.ShapeFingerprint,
            "resp-previous",
            priorRequest.ConversationItemFingerprints.Concat(priorOutput).ToArray());

        var request = CodexResponsesRequestBuilder.Build(
            new AgentChatClientContext("openai", "openai/gpt-5.5"),
            [
                new ChatMessage(ChatRole.User, "First."),
                new ChatMessage(ChatRole.Assistant, "Done."),
                new ChatMessage(ChatRole.User, "Second.")
            ],
            new ChatOptions
            {
                Instructions = "Be brief.",
                ConversationId = "session-123",
            },
            toolAware: false,
            continuationState: continuationState);

        using var document = JsonDocument.Parse(request.Body);
        var root = document.RootElement;
        var input = root.GetProperty("input").EnumerateArray().ToArray();

        Assert.True(request.HasPreviousResponseId);
        Assert.Equal("resp-previous", root.GetProperty("previous_response_id").GetString());
        Assert.Equal(1, request.InputItemCount);
        Assert.Equal(3, request.ConversationInputItemCount);
        Assert.Single(input);
        Assert.Equal("user", input[0].GetProperty("role").GetString());
        Assert.Equal("Second.", input[0].GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public void Build_DivergedContinuationPrefix_SendsFullInput()
    {
        var priorRequest = CodexResponsesRequestBuilder.Build(
            new AgentChatClientContext("openai", "openai/gpt-5.5"),
            [new ChatMessage(ChatRole.User, "First.")],
            new ChatOptions
            {
                Instructions = "Be brief.",
                ConversationId = "session-123",
            },
            toolAware: false);
        var continuationState = new CodexResponseContinuationState(
            "session-123",
            priorRequest.ShapeFingerprint,
            "resp-previous",
            priorRequest.ConversationItemFingerprints);

        var request = CodexResponsesRequestBuilder.Build(
            new AgentChatClientContext("openai", "openai/gpt-5.5"),
            [
                new ChatMessage(ChatRole.User, "Edited first."),
                new ChatMessage(ChatRole.User, "Second.")
            ],
            new ChatOptions
            {
                Instructions = "Be brief.",
                ConversationId = "session-123",
            },
            toolAware: false,
            continuationState: continuationState);

        using var document = JsonDocument.Parse(request.Body);
        var root = document.RootElement;
        var input = root.GetProperty("input").EnumerateArray().ToArray();

        Assert.False(request.HasPreviousResponseId);
        Assert.False(root.TryGetProperty("previous_response_id", out _));
        Assert.Equal(2, request.InputItemCount);
        Assert.Equal(2, request.ConversationInputItemCount);
        Assert.Equal("Edited first.", input[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("Second.", input[1].GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public void Build_UserDataContent_MapsImageAndPdfParts()
    {
        var image = new DataContent(new byte[] { 1, 2, 3 }, "image/png") { Name = "image.png" };
        var pdf = new DataContent(new byte[] { 4, 5, 6 }, "application/pdf") { Name = "doc.pdf" };

        var request = CodexResponsesRequestBuilder.Build(
            new AgentChatClientContext("openai", "openai/gpt-5.5"),
            [new ChatMessage(ChatRole.User, [new TextContent("Use these."), image, pdf])],
            new ChatOptions { ConversationId = "session-123" },
            toolAware: false);

        using var document = JsonDocument.Parse(request.Body);
        var content = document.RootElement.GetProperty("input")[0].GetProperty("content").EnumerateArray().ToArray();

        Assert.Equal("input_text", content[0].GetProperty("type").GetString());
        Assert.Equal("input_image", content[1].GetProperty("type").GetString());
        Assert.StartsWith("data:image/png;base64,", content[1].GetProperty("image_url").GetString());
        Assert.Equal("input_file", content[2].GetProperty("type").GetString());
        Assert.Equal("doc.pdf", content[2].GetProperty("filename").GetString());
        Assert.StartsWith("data:application/pdf;base64,", content[2].GetProperty("file_data").GetString());
    }
}
