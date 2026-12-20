using System.Text;
using System.Text.Json.Nodes;
using AcpAgentSDK.Internal.Proxy;

namespace AcpAgentSDK.Tests;

public sealed class GeminiOpenAiTranslatorTests
{
    [Fact]
    public void TranslateRequest_ShouldMapSystemHistoryThoughtToolsAndGenerationConfig()
    {
        var geminiReq = JsonNode.Parse("""
        {
          "systemInstruction": {
            "parts": [
              { "text": "You are helpful." },
              { "text": "Be concise." }
            ]
          },
          "contents": [
            {
              "role": "user",
              "parts": [{ "text": "1+2=" }]
            },
            {
              "role": "model",
              "parts": [
                { "text": "internal chain of thought", "thought": true },
                { "text": "3" }
              ]
            },
            {
              "role": "user",
              "parts": [{ "text": "Read foo.txt" }]
            }
          ],
          "generationConfig": {
            "maxOutputTokens": 4096,
            "temperature": 0.2
          },
          "tools": [
            {
              "functionDeclarations": [
                {
                  "name": "read_file",
                  "description": "Read a file",
                  "parametersJsonSchema": {
                    "$schema": "https://json-schema.org/draft/2020-12/schema",
                    "type": "object",
                    "properties": {
                      "Path": { "type": "string" }
                    },
                    "required": ["Path"]
                  }
                },
                {
                  "name": "legacy_tool",
                  "description": "Legacy schema",
                  "parameters": {
                    "type": "object",
                    "properties": {
                      "id": { "type": "integer" }
                    }
                  }
                }
              ]
            }
          ]
        }
        """)!.AsObject();

        var oai = GeminiOpenAiTranslator.TranslateRequest(geminiReq, "deepseek-v4-flash", stream: true);

        oai["model"]!.GetValue<string>().Should().Be("deepseek-v4-flash");
        oai["stream"]!.GetValue<bool>().Should().BeTrue();
        oai["max_tokens"]!.GetValue<int>().Should().Be(4096);
        oai["temperature"]!.GetValue<double>().Should().BeApproximately(0.2, 0.001);

        var messages = oai["messages"]!.AsArray();
        messages.Should().HaveCount(4);
        messages[0]!["role"]!.GetValue<string>().Should().Be("system");
        messages[0]!["content"]!.GetValue<string>().Should().Be("You are helpful.\nBe concise.");
        messages[1]!["role"]!.GetValue<string>().Should().Be("user");
        messages[1]!["content"]!.GetValue<string>().Should().Be("1+2=");
        messages[2]!["role"]!.GetValue<string>().Should().Be("assistant");
        messages[2]!["content"]!.GetValue<string>().Should().Be("3"); // thought skipped
        messages[3]!["role"]!.GetValue<string>().Should().Be("user");
        messages[3]!["content"]!.GetValue<string>().Should().Be("Read foo.txt");

        var tools = oai["tools"]!.AsArray();
        tools.Should().HaveCount(2);
        var fn0 = tools[0]!["function"]!.AsObject();
        fn0["name"]!.GetValue<string>().Should().Be("read_file");
        fn0["parameters"]!.AsObject().ContainsKey("$schema").Should().BeFalse();
        fn0["parameters"]!["required"]!.AsArray()[0]!.GetValue<string>().Should().Be("Path");

        var fn1 = tools[1]!["function"]!.AsObject();
        fn1["name"]!.GetValue<string>().Should().Be("legacy_tool");
        fn1["parameters"]!["properties"]!["id"]!["type"]!.GetValue<string>().Should().Be("integer");
    }

    [Fact]
    public void TranslateRequest_ShouldRoundTripFunctionCallAndFunctionResponse()
    {
        var geminiReq = JsonNode.Parse("""
        {
          "contents": [
            {
              "role": "user",
              "parts": [{ "text": "Check both files" }]
            },
            {
              "role": "model",
              "parts": [
                { "text": "thinking...", "thought": true },
                { "functionCall": { "name": "read_file", "args": { "Path": "a.txt" } } },
                { "functionCall": { "name": "read_file", "args": { "Path": "b.txt" } } }
              ]
            },
            {
              "role": "user",
              "parts": [
                { "functionResponse": { "name": "read_file", "response": { "content": "AAA" } } },
                { "functionResponse": { "name": "read_file", "response": { "content": "BBB" } } },
                { "text": "Now summarize." }
              ]
            }
          ]
        }
        """)!.AsObject();

        var oai = GeminiOpenAiTranslator.TranslateRequest(geminiReq, "deepseek-v4-flash", stream: false);
        var messages = oai["messages"]!.AsArray();

        messages.Should().HaveCount(5);
        var assistant = messages[1]!.AsObject();
        assistant["role"]!.GetValue<string>().Should().Be("assistant");
        var toolCalls = assistant["tool_calls"]!.AsArray();
        toolCalls.Should().HaveCount(2);

        var id0 = toolCalls[0]!["id"]!.GetValue<string>();
        var id1 = toolCalls[1]!["id"]!.GetValue<string>();
        id0.Should().NotBe(id1);
        toolCalls[0]!["function"]!["name"]!.GetValue<string>().Should().Be("read_file");
        toolCalls[0]!["function"]!["arguments"]!.GetValue<string>().Should().Contain("a.txt");

        messages[2]!["role"]!.GetValue<string>().Should().Be("tool");
        messages[2]!["tool_call_id"]!.GetValue<string>().Should().Be(id0);
        messages[2]!["content"]!.GetValue<string>().Should().Contain("AAA");

        messages[3]!["role"]!.GetValue<string>().Should().Be("tool");
        messages[3]!["tool_call_id"]!.GetValue<string>().Should().Be(id1);
        messages[3]!["content"]!.GetValue<string>().Should().Contain("BBB");

        messages[4]!["role"]!.GetValue<string>().Should().Be("user");
        messages[4]!["content"]!.GetValue<string>().Should().Be("Now summarize.");
    }

    [Fact]
    public void TranslateRequest_ShouldMapFunctionResponseInModelRoleTurnToToolMessage()
    {
        // agy 实际请求结构：functionResponse 位于 role=model 的轮次里
        var geminiReq = JsonNode.Parse("""
        {
          "contents": [
            {
              "role": "user",
              "parts": [{ "text": "请读取 hi.txt 并告诉我内容。" }]
            },
            {
              "role": "model",
              "parts": [
                {
                  "functionCall": {
                    "id": "612832aa-ef8a-4b37-b13c-3307e2e0b5fd",
                    "name": "read_file",
                    "args": { "Path": "hi.txt" }
                  }
                }
              ]
            },
            {
              "role": "model",
              "parts": [
                {
                  "functionResponse": {
                    "id": "612832aa-ef8a-4b37-b13c-3307e2e0b5fd",
                    "name": "read_file",
                    "response": { "output": "hello from hi.txt" }
                  }
                }
              ]
            }
          ]
        }
        """)!.AsObject();

        var oai = GeminiOpenAiTranslator.TranslateRequest(geminiReq, "deepseek-v4-flash", stream: true);
        var messages = oai["messages"]!.AsArray();

        messages.Should().HaveCount(3);
        messages[0]!["role"]!.GetValue<string>().Should().Be("user");

        var assistant = messages[1]!.AsObject();
        assistant["role"]!.GetValue<string>().Should().Be("assistant");
        var toolCalls = assistant["tool_calls"]!.AsArray();
        toolCalls.Should().HaveCount(1);
        toolCalls[0]!["id"]!.GetValue<string>().Should().Be("612832aa-ef8a-4b37-b13c-3307e2e0b5fd");

        messages[2]!["role"]!.GetValue<string>().Should().Be("tool");
        messages[2]!["tool_call_id"]!.GetValue<string>().Should().Be("612832aa-ef8a-4b37-b13c-3307e2e0b5fd");
        messages[2]!["content"]!.GetValue<string>().Should().Contain("hello from hi.txt");
    }

    [Fact]
    public void TranslateRequest_ShouldOrderAssistantBeforeToolMessagesInMixedModelTurn()
    {
        var geminiReq = JsonNode.Parse("""
        {
          "contents": [
            {
              "role": "user",
              "parts": [{ "text": "run it" }]
            },
            {
              "role": "model",
              "parts": [
                { "text": "running" },
                { "functionResponse": { "name": "run", "response": { "output": "ok" } } }
              ]
            }
          ]
        }
        """)!.AsObject();

        var oai = GeminiOpenAiTranslator.TranslateRequest(geminiReq, "deepseek-v4-flash", stream: true);
        var messages = oai["messages"]!.AsArray();

        messages.Should().HaveCount(3);
        messages[1]!["role"]!.GetValue<string>().Should().Be("assistant");
        messages[1]!["content"]!.GetValue<string>().Should().Be("running");
        messages[2]!["role"]!.GetValue<string>().Should().Be("tool");
        messages[2]!["content"]!.GetValue<string>().Should().Contain("ok");
    }

    [Fact]
    public void TranslateRequest_ShouldMapInlineDataToImageUrlContent()
    {
        var geminiReq = JsonNode.Parse("""
        {
          "contents": [
            {
              "role": "user",
              "parts": [
                { "text": "看这张截图" },
                { "inlineData": { "mimeType": "image/png", "data": "QUJD" } },
                { "text": "行内容参考截图" }
              ]
            }
          ]
        }
        """)!.AsObject();

        var oai = GeminiOpenAiTranslator.TranslateRequest(geminiReq, "deepseek-v4-flash", stream: true);
        var messages = oai["messages"]!.AsArray();

        messages.Should().HaveCount(1);
        var content = messages[0]!["content"]!.AsArray();
        content.Should().HaveCount(3);
        content[0]!["type"]!.GetValue<string>().Should().Be("text");
        content[0]!["text"]!.GetValue<string>().Should().Be("看这张截图");
        content[1]!["type"]!.GetValue<string>().Should().Be("image_url");
        content[1]!["image_url"]!["url"]!.GetValue<string>().Should().Be("data:image/png;base64,QUJD");
        content[2]!["type"]!.GetValue<string>().Should().Be("text");
        content[2]!["text"]!.GetValue<string>().Should().Be("行内容参考截图");
    }

    [Fact]
    public void TranslateRequest_ShouldMapInlineDataOnlyTurnAndMixedWithToolResponse()
    {
        var geminiReq = JsonNode.Parse("""
        {
          "contents": [
            {
              "role": "user",
              "parts": [
                { "inline_data": { "mime_type": "image/jpeg", "data": "REVG" } }
              ]
            },
            {
              "role": "user",
              "parts": [
                { "functionResponse": { "name": "shot", "response": { "output": "ok" } } },
                { "text": "继续" }
              ]
            }
          ]
        }
        """)!.AsObject();

        var oai = GeminiOpenAiTranslator.TranslateRequest(geminiReq, "deepseek-v4-flash", stream: true);
        var messages = oai["messages"]!.AsArray();

        messages.Should().HaveCount(3);
        var imgContent = messages[0]!["content"]!.AsArray();
        imgContent.Should().HaveCount(1);
        imgContent[0]!["image_url"]!["url"]!.GetValue<string>().Should().Be("data:image/jpeg;base64,REVG");

        messages[1]!["role"]!.GetValue<string>().Should().Be("tool");
        messages[2]!["role"]!.GetValue<string>().Should().Be("user");
        messages[2]!["content"]!.GetValue<string>().Should().Be("继续");
    }

    [Fact]
    public void StreamConverter_ShouldTranslateReasoningTextUsageAndMultiChunkToolCalls()
    {
        var converter = GeminiOpenAiTranslator.CreateStreamConverter();

        var c1 = converter.ProcessChunk(JsonNode.Parse("""
        {
          "choices": [{ "index": 0, "delta": { "reasoning_content": "先想一下" } }]
        }
        """)!.AsObject());
        c1.Should().NotBeNull();
        c1!["candidates"]![0]!["content"]!["parts"]![0]!["thought"]!.GetValue<bool>().Should().BeTrue();
        c1["candidates"]![0]!["content"]!["parts"]![0]!["text"]!.GetValue<string>().Should().Be("先想一下");

        var c2 = converter.ProcessChunk(JsonNode.Parse("""
        {
          "choices": [{ "index": 0, "delta": { "content": "准备读文件" } }]
        }
        """)!.AsObject());
        c2!["candidates"]![0]!["content"]!["parts"]![0]!["text"]!.GetValue<string>().Should().Be("准备读文件");

        // 工具调用分多片到达，中间片不提前发射
        converter.ProcessChunk(JsonNode.Parse("""
        {
          "choices": [{
            "index": 0,
            "delta": {
              "tool_calls": [{ "index": 0, "id": "call_1", "type": "function", "function": { "name": "read_file", "arguments": "{\"Path\":" } }]
            }
          }]
        }
        """)!.AsObject()).Should().BeNull();

        converter.ProcessChunk(JsonNode.Parse("""
        {
          "choices": [{
            "index": 0,
            "delta": {
              "tool_calls": [{ "index": 0, "function": { "arguments": "\"C:/a.txt\"}" } }]
            }
          }]
        }
        """)!.AsObject()).Should().BeNull();

        // finish_reason = tool_calls 时聚合输出 functionCall
        var cEnd = converter.ProcessChunk(JsonNode.Parse("""
        {
          "choices": [{ "index": 0, "delta": {}, "finish_reason": "tool_calls" }],
          "usage": { "prompt_tokens": 100, "completion_tokens": 25, "total_tokens": 125 }
        }
        """)!.AsObject());

        cEnd.Should().NotBeNull();
        var cand = cEnd!["candidates"]![0]!.AsObject();
        cand["finishReason"]!.GetValue<string>().Should().Be("STOP");
        var fc = cand["content"]!["parts"]![0]!["functionCall"]!.AsObject();
        fc["name"]!.GetValue<string>().Should().Be("read_file");
        fc["args"]!["Path"]!.GetValue<string>().Should().Be("C:/a.txt");

        cEnd["usageMetadata"]!["promptTokenCount"]!.GetValue<int>().Should().Be(100);
        cEnd["usageMetadata"]!["candidatesTokenCount"]!.GetValue<int>().Should().Be(25);
        cEnd["usageMetadata"]!["totalTokenCount"]!.GetValue<int>().Should().Be(125);
    }

    [Fact]
    public void TranslateNonStreamingResponse_ShouldConvertContentReasoningToolCallsAndUsage()
    {
        var oaiResp = JsonNode.Parse("""
        {
          "choices": [{
            "index": 0,
            "finish_reason": "length",
            "message": {
              "role": "assistant",
              "reasoning_content": "step1",
              "content": "Short Title",
              "tool_calls": [{
                "id": "call_x",
                "type": "function",
                "function": { "name": "search_web", "arguments": "{\"query\":\"acp\"}" }
              }]
            }
          }],
          "usage": { "prompt_tokens": 12, "completion_tokens": 4, "total_tokens": 16 }
        }
        """)!.AsObject();

        var gemini = GeminiOpenAiTranslator.TranslateNonStreamingResponse(oaiResp);
        var cand = gemini["candidates"]![0]!.AsObject();
        cand["finishReason"]!.GetValue<string>().Should().Be("MAX_TOKENS");

        var parts = cand["content"]!["parts"]!.AsArray();
        parts.Should().HaveCount(3);
        parts[0]!["thought"]!.GetValue<bool>().Should().BeTrue();
        parts[0]!["text"]!.GetValue<string>().Should().Be("step1");
        parts[1]!["text"]!.GetValue<string>().Should().Be("Short Title");
        parts[2]!["functionCall"]!["name"]!.GetValue<string>().Should().Be("search_web");
        parts[2]!["functionCall"]!["args"]!["query"]!.GetValue<string>().Should().Be("acp");
        gemini["usageMetadata"]!["totalTokenCount"]!.GetValue<int>().Should().Be(16);
    }

    [Fact]
    public void OpenAiSseReader_ShouldDecodeSplitMultiByteUtf8AcrossChunks()
    {
        var sseLine = "data: {\"choices\":[{\"delta\":{\"content\":\"你好世界\"}}]}\r\ndata: [DONE]\r\n";
        var raw = Encoding.UTF8.GetBytes(sseLine);

        var reader = new OpenAiSseReader();
        var chunks = new List<JsonObject>();

        // 逐字节喂入，确保跨 chunk 的中文 UTF-8 字节不会乱码
        for (var i = 0; i < raw.Length; i++)
        {
            chunks.AddRange(reader.Feed(raw.AsSpan(i, 1)));
        }

        chunks.AddRange(reader.Flush());
        chunks.Should().HaveCount(1);
        chunks[0]["choices"]![0]!["delta"]!["content"]!.GetValue<string>().Should().Be("你好世界");
    }

    [Fact]
    public void OpenAiProxyOptions_ValidateAndClone_ShouldGuardInvalidSettings()
    {
        var valid = new OpenAiProxyOptions
        {
            BaseUrl = "https://gz.nbotu.com",
            ApiKey = "sk-test",
            Model = "deepseek-v4-flash",
            ChildHttpProxy = "http://192.168.100.1:32124",
        };
        valid.IsEnabled.Should().BeTrue();
        valid.Validate();
        var cloned = valid.Clone();
        cloned.BaseUrl.Should().Be(valid.BaseUrl);
        cloned.Model.Should().Be(valid.Model);

        var missingKey = new OpenAiProxyOptions { BaseUrl = "https://gz.nbotu.com" };
        var actKey = () => missingKey.Validate();
        actKey.Should().Throw<ArgumentException>();

        var absoluteAppData = new OpenAiProxyOptions
        {
            BaseUrl = "https://gz.nbotu.com",
            ApiKey = "sk-test",
            AppDataDirName = @"C:\absolute\dir",
        };
        var actDir = () => absoluteAppData.Validate();
        actDir.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("https://gz.nbotu.com", "https://gz.nbotu.com/v1/chat/completions")]
    [InlineData("https://gz.nbotu.com/", "https://gz.nbotu.com/v1/chat/completions")]
    [InlineData("https://gz.nbotu.com/v1", "https://gz.nbotu.com/v1/chat/completions")]
    [InlineData("https://api.deepseek.com/anthropic", "https://api.deepseek.com/v1/chat/completions")]
    [InlineData("https://api.deepseek.com/anthropic/", "https://api.deepseek.com/v1/chat/completions")]
    [InlineData("https://gz.nbotu.com/v1/chat/completions", "https://gz.nbotu.com/v1/chat/completions")]
    public void ResolveChatCompletionsUrl_ShouldNormalizeAnthropicAndV1Suffixes(string input, string expected)
    {
        GeminiOpenAiTranslator.ResolveChatCompletionsUrl(input).Should().Be(expected);
    }
}
