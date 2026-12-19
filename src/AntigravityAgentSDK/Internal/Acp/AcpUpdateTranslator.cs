using System.Text;
using System.Text.Json.Nodes;

namespace AntigravityAgentSDK.Internal.Acp;

/// <summary>
/// 维护单轮对话内的聚合状态，把 ACP 的零散 <c>session/update</c> 通知转换为：
/// 1) 实时流式消息（<see cref="StreamEvent"/> / <see cref="ToolCallMessage"/> / <see cref="PlanMessage"/> / <see cref="SystemMessage"/>）
/// 2) 回合结束时的完整 <see cref="AssistantMessage"/> 与 <see cref="ResultMessage"/>。
/// </summary>
internal sealed class AcpTurnAccumulator
{
    private readonly StringBuilder _textBuffer = new();
    private readonly StringBuilder _thinkingBuffer = new();
    private readonly List<ContentBlock> _blocks = new();
    private readonly object _gate = new();

    private Usage? _lastUsage;
    private JsonObject? _lastRawUsage;

    internal void Reset()
    {
        lock (_gate)
        {
            _textBuffer.Clear();
            _thinkingBuffer.Clear();
            _blocks.Clear();
            _lastUsage = null;
            _lastRawUsage = null;
        }
    }

    internal void AppendText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        lock (_gate)
        {
            FlushThinkingLocked();
            _textBuffer.Append(text);
        }
    }

    internal void AppendThinking(string thinking)
    {
        if (string.IsNullOrEmpty(thinking))
        {
            return;
        }

        lock (_gate)
        {
            FlushTextLocked();
            _thinkingBuffer.Append(thinking);
        }
    }

    internal void AddBlock(ContentBlock block)
    {
        lock (_gate)
        {
            FlushThinkingLocked();
            FlushTextLocked();
            _blocks.Add(block);
        }
    }

    internal void RecordUsage(Usage? usage, JsonObject? rawUsage)
    {
        lock (_gate)
        {
            if (usage is not null)
            {
                _lastUsage = usage;
            }

            if (rawUsage is not null)
            {
                _lastRawUsage = (JsonObject)rawUsage.DeepClone();
            }
        }
    }

    internal (AssistantMessage? Assistant, string? FullText, Usage? Usage, JsonObject? RawUsage) BuildFinalAssistant(
        string sessionId,
        string model,
        string? stopReason)
    {
        lock (_gate)
        {
            FlushThinkingLocked();
            FlushTextLocked();

            var usage = _lastUsage;
            var rawUsage = _lastRawUsage;

            if (_blocks.Count == 0)
            {
                return (null, null, usage, rawUsage);
            }

            var content = new List<ContentBlock>(_blocks);
            var fullText = string.Concat(content.OfType<TextBlock>().Select(b => b.Text));

            var assistant = new AssistantMessage
            {
                SessionId = sessionId,
                Model = model,
                Content = content,
                StopReason = stopReason,
                Usage = usage,
            };

            return (assistant, fullText.Length > 0 ? fullText : null, usage, rawUsage);
        }
    }

    private void FlushTextLocked()
    {
        if (_textBuffer.Length == 0)
        {
            return;
        }

        _blocks.Add(new TextBlock { Text = _textBuffer.ToString() });
        _textBuffer.Clear();
    }

    private void FlushThinkingLocked()
    {
        if (_thinkingBuffer.Length == 0)
        {
            return;
        }

        _blocks.Add(new ThinkingBlock { Thinking = _thinkingBuffer.ToString() });
        _thinkingBuffer.Clear();
    }
}

/// <summary>将 ACP 原始 JSON 更新对象转换为 SDK 统一模型。</summary>
internal static class AcpUpdateTranslator
{
    internal static ContentBlock ParseContentBlock(JsonObject? obj)
    {
        if (obj is null)
        {
            return new TextBlock { Text = "" };
        }

        var type = GetString(obj, "type") ?? "";
        return type switch
        {
            "text" => new TextBlock { Text = GetString(obj, "text") ?? "" },
            "image" => new ImageBlock
            {
                Data = GetString(obj, "data") ?? "",
                MimeType = GetString(obj, "mimeType") ?? "",
                Uri = GetString(obj, "uri"),
            },
            "audio" => new AudioBlock
            {
                Data = GetString(obj, "data") ?? "",
                MimeType = GetString(obj, "mimeType") ?? "",
            },
            "resource_link" => new ResourceLinkBlock
            {
                Name = GetString(obj, "name") ?? "",
                Uri = GetString(obj, "uri") ?? "",
                Title = GetString(obj, "title"),
                Description = GetString(obj, "description"),
                MimeType = GetString(obj, "mimeType"),
                Size = GetLong(obj, "size"),
            },
            _ => new RawContentBlock
            {
                BlockTypeName = type,
                Data = (JsonObject)obj.DeepClone(),
            },
        };
    }

    internal static ToolCallMessage ParseToolCall(string sessionId, JsonObject update, bool isUpdate)
    {
        var locations = new List<ToolLocation>();
        if (update["locations"] is JsonArray locArray)
        {
            foreach (var item in locArray.OfType<JsonObject>())
            {
                var path = GetString(item, "path");
                if (!string.IsNullOrEmpty(path))
                {
                    locations.Add(new ToolLocation(path, GetInt(item, "line")));
                }
            }
        }

        var diffs = new List<ToolDiff>();
        var blocks = new List<ContentBlock>();
        var terminals = new List<string>();

        if (update["content"] is JsonArray contentArray)
        {
            foreach (var item in contentArray.OfType<JsonObject>())
            {
                var itemType = GetString(item, "type");
                if (string.Equals(itemType, "diff", StringComparison.Ordinal) || item.ContainsKey("newText"))
                {
                    diffs.Add(new ToolDiff(
                        GetString(item, "path") ?? "",
                        GetString(item, "oldText"),
                        GetString(item, "newText") ?? ""));
                }
                else if (string.Equals(itemType, "terminal", StringComparison.Ordinal) || item.ContainsKey("terminalId"))
                {
                    var tid = GetString(item, "terminalId");
                    if (!string.IsNullOrEmpty(tid))
                    {
                        terminals.Add(tid);
                    }
                }
                else if (item["content"] is JsonObject innerBlock)
                {
                    blocks.Add(ParseContentBlock(innerBlock));
                }
                else
                {
                    blocks.Add(ParseContentBlock(item));
                }
            }
        }

        return new ToolCallMessage
        {
            SessionId = sessionId,
            ToolCallId = GetString(update, "toolCallId") ?? "",
            IsUpdate = isUpdate,
            Title = GetString(update, "title"),
            Kind = GetString(update, "kind"),
            Status = GetString(update, "status"),
            RawInput = update["rawInput"]?.DeepClone(),
            RawOutput = update["rawOutput"]?.DeepClone(),
            Locations = locations,
            Diffs = diffs,
            Content = blocks,
            TerminalIds = terminals,
        };
    }

    internal static PlanMessage ParsePlan(string sessionId, JsonObject update)
    {
        var entries = new List<PlanEntry>();
        if (update["entries"] is JsonArray arr)
        {
            foreach (var item in arr.OfType<JsonObject>())
            {
                entries.Add(new PlanEntry
                {
                    Content = GetString(item, "content") ?? "",
                    Priority = GetString(item, "priority") ?? "",
                    Status = GetString(item, "status") ?? "",
                });
            }
        }

        return new PlanMessage
        {
            SessionId = sessionId,
            Entries = entries,
        };
    }

    internal static List<SlashCommand> ParseAvailableCommands(JsonObject update)
    {
        var commands = new List<SlashCommand>();
        if (update["availableCommands"] is JsonArray arr)
        {
            foreach (var item in arr.OfType<JsonObject>())
            {
                var hint = item["input"] is JsonObject inputObj ? GetString(inputObj, "hint") : null;
                commands.Add(new SlashCommand
                {
                    Name = GetString(item, "name") ?? "",
                    Description = GetString(item, "description") ?? "",
                    InputHint = hint,
                });
            }
        }

        return commands;
    }

    internal static Usage? ParseUsage(JsonObject? obj)
    {
        if (obj is null)
        {
            return null;
        }

        var input = GetInt(obj, "inputTokens") ?? GetInt(obj, "input_tokens") ?? GetInt(obj, "promptTokenCount") ?? 0;
        var output = GetInt(obj, "outputTokens") ?? GetInt(obj, "output_tokens") ?? GetInt(obj, "candidatesTokenCount") ?? 0;
        var cached = GetInt(obj, "cachedInputTokens") ?? GetInt(obj, "cached_read_tokens") ?? GetInt(obj, "cachedContentTokenCount") ?? 0;
        var thoughts = GetInt(obj, "thoughtTokens") ?? GetInt(obj, "thoughtsTokenCount") ?? 0;
        var total = GetInt(obj, "totalTokens") ?? GetInt(obj, "total_tokens") ?? GetInt(obj, "totalTokenCount") ?? (input + output);

        if (input == 0 && output == 0 && cached == 0 && thoughts == 0 && total == 0)
        {
            return null;
        }

        return new Usage
        {
            InputTokens = input,
            OutputTokens = output,
            CachedInputTokens = cached,
            ThoughtTokens = thoughts,
            TotalTokens = total,
        };
    }

    internal static string? GetString(JsonObject obj, string property) =>
        obj.TryGetPropertyValue(property, out var node)
        && node is JsonValue value
        && value.TryGetValue<string>(out var text)
            ? text
            : null;

    internal static int? GetInt(JsonObject obj, string property)
    {
        if (!obj.TryGetPropertyValue(property, out var node) || node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<int>(out var i))
        {
            return i;
        }

        if (value.TryGetValue<long>(out var l))
        {
            return (int)l;
        }

        return null;
    }

    internal static long? GetLong(JsonObject obj, string property)
    {
        if (!obj.TryGetPropertyValue(property, out var node) || node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<long>(out var l))
        {
            return l;
        }

        if (value.TryGetValue<int>(out var i))
        {
            return i;
        }

        return null;
    }
}
