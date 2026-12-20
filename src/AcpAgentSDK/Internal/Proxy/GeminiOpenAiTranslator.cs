using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AcpAgentSDK.Internal.Proxy;

/// <summary>
/// Gemini GenerateContent 协议与 OpenAI Chat Completions 协议之间的纯静态双向转换器。
/// </summary>
internal static class GeminiOpenAiTranslator
{
    /// <summary>将 Gemini generateContent / streamGenerateContent 请求体转换为 OpenAI Chat Completions 请求体。</summary>
    public static JsonObject TranslateRequest(
        JsonObject geminiRequest,
        string targetModel,
        bool stream)
    {
        var messages = new JsonArray();

        // 1. systemInstruction / system_instruction -> role: system
        var systemText = ExtractSystemInstruction(geminiRequest);
        if (!string.IsNullOrWhiteSpace(systemText))
        {
            messages.Add(new JsonObject
            {
                ["role"] = "system",
                ["content"] = systemText,
            });
        }

        // 2. contents -> OpenAI messages（维护 pending tool calls 以匹配未带 id 的 functionResponse）
        var pendingToolCalls = new List<(string Id, string Name)>();
        var callSeq = 0;

        if (geminiRequest["contents"] is JsonArray contents)
        {
            foreach (var itemNode in contents)
            {
                if (itemNode is not JsonObject item)
                {
                    continue;
                }

                var role = item["role"]?.GetValue<string>() ?? "user";
                var parts = item["parts"] as JsonArray;
                if (parts is null || parts.Count == 0)
                {
                    continue;
                }

                if (string.Equals(role, "model", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase))
                {
                    AppendAssistantMessages(parts, messages, pendingToolCalls, ref callSeq);
                }
                else
                {
                    AppendUserAndToolMessages(parts, messages, pendingToolCalls, ref callSeq);
                }
            }
        }

        var openAiRequest = new JsonObject
        {
            ["model"] = targetModel,
            ["messages"] = messages,
            ["stream"] = stream,
        };

        // 3. tools[].functionDeclarations -> OpenAI tools
        var openAiTools = TranslateTools(geminiRequest["tools"] as JsonArray);
        if (openAiTools is { Count: > 0 })
        {
            openAiRequest["tools"] = openAiTools;
        }

        // 4. generationConfig -> max_tokens / temperature / top_p / stop
        if (geminiRequest["generationConfig"] is JsonObject genConfig)
        {
            if (TryGetInt(genConfig["maxOutputTokens"], out var maxTokens) && maxTokens > 0)
            {
                openAiRequest["max_tokens"] = maxTokens;
            }

            if (TryGetDouble(genConfig["temperature"], out var temperature))
            {
                openAiRequest["temperature"] = temperature;
            }

            if (TryGetDouble(genConfig["topP"], out var topP))
            {
                openAiRequest["top_p"] = topP;
            }

            if (genConfig["stopSequences"] is JsonArray stopSeq && stopSeq.Count > 0)
            {
                openAiRequest["stop"] = stopSeq.DeepClone();
            }
        }

        return openAiRequest;
    }

    /// <summary>将 OpenAI 非流式 Chat Completions 响应转换为 Gemini generateContent 响应。</summary>
    public static JsonObject TranslateNonStreamingResponse(JsonObject openAiResponse)
    {
        var parts = new JsonArray();
        string? finishReason = null;

        if (openAiResponse["choices"] is JsonArray choices
            && choices.Count > 0
            && choices[0] is JsonObject choice)
        {
            if (choice["message"] is JsonObject message)
            {
                var reasoning = GetNonEmptyString(message["reasoning_content"])
                    ?? GetNonEmptyString(message["reasoning"]);
                if (reasoning is not null)
                {
                    parts.Add(new JsonObject
                    {
                        ["text"] = reasoning,
                        ["thought"] = true,
                    });
                }

                var content = ExtractMessageText(message["content"]);
                if (!string.IsNullOrEmpty(content))
                {
                    parts.Add(new JsonObject
                    {
                        ["text"] = content,
                    });
                }

                if (message["tool_calls"] is JsonArray toolCalls)
                {
                    foreach (var tcNode in toolCalls)
                    {
                        if (tcNode is not JsonObject tc)
                        {
                            continue;
                        }

                        var fn = tc["function"] as JsonObject;
                        var name = GetNonEmptyString(fn?["name"]);
                        if (name is null)
                        {
                            continue;
                        }

                        var argsText = GetNonEmptyString(fn?["arguments"]) ?? "{}";
                        parts.Add(BuildGeminiFunctionCallPart(name, argsText));
                    }
                }
            }

            finishReason = MapFinishReason(GetNonEmptyString(choice["finish_reason"]));
        }

        var candidate = new JsonObject
        {
            ["content"] = new JsonObject
            {
                ["role"] = "model",
                ["parts"] = parts,
            },
            ["index"] = 0,
            ["finishReason"] = finishReason ?? "STOP",
        };

        var result = new JsonObject
        {
            ["candidates"] = new JsonArray { candidate },
        };

        if (BuildUsageMetadata(openAiResponse["usage"] as JsonObject) is { } usageMetadata)
        {
            result["usageMetadata"] = usageMetadata;
        }

        return result;
    }

    /// <summary>从 Gemini URL 路径中提取模型名（如 /v1beta/models/gemini-3.1-pro:streamGenerateContent）。</summary>
    public static string ExtractModelFromPath(string path)
    {
        const string marker = "/models/";
        var idx = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return "";
        }

        var tail = path[(idx + marker.Length)..];
        var colon = tail.IndexOf(':');
        if (colon >= 0)
        {
            tail = tail[..colon];
        }

        var slash = tail.IndexOf('/');
        if (slash >= 0)
        {
            tail = tail[..slash];
        }

        return Uri.UnescapeDataString(tail);
    }

    /// <summary>根据请求路径和查询参数判断是否为流式 SSE 请求。</summary>
    public static bool IsStreamingRequest(string path, string query) =>
        path.Contains(":streamGenerateContent", StringComparison.OrdinalIgnoreCase)
        || query.Contains("alt=sse", StringComparison.OrdinalIgnoreCase);

    /// <summary>规范化上游 OpenAI Chat Completions 完整 URL（兼容带末尾 /anthropic 或 /v1 的根地址）。</summary>
    public static string ResolveChatCompletionsUrl(string baseUrl)
    {
        var trimmed = baseUrl.Trim().TrimEnd('/');
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (trimmed.EndsWith("/anthropic", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^"/anthropic".Length].TrimEnd('/');
        }

        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed + "/chat/completions";
        }

        return trimmed + "/v1/chat/completions";
    }

    /// <summary>规范化上游 OpenAI Images Generations 完整 URL（兼容带末尾 /anthropic、/v1 或 /chat/completions 的根地址）。</summary>
    public static string ResolveImagesGenerationsUrl(string baseUrl)
    {
        var trimmed = baseUrl.Trim().TrimEnd('/');
        if (trimmed.EndsWith("/images/generations", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed[..^"/chat/completions".Length] + "/images/generations";
        }

        if (trimmed.EndsWith("/anthropic", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^"/anthropic".Length].TrimEnd('/');
        }

        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed + "/images/generations";
        }

        return trimmed + "/v1/images/generations";
    }

    /// <summary>判断是否为 Gemini 生图请求（generationConfig.responseModalities 含 IMAGE，或路径模型名含 image/imagen）。</summary>
    public static bool IsImageGenerationRequest(JsonObject geminiRequest, string pathModel)
    {
        var genConfig = geminiRequest["generationConfig"] as JsonObject
            ?? geminiRequest["generation_config"] as JsonObject;
        var modalities = genConfig?["responseModalities"] as JsonArray
            ?? genConfig?["response_modalities"] as JsonArray;
        if (modalities is not null)
        {
            foreach (var item in modalities)
            {
                if (item is JsonValue val
                    && val.TryGetValue<string>(out var modality)
                    && string.Equals(modality, "IMAGE", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return !string.IsNullOrWhiteSpace(pathModel)
            && (pathModel.Contains("image", StringComparison.OrdinalIgnoreCase)
                || pathModel.Contains("imagen", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>将 Gemini 生图请求转换为 OpenAI <c>/v1/images/generations</c> 请求体。</summary>
    public static JsonObject TranslateImageGenerationRequest(JsonObject geminiRequest, string imageModel)
    {
        var promptParts = new List<string>();
        if (geminiRequest["contents"] is JsonArray contents)
        {
            foreach (var itemNode in contents)
            {
                if (itemNode is not JsonObject item || item["parts"] is not JsonArray parts)
                {
                    continue;
                }

                foreach (var partNode in parts)
                {
                    if (partNode is JsonObject part
                        && GetNonEmptyString(part["text"]) is { } text)
                    {
                        promptParts.Add(text);
                    }
                }
            }
        }

        var prompt = string.Join("\n", promptParts).Trim();
        var genConfig = geminiRequest["generationConfig"] as JsonObject
            ?? geminiRequest["generation_config"] as JsonObject;
        var imageConfig = genConfig?["imageConfig"] as JsonObject
            ?? genConfig?["image_config"] as JsonObject;
        var aspectRatio = GetNonEmptyString(imageConfig?["aspectRatio"])
            ?? GetNonEmptyString(imageConfig?["aspect_ratio"]);

        var size = MapAspectRatioToOpenAiSize(aspectRatio);

        return new JsonObject
        {
            ["model"] = imageModel,
            ["prompt"] = prompt,
            ["n"] = 1,
            ["size"] = size,
            ["response_format"] = "b64_json",
        };
    }

    /// <summary>将 base64 图像数据封装为 Gemini <c>generateContent</c> 的 <c>inlineData</c> 响应体。</summary>
    public static JsonObject BuildGeminiImageResponse(string base64Data, string mimeType = "image/png")
    {
        return new JsonObject
        {
            ["candidates"] = new JsonArray
            {
                new JsonObject
                {
                    ["content"] = new JsonObject
                    {
                        ["role"] = "model",
                        ["parts"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["inlineData"] = new JsonObject
                                {
                                    ["mimeType"] = string.IsNullOrWhiteSpace(mimeType) ? "image/png" : mimeType,
                                    ["data"] = base64Data,
                                },
                            },
                        },
                    },
                    ["index"] = 0,
                    ["finishReason"] = "STOP",
                },
            },
        };
    }

    private static string MapAspectRatioToOpenAiSize(string? aspectRatio)
    {
        return aspectRatio?.Trim() switch
        {
            "16:9" or "4:3" or "3:2" or "21:9" => "1536x1024",
            "9:16" or "3:4" or "2:3" => "1024x1536",
            _ => "1024x1024",
        };
    }

    /// <summary>创建一次流式响应转换状态机，用于按块转换 OpenAI SSE 到 Gemini SSE。</summary>
    public static OpenAiStreamToGeminiConverter CreateStreamConverter() => new();

    internal static JsonObject BuildGeminiFunctionCallPart(string name, string argumentsJson)
    {
        JsonObject argsObj;
        try
        {
            var parsed = string.IsNullOrWhiteSpace(argumentsJson) ? null : JsonNode.Parse(argumentsJson);
            argsObj = parsed as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            argsObj = new JsonObject();
        }

        return new JsonObject
        {
            ["functionCall"] = new JsonObject
            {
                ["name"] = name,
                ["args"] = argsObj,
            },
        };
    }

    internal static string? MapFinishReason(string? openAiFinishReason)
    {
        if (string.IsNullOrWhiteSpace(openAiFinishReason))
        {
            return null;
        }

        return openAiFinishReason.ToLowerInvariant() switch
        {
            "stop" => "STOP",
            "tool_calls" => "STOP",
            "function_call" => "STOP",
            "length" => "MAX_TOKENS",
            "content_filter" => "SAFETY",
            _ => "STOP",
        };
    }

    internal static JsonObject? BuildUsageMetadata(JsonObject? usage)
    {
        if (usage is null)
        {
            return null;
        }

        var promptTokens = TryGetInt(usage["prompt_tokens"], out var p) ? p : 0;
        var completionTokens = TryGetInt(usage["completion_tokens"], out var c) ? c : 0;
        var totalTokens = TryGetInt(usage["total_tokens"], out var t) ? t : promptTokens + completionTokens;

        return new JsonObject
        {
            ["promptTokenCount"] = promptTokens,
            ["candidatesTokenCount"] = completionTokens,
            ["totalTokenCount"] = totalTokens,
        };
    }

    private static string ExtractSystemInstruction(JsonObject geminiRequest)
    {
        var sysNode = geminiRequest["systemInstruction"] ?? geminiRequest["system_instruction"];
        if (sysNode is null)
        {
            return "";
        }

        if (sysNode is JsonValue val && val.TryGetValue<string>(out var raw))
        {
            return raw;
        }

        if (sysNode is JsonObject obj && obj["parts"] is JsonArray parts)
        {
            var lines = new List<string>();
            foreach (var partNode in parts)
            {
                if (partNode is JsonObject part)
                {
                    var text = GetNonEmptyString(part["text"]);
                    if (text is not null)
                    {
                        lines.Add(text);
                    }
                }
            }

            return string.Join("\n", lines);
        }

        return "";
    }

    private static void AppendAssistantMessages(
        JsonArray parts,
        JsonArray messages,
        List<(string Id, string Name)> pendingToolCalls,
        ref int callSeq)
    {
        var texts = new List<string>();
        var toolCalls = new JsonArray();
        var toolResponses = new List<JsonObject>();

        foreach (var partNode in parts)
        {
            if (partNode is not JsonObject part)
            {
                continue;
            }

            // 跳过历史思考内容，避免作为普通助手正文回传给 OpenAI 上游。
            if (IsThoughtPart(part))
            {
                continue;
            }

            // agy 会把 functionResponse 放在 role=model 的轮次里，必须转成 tool 消息，否则模型看不到工具输出。
            if (part["functionResponse"] is JsonObject fr)
            {
                toolResponses.Add(fr);
                continue;
            }

            if (part["functionCall"] is JsonObject fc)
            {
                var name = GetNonEmptyString(fc["name"]);
                if (name is null)
                {
                    continue;
                }

                var callId = GetNonEmptyString(fc["id"]) ?? $"call_{++callSeq}";
                var argsNode = fc["args"];
                var argsJson = argsNode is null ? "{}" : argsNode.ToJsonString();

                pendingToolCalls.Add((callId, name));
                toolCalls.Add(new JsonObject
                {
                    ["id"] = callId,
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = name,
                        ["arguments"] = argsJson,
                    },
                });
                continue;
            }

            var text = GetNonEmptyString(part["text"]);
            if (text is not null)
            {
                texts.Add(text);
            }
        }

        if (texts.Count > 0 || toolCalls.Count > 0)
        {
            var msg = new JsonObject
            {
                ["role"] = "assistant",
                ["content"] = texts.Count > 0 ? string.Join("\n", texts) : null,
            };

            if (toolCalls.Count > 0)
            {
                msg["tool_calls"] = toolCalls;
            }

            messages.Add(msg);
        }

        foreach (var fr in toolResponses)
        {
            AppendToolMessage(fr, messages, pendingToolCalls, ref callSeq);
        }
    }

    private static void AppendUserAndToolMessages(
        JsonArray parts,
        JsonArray messages,
        List<(string Id, string Name)> pendingToolCalls,
        ref int callSeq)
    {
        var userTexts = new List<string>();
        var contentParts = new JsonArray();
        var hasImage = false;

        foreach (var partNode in parts)
        {
            if (partNode is not JsonObject part)
            {
                continue;
            }

            if (IsThoughtPart(part))
            {
                continue;
            }

            if (part["functionResponse"] is JsonObject fr)
            {
                AppendToolMessage(fr, messages, pendingToolCalls, ref callSeq);
                continue;
            }

            var inlineData = part["inlineData"] as JsonObject ?? part["inline_data"] as JsonObject;
            if (inlineData is not null)
            {
                var data = GetNonEmptyString(inlineData["data"]);
                if (data is not null)
                {
                    var mimeType = GetNonEmptyString(inlineData["mimeType"])
                        ?? GetNonEmptyString(inlineData["mime_type"])
                        ?? "image/png";
                    contentParts.Add(new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject
                        {
                            ["url"] = $"data:{mimeType};base64,{data}",
                        },
                    });
                    hasImage = true;
                }

                continue;
            }

            var text = GetNonEmptyString(part["text"]);
            if (text is not null)
            {
                userTexts.Add(text);
                contentParts.Add(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = text,
                });
            }
        }

        if (userTexts.Count > 0 || contentParts.Count > 0)
        {
            JsonNode content = hasImage
                ? contentParts
                : JsonValue.Create(string.Join("\n", userTexts))!;

            messages.Add(new JsonObject
            {
                ["role"] = "user",
                ["content"] = content,
            });
        }
    }

    private static void AppendToolMessage(
        JsonObject fr,
        JsonArray messages,
        List<(string Id, string Name)> pendingToolCalls,
        ref int callSeq)
    {
        var name = GetNonEmptyString(fr["name"]) ?? "unknown";
        var explicitId = GetNonEmptyString(fr["id"]);
        var callId = ResolveToolCallId(explicitId, name, pendingToolCalls, ref callSeq);

        var responseNode = fr["response"];
        var contentText = responseNode is null
            ? "{}"
            : responseNode is JsonValue rv && rv.TryGetValue<string>(out var s)
                ? s
                : responseNode.ToJsonString();

        messages.Add(new JsonObject
        {
            ["role"] = "tool",
            ["tool_call_id"] = callId,
            ["content"] = contentText,
        });
    }

    private static string ResolveToolCallId(
        string? explicitId,
        string name,
        List<(string Id, string Name)> pendingToolCalls,
        ref int callSeq)
    {
        if (!string.IsNullOrWhiteSpace(explicitId))
        {
            var idxById = pendingToolCalls.FindIndex(item => string.Equals(item.Id, explicitId, StringComparison.Ordinal));
            if (idxById >= 0)
            {
                pendingToolCalls.RemoveAt(idxById);
            }

            return explicitId;
        }

        var idxByName = pendingToolCalls.FindIndex(item => string.Equals(item.Name, name, StringComparison.Ordinal));
        if (idxByName >= 0)
        {
            var matched = pendingToolCalls[idxByName].Id;
            pendingToolCalls.RemoveAt(idxByName);
            return matched;
        }

        if (pendingToolCalls.Count > 0)
        {
            var first = pendingToolCalls[0].Id;
            pendingToolCalls.RemoveAt(0);
            return first;
        }

        return $"call_{++callSeq}";
    }

    private static JsonArray? TranslateTools(JsonArray? geminiTools)
    {
        if (geminiTools is null || geminiTools.Count == 0)
        {
            return null;
        }

        var result = new JsonArray();
        foreach (var toolNode in geminiTools)
        {
            if (toolNode is not JsonObject toolObj)
            {
                continue;
            }

            var declarations = toolObj["functionDeclarations"] as JsonArray
                ?? toolObj["function_declarations"] as JsonArray;
            if (declarations is null)
            {
                continue;
            }

            foreach (var declNode in declarations)
            {
                if (declNode is not JsonObject decl)
                {
                    continue;
                }

                var name = GetNonEmptyString(decl["name"]);
                if (name is null)
                {
                    continue;
                }

                var fnObj = new JsonObject
                {
                    ["name"] = name,
                };

                var description = GetNonEmptyString(decl["description"]);
                if (description is not null)
                {
                    fnObj["description"] = description;
                }

                var rawParams = decl["parametersJsonSchema"]
                    ?? decl["parameters_json_schema"]
                    ?? decl["parameters"];
                if (rawParams is JsonObject paramObj)
                {
                    var cloned = (JsonObject)paramObj.DeepClone();
                    cloned.Remove("$schema");
                    fnObj["parameters"] = cloned;
                }
                else
                {
                    fnObj["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject(),
                    };
                }

                result.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = fnObj,
                });
            }
        }

        return result;
    }

    private static bool IsThoughtPart(JsonObject part) =>
        part["thought"] is JsonValue thoughtVal
        && thoughtVal.TryGetValue<bool>(out var isThought)
        && isThought;

    private static string? ExtractMessageText(JsonNode? contentNode)
    {
        if (contentNode is null)
        {
            return null;
        }

        if (contentNode is JsonValue val && val.TryGetValue<string>(out var text))
        {
            return text;
        }

        if (contentNode is JsonArray arr)
        {
            var sb = new StringBuilder();
            foreach (var item in arr)
            {
                if (item is JsonObject obj && GetNonEmptyString(obj["text"]) is { } partText)
                {
                    sb.Append(partText);
                }
            }

            return sb.Length > 0 ? sb.ToString() : null;
        }

        return null;
    }

    internal static string? GetNonEmptyString(JsonNode? node)
    {
        if (node is JsonValue val && val.TryGetValue<string>(out var text) && text.Length > 0)
        {
            return text;
        }

        return null;
    }

    private static bool TryGetInt(JsonNode? node, out int value)
    {
        if (node is JsonValue val)
        {
            if (val.TryGetValue<int>(out value))
            {
                return true;
            }

            if (val.TryGetValue<long>(out var l) && l >= int.MinValue && l <= int.MaxValue)
            {
                value = (int)l;
                return true;
            }
        }

        value = 0;
        return false;
    }

    private static bool TryGetDouble(JsonNode? node, out double value)
    {
        if (node is JsonValue val && val.TryGetValue<double>(out value))
        {
            return true;
        }

        value = 0;
        return false;
    }
}

/// <summary>有状态的 OpenAI SSE → Gemini SSE 增量转换器，支持多片 tool_calls 聚合。</summary>
internal sealed class OpenAiStreamToGeminiConverter
{
    private readonly SortedDictionary<int, ToolCallAccumulator> _toolCalls = new();

    /// <summary>处理单个 OpenAI SSE JSON 块，若产生可下发的 Gemini 块则返回非 null。</summary>
    public JsonObject? ProcessChunk(JsonObject chunk)
    {
        var parts = new JsonArray();
        string? finishReason = null;

        if (chunk["choices"] is JsonArray choices
            && choices.Count > 0
            && choices[0] is JsonObject choice)
        {
            if (choice["delta"] is JsonObject delta)
            {
                var reasoning = GeminiOpenAiTranslator.GetNonEmptyString(delta["reasoning_content"])
                    ?? GeminiOpenAiTranslator.GetNonEmptyString(delta["reasoning"]);
                if (reasoning is not null)
                {
                    parts.Add(new JsonObject
                    {
                        ["text"] = reasoning,
                        ["thought"] = true,
                    });
                }

                var content = GeminiOpenAiTranslator.GetNonEmptyString(delta["content"]);
                if (content is not null)
                {
                    parts.Add(new JsonObject
                    {
                        ["text"] = content,
                    });
                }

                if (delta["tool_calls"] is JsonArray toolCallDeltas)
                {
                    AccumulateToolCalls(toolCallDeltas);
                }
            }

            var rawFinish = GeminiOpenAiTranslator.GetNonEmptyString(choice["finish_reason"]);
            if (rawFinish is not null)
            {
                finishReason = GeminiOpenAiTranslator.MapFinishReason(rawFinish);
                FlushToolCallsInto(parts);
            }
        }

        var usageMetadata = GeminiOpenAiTranslator.BuildUsageMetadata(chunk["usage"] as JsonObject);
        if (parts.Count == 0 && finishReason is null && usageMetadata is null)
        {
            return null;
        }

        var candidate = new JsonObject
        {
            ["content"] = new JsonObject
            {
                ["role"] = "model",
                ["parts"] = parts,
            },
            ["index"] = 0,
        };

        if (finishReason is not null)
        {
            candidate["finishReason"] = finishReason;
        }

        var geminiChunk = new JsonObject
        {
            ["candidates"] = new JsonArray { candidate },
        };

        if (usageMetadata is not null)
        {
            geminiChunk["usageMetadata"] = usageMetadata;
        }

        return geminiChunk;
    }

    /// <summary>流结束时冲刷尚未输出的聚合工具调用（兼容未发送 finish_reason 就直接 [DONE] 的上游）。</summary>
    public JsonObject? FlushPending()
    {
        if (_toolCalls.Count == 0)
        {
            return null;
        }

        var parts = new JsonArray();
        FlushToolCallsInto(parts);
        if (parts.Count == 0)
        {
            return null;
        }

        return new JsonObject
        {
            ["candidates"] = new JsonArray
            {
                new JsonObject
                {
                    ["content"] = new JsonObject
                    {
                        ["role"] = "model",
                        ["parts"] = parts,
                    },
                    ["index"] = 0,
                    ["finishReason"] = "STOP",
                },
            },
        };
    }

    private void AccumulateToolCalls(JsonArray toolCallDeltas)
    {
        var fallbackIndex = 0;
        foreach (var item in toolCallDeltas)
        {
            if (item is not JsonObject tc)
            {
                continue;
            }

            var index = tc["index"] is JsonValue idxVal && idxVal.TryGetValue<int>(out var parsedIdx)
                ? parsedIdx
                : fallbackIndex;
            fallbackIndex = index + 1;

            if (!_toolCalls.TryGetValue(index, out var acc))
            {
                acc = new ToolCallAccumulator();
                _toolCalls[index] = acc;
            }

            if (GeminiOpenAiTranslator.GetNonEmptyString(tc["id"]) is { } id)
            {
                acc.Id = id;
            }

            if (tc["function"] is JsonObject fn)
            {
                if (GeminiOpenAiTranslator.GetNonEmptyString(fn["name"]) is { } name)
                {
                    acc.Name += name;
                }

                if (fn["arguments"] is JsonValue argVal && argVal.TryGetValue<string>(out var argChunk))
                {
                    acc.Arguments.Append(argChunk);
                }
            }
        }
    }

    private void FlushToolCallsInto(JsonArray parts)
    {
        if (_toolCalls.Count == 0)
        {
            return;
        }

        foreach (var acc in _toolCalls.Values)
        {
            if (string.IsNullOrWhiteSpace(acc.Name))
            {
                continue;
            }

            parts.Add(GeminiOpenAiTranslator.BuildGeminiFunctionCallPart(acc.Name, acc.Arguments.ToString()));
        }

        _toolCalls.Clear();
    }

    private sealed class ToolCallAccumulator
    {
        public string Id { get; set; } = "";

        public string Name { get; set; } = "";

        public StringBuilder Arguments { get; } = new();
    }
}
