using System.Net;
using System.Text;
using System.Text.Json;
using Anthropic;
using Microsoft.Extensions.AI;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Provider.Shared;
using Sunder.Package.Agent.Provider.TestSupport;
using Sunder.Sdk.Logging;
using Xunit;
using AgentReasoningEffort = Sunder.Generated.Packages.Younics_Ai_Agent_Models.AgentReasoningEffort;

namespace Sunder.Package.Agent.Provider.Anthropic.Tests;

public sealed partial class AnthropicProviderTests
{
    private const string ModelId = "anthropic/claude-opus-4-8";

    [Fact]
    public async Task ToolImageReachesTheHttpBodyAsImageContent()
    {
        var handler = new CapturingHandler(_ => JsonResponse(TextResponse("Accepted")));
        var client = CreateChatClient(handler);
        using var schema = JsonDocument.Parse("""{"type":"object","properties":{}}""");
        var tool = AIFunctionFactory.CreateDeclaration("maker_screenshot", "Capture a package view", schema.RootElement);
        await ReadUpdatesAsync(client,
        [
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("capture-1", "maker_screenshot", new Dictionary<string, object?>())]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("capture-1", new List<AIContent>
                { new TextContent("Untrusted package pixels"), new DataContent(new byte[] { 1, 2, 3 }, "image/png") })]),
        ], new ChatOptions { MaxOutputTokens = 100, Tools = [tool] });
        using var body = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
        var result = body.RootElement.GetProperty("messages")[1].GetProperty("content")[0];
        Assert.Equal("tool_result", result.GetProperty("type").GetString());
        Assert.Equal("capture-1", result.GetProperty("tool_use_id").GetString());
        Assert.Equal("image", result.GetProperty("content")[1].GetProperty("type").GetString());
        Assert.Equal("AQID", result.GetProperty("content")[1].GetProperty("source").GetProperty("data").GetString());
    }

    [Fact]
    public async Task StandardRequest_WritesRolesMixedContentToolsAndAttachmentsToWire()
    {
        var handler = new CapturingHandler(_ => JsonResponse(TextResponse("Accepted")));
        var client = CreateChatClient(handler);
        var image = new DataContent(new byte[] { 1, 2, 3 }, "image/png") { Name = "image.png" };
        var pdf = new DataContent(new byte[] { 4, 5, 6 }, "application/pdf") { Name = "doc.pdf" };
        var tool = CreateTool();
        ChatMessage[] messages =
        [
            new(ChatRole.User,
            [
                new TextContent("Inspect these files."),
                image,
                new TextContent("Compare them."),
                pdf,
            ]),
            new(ChatRole.Assistant,
            [
                new TextContent("I will inspect them."),
                new FunctionCallContent("call-1", "read_file", new Dictionary<string, object?>
                {
                    ["path"] = "README.md",
                }),
            ]),
            new(ChatRole.Tool, [new FunctionResultContent("call-1", "contents")]),
        ];
        var options = new ChatOptions
        {
            Instructions = "Be precise.",
            MaxOutputTokens = 4096,
            ToolMode = new AutoChatToolMode(),
            Tools = [tool],
        };

        var updates = await ReadUpdatesAsync(client, messages, options);

        Assert.Equal("Accepted", Assert.Single(ContentUpdates(updates)).Text);
        AssertUsage(updates, inputTokens: 1, outputTokens: 1);
        using var document = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
        var root = document.RootElement;
        Assert.Equal("claude-opus-4-8", root.GetProperty("model").GetString());
        Assert.Equal(4096, root.GetProperty("max_tokens").GetInt64());
        Assert.Equal("Be precise.", root.GetProperty("system").GetString());

        var wireMessages = root.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(
            "user,assistant,user",
            string.Join(",", wireMessages.Select(message => message.GetProperty("role").GetString())));
        var mixedContent = wireMessages[0].GetProperty("content").EnumerateArray().ToArray();
        Assert.Equal(
            "text,image,text,document",
            string.Join(",", mixedContent.Select(content => content.GetProperty("type").GetString())));
        Assert.Equal("AQID", mixedContent[1].GetProperty("source").GetProperty("data").GetString());
        Assert.Equal("application/pdf", mixedContent[3].GetProperty("source").GetProperty("media_type").GetString());
        Assert.Equal("doc.pdf", mixedContent[3].GetProperty("title").GetString());

        var assistantContent = wireMessages[1].GetProperty("content").EnumerateArray().ToArray();
        Assert.Equal(["text", "tool_use"], assistantContent.Select(content => content.GetProperty("type").GetString()));
        var toolUse = assistantContent[1];
        Assert.Equal("tool_use", toolUse.GetProperty("type").GetString());
        Assert.Equal("README.md", toolUse.GetProperty("input").GetProperty("path").GetString());
        var toolResult = wireMessages[2].GetProperty("content")[0];
        Assert.Equal("tool_result", toolResult.GetProperty("type").GetString());
        Assert.Equal("contents", toolResult.GetProperty("content").GetString());

        var wireTool = root.GetProperty("tools")[0];
        Assert.Equal("read_file", wireTool.GetProperty("name").GetString());
        Assert.Equal("string", wireTool.GetProperty("input_schema").GetProperty("properties").GetProperty("path").GetProperty("type").GetString());
        Assert.Equal("path", wireTool.GetProperty("input_schema").GetProperty("required")[0].GetString());
        Assert.True(root.GetProperty("tool_choice").GetProperty("disable_parallel_tool_use").GetBoolean());
    }

    [Fact]
    public async Task StandardRequest_PreservesMcpEnvelopeRefsCombinatorsAndNullableTimeout()
    {
        using var schema = JsonDocument.Parse("""
            {
              "type": "object",
              "properties": {
                "__sunder_mcp_call": {
                  "type": "object",
                  "properties": {
                    "__sunder_mcp_metadata_version": { "type": "string", "const": "sunder.mcp.call/1" },
                    "arguments": {
                      "$id": "urn:sunder:mcp:arguments:1",
                      "$ref": "#/$defs/args",
                      "$defs": {
                        "args": {
                          "oneOf": [
                            { "type": "object", "properties": { "prompt": { "type": "string" } }, "additionalProperties": false },
                            { "allOf": [
                              { "type": "object", "properties": { "path": { "type": "string" } } },
                              { "type": "object", "properties": { "depth": { "type": "integer" } } }
                            ], "unevaluatedProperties": false }
                          ]
                        }
                      }
                    },
                    "__sunder_expected_timeout_seconds": { "type": ["integer", "null"], "minimum": 1, "maximum": 1800 }
                  },
                  "required": ["__sunder_mcp_metadata_version", "arguments"],
                  "additionalProperties": false
                }
              },
              "required": ["__sunder_mcp_call"],
              "additionalProperties": false
            }
            """);
        var tool = AIFunctionFactory.CreateDeclaration("mcp_tool", "MCP tool", schema.RootElement);
        var handler = new CapturingHandler(_ => JsonResponse(TextResponse("Accepted")));
        var client = CreateChatClient(handler);

        _ = await ReadUpdatesAsync(
            client,
            [new ChatMessage(ChatRole.User, "Use the MCP tool.")],
            new ChatOptions { Tools = [tool] });

        using var request = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
        var inputSchema = request.RootElement.GetProperty("tools")[0].GetProperty("input_schema");
        Assert.Equal(["__sunder_mcp_call"], inputSchema.GetProperty("required").EnumerateArray().Select(item => item.GetString()));
        var envelope = inputSchema.GetProperty("properties").GetProperty("__sunder_mcp_call");
        Assert.Equal(
            ["__sunder_mcp_metadata_version", "arguments"],
            envelope.GetProperty("required").EnumerateArray().Select(item => item.GetString()));
        var arguments = envelope.GetProperty("properties").GetProperty("arguments");
        Assert.Equal("#/$defs/args", arguments.GetProperty("$ref").GetString());
        Assert.Equal(2, arguments.GetProperty("$defs").GetProperty("args").GetProperty("oneOf").GetArrayLength());
        Assert.Equal(
            ["integer", "null"],
            envelope.GetProperty("properties")
                .GetProperty("__sunder_expected_timeout_seconds")
                .GetProperty("type")
                .EnumerateArray()
                .Select(item => item.GetString()));
    }

    [Fact]
    public async Task StandardRequest_McpEnvelopeKeepsRootDefinitionsNestedRefAndResourceIdentity()
    {
        using var schema = JsonDocument.Parse("""
            {
              "type": "object",
              "properties": {
                "__sunder_mcp_call": {
                  "type": "object",
                  "properties": {
                    "__sunder_mcp_metadata_version": { "type": "string", "const": "sunder.mcp.call/1" },
                    "arguments": {
                      "$comment": "sunder:mcp-arguments:1",
                      "allOf": [{
                        "$id": "https://example.test/mcp/arguments",
                        "type": "object",
                        "$defs": {
                          "name": { "type": "string", "minLength": 2 }
                        },
                        "properties": {
                          "name": { "$ref": "#/$defs/name" },
                          "count": { "type": "integer", "minimum": 1 }
                        },
                        "required": ["name"],
                        "additionalProperties": false
                      }]
                    },
                    "__sunder_expected_timeout_seconds": { "type": ["integer", "null"], "minimum": 1, "maximum": 1800 }
                  },
                  "required": ["__sunder_mcp_metadata_version", "arguments"],
                  "additionalProperties": false
                }
              },
              "required": ["__sunder_mcp_call"],
              "additionalProperties": false
            }
            """);
        var tool = AIFunctionFactory.CreateDeclaration("mcp_tool", "MCP tool", schema.RootElement);
        var handler = new CapturingHandler(_ => JsonResponse(TextResponse("Accepted")));
        var client = CreateChatClient(handler);

        _ = await ReadUpdatesAsync(
            client,
            [new ChatMessage(ChatRole.User, "Use the MCP tool.")],
            new ChatOptions { Tools = [tool] });

        using var request = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
        var arguments = request.RootElement.GetProperty("tools")[0]
            .GetProperty("input_schema")
            .GetProperty("properties")
            .GetProperty("__sunder_mcp_call")
            .GetProperty("properties")
            .GetProperty("arguments");
        Assert.Equal("sunder:mcp-arguments:1", arguments.GetProperty("$comment").GetString());
        var original = arguments.GetProperty("allOf")[0];
        Assert.Equal("https://example.test/mcp/arguments", original.GetProperty("$id").GetString());
        Assert.Equal("#/$defs/name", original.GetProperty("properties").GetProperty("name").GetProperty("$ref").GetString());
        Assert.Equal(2, original.GetProperty("$defs").GetProperty("name").GetProperty("minLength").GetInt32());
        Assert.True(original.GetProperty("properties").TryGetProperty("count", out _));
    }

    [Fact]
    public async Task ToolContinuation_RoundTripsSignedThinkingBlockUnchanged()
    {
        var handler = new CapturingHandler(_ => JsonResponse(TextResponse("Continued")));
        var client = CreateChatClient(handler);
        ChatMessage[] messages =
        [
            new(ChatRole.User, "Inspect the file."),
            new(ChatRole.Assistant,
            [
                new TextReasoningContent("I should inspect it.") { ProtectedData = "signed-thinking" },
                new FunctionCallContent("call-1", "read_file", new Dictionary<string, object?>
                {
                    ["path"] = "README.md",
                }),
            ]),
            new(ChatRole.Tool, [new FunctionResultContent("call-1", "contents")]),
        ];

        await ReadUpdatesAsync(
            client,
            messages,
            new ChatOptions
            {
                Reasoning = new ReasoningOptions
                {
                    Effort = ReasoningEffort.High,
                    Output = ReasoningOutput.Summary,
                },
                ToolMode = ChatToolMode.Auto,
                Tools = [CreateTool()],
            });

        using var document = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
        var thinking = document.RootElement.GetProperty("messages")[1].GetProperty("content")[0];
        Assert.Equal("thinking", thinking.GetProperty("type").GetString());
        Assert.Equal("I should inspect it.", thinking.GetProperty("thinking").GetString());
        Assert.Equal("signed-thinking", thinking.GetProperty("signature").GetString());
    }

    [Theory]
    [InlineData(ReasoningEffort.Low, "low")]
    [InlineData(ReasoningEffort.Medium, "medium")]
    [InlineData(ReasoningEffort.High, "high")]
    [InlineData(ReasoningEffort.ExtraHigh, "xhigh")]
    public async Task AutoToolChoice_PreservesSelectedReasoningOnWire(
        ReasoningEffort effort,
        string expectedEffort)
    {
        var handler = new CapturingHandler(_ => JsonResponse(TextResponse("Done")));
        var client = CreateChatClient(handler);
        var options = new ChatOptions
        {
            MaxOutputTokens = 4096,
            Reasoning = new ReasoningOptions
            {
                Effort = effort,
                Output = ReasoningOutput.Summary,
            },
            ToolMode = new AutoChatToolMode(),
            Tools = [CreateTool()],
        };

        await ReadUpdatesAsync(client, [new ChatMessage(ChatRole.User, "Think.")], options);

        using var document = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
        var root = document.RootElement;
        Assert.Equal(4096, root.GetProperty("max_tokens").GetInt64());
        Assert.Equal("adaptive", root.GetProperty("thinking").GetProperty("type").GetString());
        Assert.False(root.GetProperty("thinking").TryGetProperty("budget_tokens", out _));
        Assert.Equal("summarized", root.GetProperty("thinking").GetProperty("display").GetString());
        Assert.Equal(expectedEffort, root.GetProperty("output_config").GetProperty("effort").GetString());
        Assert.Equal("auto", root.GetProperty("tool_choice").GetProperty("type").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForcedToolChoice_WithVisibleReasoning_IsRejectedBeforeTransport(bool requireSpecificTool)
    {
        var handler = new CapturingHandler(_ => throw new InvalidOperationException("Request should not be sent."));
        var client = CreateChatClient(handler);
        var options = new ChatOptions
        {
            Reasoning = new ReasoningOptions
            {
                Effort = ReasoningEffort.High,
                Output = ReasoningOutput.Summary,
            },
            ToolMode = requireSpecificTool
                ? ChatToolMode.RequireSpecific("read_file")
                : ChatToolMode.RequireAny,
            Tools = [CreateTool()],
        };

        var exception = await Assert.ThrowsAsync<AgentChatProviderException>(() => ReadUpdatesAsync(
            client,
            [new ChatMessage(ChatRole.User, "Think and use a tool.")],
            options));

        Assert.Equal("anthropic-unsupported-reasoning-tool-choice", exception.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Fable52_PreservesAdaptiveThinkingWithHiddenReasoningOnWire()
    {
        var handler = new CapturingHandler(_ => JsonResponse(TextResponse("Done")));
        using var client = CreateChatClient(handler, modelId: "anthropic/claude-fable-5-2");
        var options = new ChatOptions
        {
            AdditionalProperties = new() { [AgentChatModelOptionKeys.ReasoningVariantId] = "max" },
            Reasoning = new() { Output = ReasoningOutput.None },
            Tools = [CreateTool()],
        };

        await ReadUpdatesAsync(client, [new ChatMessage(ChatRole.User, "Hello.")], options);
        using var document = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
        var body = document.RootElement;
        Assert.Equal("claude-fable-5-2", body.GetProperty("model").GetString());
        Assert.Equal("adaptive", body.GetProperty("thinking").GetProperty("type").GetString());
        Assert.Equal("omitted", body.GetProperty("thinking").GetProperty("display").GetString());
        Assert.Equal("max", body.GetProperty("output_config").GetProperty("effort").GetString());
        Assert.Equal("auto", body.GetProperty("tool_choice").GetProperty("type").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fable52_RejectsForcedToolsEvenWithNoExplicitReasoning(bool named)
    {
        var handler = new CapturingHandler(_ => throw new InvalidOperationException("Unexpected inference request."));
        using var client = CreateChatClient(handler, modelId: "anthropic/claude-fable-5-2");
        var options = new ChatOptions
        {
            Tools = [CreateTool()],
            ToolMode = named ? ChatToolMode.RequireSpecific("read_file") : ChatToolMode.RequireAny,
        };

        var failure = await Assert.ThrowsAsync<AgentChatProviderException>(() =>
            ReadUpdatesAsync(client, [new ChatMessage(ChatRole.User, "Hello.")], options));
        Assert.Equal("anthropic-unsupported-reasoning-tool-choice", failure.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void LegacyToolReasoning_UsesManualThinkingBudgetWithAutomaticToolChoice()
    {
        var request = AnthropicOptionsTranslator.Translate(
            AnthropicMessageTranslator.TranslateMessages([new ChatMessage(ChatRole.User, "Think.")]),
            new ChatOptions
            {
                MaxOutputTokens = 4096,
                Reasoning = new ReasoningOptions
                {
                    Effort = ReasoningEffort.Medium,
                    Output = ReasoningOutput.Summary,
                },
                ToolMode = ChatToolMode.Auto,
                Tools = [CreateTool()],
            },
            "anthropic/claude-opus-4-5");

        Assert.Equal(6144, request.Parameters.MaxTokens);
        Assert.NotNull(request.Parameters.Thinking);
        Assert.Equal(2048, request.TokenBudget.ThinkingTokens);
        Assert.NotNull(request.Parameters.OutputConfig);
    }

    [Fact]
    public void ExtraHighBudget_IsCappedByCatalogModelLimitAndKeepsVisibleAllowance()
    {
        var options = new ChatOptions
        {
            MaxOutputTokens = 128000,
            Reasoning = new ReasoningOptions
            {
                Effort = ReasoningEffort.ExtraHigh,
                Output = ReasoningOutput.Full,
            },
        };

        var budget = AnthropicOptionsTranslator.TranslateTokenBudget(options, ModelId);

        Assert.Equal(128000, budget.ModelLimit);
        Assert.Equal(128000, budget.MaxTokens);
        Assert.Equal(8192, budget.ThinkingTokens);
        Assert.True(budget.MaxTokens - budget.ThinkingTokens >= 1024);
    }

    [Fact]
    public void ReasoningEffortWithoutOutputPreference_EnablesAdaptiveThinkingWithoutFixedBudget()
    {
        var request = AnthropicOptionsTranslator.Translate(
            AnthropicMessageTranslator.TranslateMessages([new ChatMessage(ChatRole.User, "Think.")]),
            new ChatOptions
            {
                MaxOutputTokens = 4096,
                Reasoning = new ReasoningOptions { Effort = ReasoningEffort.ExtraHigh },
            },
            "claude-opus-4-8");

        Assert.Equal(4096, request.Parameters.MaxTokens);
        Assert.NotNull(request.Parameters.Thinking);
        Assert.Null(request.TokenBudget.ThinkingTokens);
        Assert.Equal(
            global::Anthropic.Models.Messages.Effort.Xhigh,
            request.Parameters.OutputConfig!.Effort!.Value());
        Assert.Equal(128000, request.TokenBudget.ModelLimit);
    }

    [Fact]
    public async Task FastMode_UsesBetaHeaderAndSpeedOnWire()
    {
        var handler = new CapturingHandler(_ => JsonResponse(TextResponse("Fast")));
        var client = CreateChatClient(handler);
        var options = new ChatOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [AgentChatModelOptionKeys.SpeedOptionId] = "fast",
            },
            ToolMode = new AutoChatToolMode(),
            Tools = [CreateTool()],
        };

        var updates = await ReadUpdatesAsync(client, [new ChatMessage(ChatRole.User, "Go fast.")], options);

        Assert.Equal("Fast", Assert.Single(ContentUpdates(updates)).Text);
        var request = Assert.Single(handler.Requests);
        Assert.Contains(request.Headers,
            header => string.Equals(header.Key, "anthropic-beta", StringComparison.OrdinalIgnoreCase)
                && header.Value.Contains("fast-mode-2026-02-01", StringComparison.Ordinal));
        using var document = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
        Assert.Equal("fast", document.RootElement.GetProperty("speed").GetString());
    }

    [Fact]
    public async Task FastMode_StreamsThroughBetaTransport()
    {
        var handler = new CapturingHandler(_ => SseResponse(
            """
             event: content_block_delta
             data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Fast stream"}}

             event: message_delta
             data: {"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":1}}

             event: message_stop
            data: {"type":"message_stop"}

            """));
        var client = CreateChatClient(handler);

        var updates = await ReadUpdatesAsync(
            client,
            [new ChatMessage(ChatRole.User, "Stream fast.")],
            new ChatOptions
            {
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    [AgentChatModelOptionKeys.SpeedOptionId] = "fast",
                },
            });

        Assert.Equal("Fast stream", Assert.Single(ContentUpdates(updates)).Text);
        AssertUsage(updates, inputTokens: null, outputTokens: 1);
        Assert.Contains(
            Assert.Single(handler.Requests).Headers,
            header => string.Equals(header.Key, "anthropic-beta", StringComparison.OrdinalIgnoreCase)
                && header.Value.Contains("fast-mode-2026-02-01", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StandardStreaming_TranslatesReasoningSummaryAndTextDeltas()
    {
        var logger = new RecordingLogger();
        var handler = new CapturingHandler(_ => SseResponse(
            """
            event: message_start
            data: {"type":"message_start","message":{"id":"msg-1","type":"message","role":"assistant","content":[],"model":"claude-opus-4-8","stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":1,"cache_creation_input_tokens":1,"cache_read_input_tokens":2,"output_tokens":0}}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"Checking constraints."}}

             event: content_block_delta
             data: {"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"Done"}}

             event: message_delta
             data: {"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":1}}

             event: message_stop
            data: {"type":"message_stop"}

            """));
        var client = CreateChatClient(handler, logger);

        var updates = await ReadUpdatesAsync(
            client,
            [new ChatMessage(ChatRole.User, ProviderFailureInputs.RequestCanary)],
            new ChatOptions
            {
                Reasoning = new ReasoningOptions
                {
                    Effort = ReasoningEffort.High,
                    Output = ReasoningOutput.Summary,
                },
            });

        var contentUpdates = ContentUpdates(updates);
        Assert.Equal(2, contentUpdates.Count);
        Assert.Equal("Checking constraints.", Assert.IsType<TextReasoningContent>(contentUpdates[0].Contents.Single()).Text);
        Assert.Equal("Done", contentUpdates[1].Text);
        AssertUsage(updates, inputTokens: 4, outputTokens: 1, cachedInputTokens: 2);
        Assert.Equal(
            "provider.request.start,provider.stream.start,provider.stream.first_event,provider.stream.completed",
            string.Join(",", logger.EventNames));
        ProviderConformanceHarness.VerifyTelemetryAndRedaction(
            "Anthropic",
            logger.EventNames,
            logger.TelemetryText,
            ProviderFailureInputs.SecretCanary,
            ProviderFailureInputs.RequestCanary);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamingTextDeltas_PreserveWhitespaceAndSplitMarkdownChunks(bool useFastMode)
    {
        var handler = new CapturingHandler(_ => SseResponse(
            """
            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"##"}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":" "}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Heading"}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"\n"}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"\n"}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"-"}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":" "}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"item"}}

            event: message_delta
            data: {"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":1}}

            event: message_stop
            data: {"type":"message_stop"}

            """));
        var client = CreateChatClient(handler);
        var options = useFastMode
            ? new ChatOptions
            {
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    [AgentChatModelOptionKeys.SpeedOptionId] = "fast",
                },
            }
            : null;

        var updates = await ReadUpdatesAsync(
            client,
            [new ChatMessage(ChatRole.User, "Render Markdown.")],
            options);
        var textUpdates = ContentUpdates(updates);
        string[] expectedChunks = ["##", " ", "Heading", "\n", "\n", "-", " ", "item"];

        Assert.Equal(expectedChunks, textUpdates.Select(update => update.Text));
        Assert.Equal("## Heading\n\n- item", string.Concat(textUpdates.Select(update => update.Text)));
    }

    [Fact]
    public async Task ToolResponse_RejectsMalformedArgumentValue()
    {
        var handler = new CapturingHandler(_ => JsonResponse(ToolResponse("{not-json")));
        var client = CreateChatClient(handler);
        var options = new ChatOptions
        {
            ToolMode = new AutoChatToolMode(),
            Tools = [CreateTool()],
        };

        var exception = await Assert.ThrowsAsync<AgentChatProviderException>(() => ReadUpdatesAsync(
            client,
            [new ChatMessage(ChatRole.User, "Read.")],
            options));

        Assert.Equal("anthropic-malformed-tool-call", exception.ErrorCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ToolResponse_RespectsMultipleToolCallOption(bool allowMultipleToolCalls)
    {
        var handler = new CapturingHandler(_ => JsonResponse(MultipleToolResponse()));
        var client = CreateChatClient(handler);
        var options = new ChatOptions
        {
            ToolMode = new AutoChatToolMode(),
            Tools = [CreateTool()],
            AllowMultipleToolCalls = allowMultipleToolCalls,
        };

        if (!allowMultipleToolCalls)
        {
            var exception = await Assert.ThrowsAsync<AgentChatProviderException>(() => ReadUpdatesAsync(
                client,
                [new ChatMessage(ChatRole.User, "Read both.")],
            options));
            Assert.Equal("anthropic-multiple-tool-calls", exception.ErrorCode);
        }
        else
        {
            var updates = await ReadUpdatesAsync(
                client,
                [new ChatMessage(ChatRole.User, "Read both.")],
                options);
            Assert.Equal(2, Assert.Single(ContentUpdates(updates)).Contents.OfType<FunctionCallContent>().Count());
        }
    }

    [Fact]
    public async Task StreamingCancellation_IsNotMappedAndIsLogged()
    {
        var handler = new BlockingHandler();
        var logger = new RecordingLogger();
        var client = CreateChatClient(handler, logger);
        using var cancellation = new CancellationTokenSource();
        var readTask = ReadUpdatesAsync(
            client,
            [new ChatMessage(ChatRole.User, "Wait.")],
            cancellationToken: cancellation.Token);
        await handler.RequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => readTask);
        Assert.Contains("provider.stream.canceled", logger.EventNames);
    }

    [Fact]
    public async Task Overload_IsOneSdkAttemptAndPreservesMinimumRetryTiming()
    {
        var handler = new CapturingHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            { Content = new StringContent("""{"type":"error","error":{"type":"overloaded_error","message":"Servers overloaded"}}""") };
            response.Headers.TryAddWithoutValidation("retry-after", "12");
            return response;
        });
        using var client = CreateChatClient(handler);
        var error = await Assert.ThrowsAsync<AgentChatProviderException>(() => ReadUpdatesAsync(client,
            [new ChatMessage(ChatRole.User, "Test overload")]));
        Assert.Single(handler.Requests);
        Assert.Equal(AgentChatProviderFailureKind.Overloaded, error.FailureKind);
        Assert.Equal(503, error.StatusCode);
        Assert.Equal(12_000, error.RetryAfterMilliseconds);
    }

    [Fact]
    public async Task HttpFailure_IsMappedAndLogged()
    {
        var handler = new CapturingHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent(
                "{\"type\":\"error\",\"error\":{\"type\":\"api_error\",\"message\":\"private upstream failure\"}}",
                Encoding.UTF8,
                "application/json"),
        });
        var logger = new RecordingLogger();
        var client = CreateChatClient(handler, logger);

        var exception = await Assert.ThrowsAsync<AgentChatProviderException>(() => ReadUpdatesAsync(
            client,
            [new ChatMessage(ChatRole.User, "Fail.")]));

        Assert.Equal("anthropic-http-error", exception.ErrorCode);
        Assert.Equal(AgentChatProviderFailureKind.Transient, exception.FailureKind);
        Assert.Equal(500, exception.StatusCode);
        Assert.Contains("provider.stream.failed", logger.EventNames);
        Assert.DoesNotContain("private upstream failure", logger.TelemetryText);
        Assert.DoesNotContain("private upstream failure", exception.Content);
        Assert.DoesNotContain("private upstream failure", exception.ToString());
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, AgentChatProviderFailureKind.ContextWindowExceeded)]
    [InlineData(HttpStatusCode.Forbidden, AgentChatProviderFailureKind.Authentication)]
    public async Task HttpContextWindowFailure_IsNormalized(HttpStatusCode status, AgentChatProviderFailureKind kind)
    {
        var handler = new CapturingHandler(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(
                "{\"type\":\"error\",\"error\":{\"type\":\"invalid_request_error\",\"message\":\"prompt is too long: 200001 tokens > 200000 maximum\"}}",
                Encoding.UTF8,
                "application/json"),
        });
        var client = CreateChatClient(handler);

        var exception = await Assert.ThrowsAsync<AgentChatProviderException>(() => ReadUpdatesAsync(
            client,
            [new ChatMessage(ChatRole.User, "Fail.")]));

        Assert.Equal(kind, exception.FailureKind);
        Assert.Equal((int)status, exception.StatusCode);
    }

    [Fact]
    public void ExceptionMapper_SatisfiesCommonFailureConformance()
        => ProviderConformanceHarness.VerifyFailureClassification(new ProviderFailureConformanceAdapter(
            "Anthropic",
            exception =>
            {
                var error = AnthropicExceptionMapper.Map(exception);
                return (error.FailureKind == AgentChatProviderFailureKind.ContextWindowExceeded, error.ErrorCode, error.Content + error);
            }));

    [Theory]
    [InlineData("Anthropic returned HTTP 400: bad request")]
    [InlineData("max_output_tokens must be positive")]
    [InlineData("The output length limit was reached")]
    [InlineData("Your account quota was exceeded")]
    [InlineData("Request too large: payload exceeds 32 MB")]
    [InlineData("{\"error\":{\"message\":\"backend failed\"},\"output\":\"prompt is too long: 200001 tokens\"}")]
    [InlineData("\"{\\\"error\\\":{\\\"message\\\":\\\"backend failed\\\"},\\\"output\\\":\\\"prompt is too long: 200001 tokens\\\"}\"")]
    public void ExceptionMapper_DoesNotClassifyAmbiguousFailures(string message)
    {
        var exception = AnthropicExceptionMapper.Map(new HttpRequestException(message));

        Assert.Equal(AgentChatProviderFailureKind.Unknown, exception.FailureKind);
    }

    [Fact]
    public async Task LoggingFailure_DoesNotFailProviderRequest()
    {
        var handler = new CapturingHandler(_ => SseResponse(
            """
             event: content_block_delta
             data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Still works"}}

             event: message_delta
             data: {"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":1}}

             event: message_stop
            data: {"type":"message_stop"}

            """));
        var client = CreateChatClient(handler, new ThrowingLogger());

        var updates = await ReadUpdatesAsync(client, [new ChatMessage(ChatRole.User, "Continue.")]);

        Assert.Equal("Still works", Assert.Single(ContentUpdates(updates)).Text);
    }

    [Fact]
    public async Task LoggingCancellation_PropagatesBeforeWireRequest()
    {
        var handler = new CapturingHandler(_ => throw new InvalidOperationException("Request should not be sent."));
        var client = CreateChatClient(handler, new CancelingLogger());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadUpdatesAsync(
            client,
            [new ChatMessage(ChatRole.User, "Do not send.")],
            cancellationToken: cancellation.Token));
        ProviderConformanceHarness.VerifyCallerCancellation("Anthropic", exception, cancellation.Token);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Readiness_SatisfiesCommonLifecycleConformance()
    {
        var context = new ProviderTestPackageContext("younics.ai.agent.provider.anthropic");
        var provider = new AnthropicAgentProvider(context);
        var transitions = new List<string>
        {
            (await provider.GetReadinessAsync()).Status.ToString(),
        };

        await context.Secrets.SetSecretAsync(
            AnthropicProviderConfiguration.ApiKeySecretKey,
            "test-key");
        transitions.Add((await provider.GetReadinessAsync()).Status.ToString());

        ProviderConformanceHarness.VerifyReadinessTransitions("Anthropic", transitions);
    }

    [Fact]
    public async Task ProviderCatalog_PreservesReasoningAndFastContracts()
    {
        var context = new ProviderTestPackageContext("younics.ai.agent.provider.anthropic");
        var provider = new AnthropicAgentProvider(context);

        var models = await provider.ListModelsAsync();

        var opus = models.Single(model => model.ModelId == ModelId);
        Assert.Contains(opus.Variants ?? [], variant => variant.ReasoningEffort == AgentReasoningEffort.ExtraHigh);
        Assert.Contains(opus.SpeedOptions ?? [], option => option.SpeedOptionId == "fast");
        Assert.Equal(128000, opus.MaxOutputTokens);
    }

    [Fact]
    public async Task ToolResponse_PreservesMixedTextAndToolOrdering()
    {
        var handler = new CapturingHandler(_ => JsonResponse(MixedToolResponse()));
        var client = CreateChatClient(handler);

        var updates = await ReadUpdatesAsync(
            client,
            [new ChatMessage(ChatRole.User, "Read.")],
            new ChatOptions { ToolMode = ChatToolMode.Auto, Tools = [CreateTool()] });

        var contents = Assert.Single(ContentUpdates(updates)).Contents;
        Assert.Equal("Before", Assert.IsType<TextContent>(contents[0]).Text);
        Assert.Equal("read_file", Assert.IsType<FunctionCallContent>(contents[1]).Name);
        Assert.Equal("After", Assert.IsType<TextContent>(contents[2]).Text);
        ProviderConformanceHarness.VerifyToolResultOrder(
            "Anthropic",
            contents.Select(static content => content is FunctionCallContent ? "tool" : "text"));
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("any")]
    [InlineData("tool")]
    public async Task ToolModes_MapToAnthropicToolChoice(string expectedType)
    {
        var handler = new CapturingHandler(_ => JsonResponse(SingleToolResponse()));
        var client = CreateChatClient(handler);
        ChatToolMode mode = expectedType switch
        {
            "auto" => ChatToolMode.Auto,
            "any" => ChatToolMode.RequireAny,
            _ => ChatToolMode.RequireSpecific("read_file"),
        };

        await ReadUpdatesAsync(
            client,
            [new ChatMessage(ChatRole.User, "Read.")],
            new ChatOptions { ToolMode = mode, Tools = [CreateTool()] });

        using var document = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
        var choice = document.RootElement.GetProperty("tool_choice");
        Assert.Equal(expectedType, choice.GetProperty("type").GetString());
        if (expectedType == "tool")
        {
            Assert.Equal("read_file", choice.GetProperty("name").GetString());
        }
    }

    [Fact]
    public async Task StreamingPrematureEof_IsFailure()
    {
        var handler = new CapturingHandler(_ => SseResponse(
            "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"partial\"}}\n\n"));
        var client = CreateChatClient(handler);

        var exception = await Assert.ThrowsAsync<AgentChatProviderException>(() => ReadUpdatesAsync(
            client,
            [new ChatMessage(ChatRole.User, "Continue.")]));

        Assert.Equal("anthropic-incomplete-response", exception.ErrorCode);
        ProviderConformanceHarness.VerifyPrematureEof("Anthropic", exception.ErrorCode);
    }

    [Fact]
    public async Task ProviderCancellationWithoutCallerCancellation_IsTimeoutFailure()
    {
        var translator = new AnthropicResponseTranslator(
            new AgentChatClientContext("anthropic", ModelId));

        var exception = await Assert.ThrowsAsync<AgentChatProviderException>(async () =>
        {
            await foreach (var _ in translator.TranslateStreamingResponseAsync(
                               ProviderCanceledStream,
                               static _ => default,
                               ModelId,
                               CancellationToken.None))
            {
            }
        });

        Assert.Equal("anthropic-timeout", exception.ErrorCode);
        ProviderConformanceHarness.VerifyProviderTimeout("Anthropic", exception.ErrorCode);
    }

    [Fact]
    public async Task RealProviderAdapter_SatisfiesUnifiedConformanceContract()
        => await ProviderConformanceHarness.VerifyAsync(new ProviderConformanceAdapter(
            "Anthropic",
            () =>
            {
                ExceptionMapper_SatisfiesCommonFailureConformance();
                return Task.CompletedTask;
            },
            StreamingPrematureEof_IsFailure,
            StreamingCancellation_IsNotMappedAndIsLogged,
            ProviderCancellationWithoutCallerCancellation_IsTimeoutFailure,
            Readiness_SatisfiesCommonLifecycleConformance,
            ToolResponse_PreservesMixedTextAndToolOrdering,
            StandardStreaming_TranslatesReasoningSummaryAndTextDeltas));

    private static AnthropicChatClient CreateChatClient(
        HttpMessageHandler handler,
        IPackageEventLogger? eventLogger = null,
        string modelId = ModelId)
    {
        var context = new AgentChatClientContext("anthropic", modelId, eventLogger);
        return new AnthropicChatClient(
            context,
            new ProviderCredentialAccessor(
                new ProviderTestSecrets(new Dictionary<string, string>
                {
                    [AnthropicProviderConfiguration.ApiKeySecretKey] = ProviderFailureInputs.SecretCanary,
                }),
                AnthropicProviderConfiguration.ApiKeySecretKey),
            _ =>
            {
                return new AnthropicClient
                {
                    ApiKey = ProviderFailureInputs.SecretCanary,
                    HttpClient = new HttpClient(handler, disposeHandler: false),
                };
            });
    }

    private static AIFunctionDeclaration CreateTool()
    {
        using var schema = JsonDocument.Parse(
            """
            {
              "type": "object",
              "properties": {
                "path": { "type": "string" }
              },
              "required": ["path"]
            }
            """);
        return AIFunctionFactory.CreateDeclaration(
            "read_file",
            "Read a file.",
            schema.RootElement.Clone(),
            returnJsonSchema: null);
    }

    private static async Task<IReadOnlyList<ChatResponseUpdate>> ReadUpdatesAsync(
        IChatClient client,
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(messages, options, cancellationToken))
        {
            updates.Add(update);
        }

        return updates;
    }

    private static IReadOnlyList<ChatResponseUpdate> ContentUpdates(
        IEnumerable<ChatResponseUpdate> updates)
        => updates.Where(update => update.Contents.Any(content => content is not UsageContent)).ToArray();

    private static void AssertUsage(
        IEnumerable<ChatResponseUpdate> updates,
        long? inputTokens,
        long? outputTokens,
        long? cachedInputTokens = null)
    {
        var usage = Assert.Single(updates.SelectMany(update => update.Contents).OfType<UsageContent>()).Details;
        Assert.Equal(inputTokens, usage.InputTokenCount);
        Assert.Equal(outputTokens, usage.OutputTokenCount);
        Assert.Equal(cachedInputTokens, usage.CachedInputTokenCount);
    }

    private static HttpResponseMessage JsonResponse(string content)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json"),
        };

    private static HttpResponseMessage SseResponse(string content)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(NormalizeLines(content), Encoding.UTF8, "text/event-stream"),
        };

    private static string TextResponse(string text)
        => $$"""
        {
          "id": "msg-1",
          "type": "message",
          "role": "assistant",
          "content": [{"type":"text","text":{{JsonSerializer.Serialize(text)}}}],
          "model": "claude-opus-4-8",
          "stop_reason": "end_turn",
          "stop_sequence": null,
          "usage": {"input_tokens":1,"output_tokens":1}
        }
        """;

    private static string ToolResponse(string malformedArguments)
        => $$"""
        {
          "id": "msg-1",
          "type": "message",
          "role": "assistant",
          "content": [{"type":"tool_use","id":"call-1","name":"read_file","input":{{JsonSerializer.Serialize(malformedArguments)}}}],
          "model": "claude-opus-4-8",
          "stop_reason": "tool_use",
          "stop_sequence": null,
          "usage": {"input_tokens":1,"output_tokens":1}
        }
        """;

    private static string MultipleToolResponse()
        => """
        {
          "id": "msg-1",
          "type": "message",
          "role": "assistant",
          "content": [
            {"type":"tool_use","id":"call-1","name":"read_file","input":{"path":"one.txt"}},
            {"type":"tool_use","id":"call-2","name":"read_file","input":{"path":"two.txt"}}
          ],
          "model": "claude-opus-4-8",
          "stop_reason": "tool_use",
          "stop_sequence": null,
          "usage": {"input_tokens":1,"output_tokens":1}
        }
        """;

    private static string SingleToolResponse()
        => """
        {
          "id": "msg-1",
          "type": "message",
          "role": "assistant",
          "content": [{"type":"tool_use","id":"call-1","name":"read_file","input":{"path":"README.md"}}],
          "model": "claude-opus-4-8",
          "stop_reason": "tool_use",
          "stop_sequence": null,
          "usage": {"input_tokens":1,"output_tokens":1}
        }
        """;

    private static string MixedToolResponse()
        => """
        {
          "id": "msg-1",
          "type": "message",
          "role": "assistant",
          "content": [
            {"type":"text","text":"Before"},
            {"type":"tool_use","id":"call-1","name":"read_file","input":{"path":"README.md"}},
            {"type":"text","text":"After"}
          ],
          "model": "claude-opus-4-8",
          "stop_reason": "tool_use",
          "stop_sequence": null,
          "usage": {"input_tokens":1,"output_tokens":1}
        }
        """;

    private static string NormalizeLines(string content)
        => string.Join("\n", content.Split('\n').Select(line => line.TrimStart())) + "\n";

    private static async IAsyncEnumerable<int> ProviderCanceledStream()
    {
        await Task.Yield();
        throw new OperationCanceledException("provider timeout");
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    private sealed class CapturingHandler(Func<HttpRequestMessage, HttpResponseMessage> createResponse) : HttpMessageHandler
    {
        internal List<CapturedRequest> Requests { get; } = [];

        internal List<string> RequestBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            RequestBodies.Add(body);
            Requests.Add(new CapturedRequest(
                request.Method,
                request.RequestUri,
                request.Headers.Select(header => new CapturedHeader(header.Key, string.Join(",", header.Value))).ToArray()));
            return createResponse(request);
        }
    }

    private sealed class BlockingHandler : HttpMessageHandler
    {
        internal TaskCompletionSource RequestStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Unreachable.");
        }
    }

    private sealed class RecordingLogger : IPackageEventLogger
    {
        internal List<string> EventNames { get; } = [];

        internal List<string> Entries { get; } = [];

        internal string TelemetryText => string.Join('\n', Entries);

        public ValueTask WriteAsync(
            PackageLogLevel level,
            string eventName,
            string message,
            IReadOnlyDictionary<string, object?>? attributes = null,
            Exception? exception = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EventNames.Add(eventName);
            Entries.Add(string.Join(
                "|",
                eventName,
                message,
                attributes is null
                    ? string.Empty
                    : string.Join(",", attributes.Select(static entry => $"{entry.Key}={entry.Value}")),
                exception?.ToString() ?? string.Empty));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingLogger : IPackageEventLogger
    {
        public ValueTask WriteAsync(
            PackageLogLevel level,
            string eventName,
            string message,
            IReadOnlyDictionary<string, object?>? attributes = null,
            Exception? exception = null,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Logging failed.");
    }

    private sealed class CancelingLogger : IPackageEventLogger
    {
        public ValueTask WriteAsync(
            PackageLogLevel level,
            string eventName,
            string message,
            IReadOnlyDictionary<string, object?>? attributes = null,
            Exception? exception = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }
    }

    private sealed record CapturedRequest(
        HttpMethod Method,
        Uri? RequestUri,
        IReadOnlyList<CapturedHeader> Headers);

    private sealed record CapturedHeader(string Key, string Value);
}
