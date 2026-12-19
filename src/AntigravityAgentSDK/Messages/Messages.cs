using System.Text.Json.Nodes;

namespace AntigravityAgentSDK;

/// <summary>SDK 统一消息类型常量。</summary>
public static class MessageTypes
{
    public const string StreamEvent = "stream_event";
    public const string Assistant = "assistant";
    public const string User = "user";
    public const string ToolCall = "tool_call";
    public const string Plan = "plan";
    public const string System = "system";
    public const string Result = "result";
    public const string Raw = "raw";
}

/// <summary>回合停止原因常量（对齐 ACP <c>stopReason</c>）。</summary>
public static class StopReasons
{
    public const string EndTurn = "end_turn";
    public const string MaxTokens = "max_tokens";
    public const string MaxTurnRequests = "max_turn_requests";
    public const string Refusal = "refusal";
    public const string Cancelled = "cancelled";
}

/// <summary>Token 用量统计。</summary>
public sealed class Usage
{
    public int InputTokens { get; init; }

    public int OutputTokens { get; init; }

    public int CachedInputTokens { get; init; }

    public int ThoughtTokens { get; init; }

    public int TotalTokens { get; init; }
}

/// <summary>Antigravity Agent 输出的统一消息基类。</summary>
public abstract class AgentMessage
{
    public abstract string Type { get; }

    public string SessionId { get; init; } = "";
}

/// <summary>流式增量事件（文本片段、思考片段、状态变更等）。</summary>
public sealed class StreamEvent : AgentMessage
{
    public override string Type => MessageTypes.StreamEvent;

    /// <summary>事件细分类型，如 <c>text_delta</c>、<c>thinking_delta</c>、<c>user_text_delta</c>。</summary>
    public string EventKind { get; init; } = "";

    /// <summary>文本增量内容（若适用）。</summary>
    public string? Text { get; init; }

    /// <summary>对应的内容块（文本、图片、资源等）。</summary>
    public ContentBlock? Content { get; init; }

    /// <summary>原始事件载荷，便于需要完整细节的调用方检查。</summary>
    public JsonObject Event { get; init; } = new();
}

/// <summary>回合中聚合完成的助手消息。</summary>
public sealed class AssistantMessage : AgentMessage
{
    public override string Type => MessageTypes.Assistant;

    public List<ContentBlock> Content { get; init; } = new();

    public string Model { get; init; } = "";

    public string? StopReason { get; init; }

    public string? Error { get; init; }

    public Usage? Usage { get; init; }

    public bool HasError() => !string.IsNullOrEmpty(Error);
}

/// <summary>用户消息（常见于 <c>session/load</c> 回放历史会话）。</summary>
public sealed class UserMessage : AgentMessage
{
    public override string Type => MessageTypes.User;

    public List<ContentBlock> Content { get; init; } = new();
}

/// <summary>实时工具调用或工具状态更新事件（映射自 ACP <c>tool_call</c> / <c>tool_call_update</c>）。</summary>
public sealed class ToolCallMessage : AgentMessage
{
    public override string Type => MessageTypes.ToolCall;

    public string ToolCallId { get; init; } = "";

    /// <summary>为 <c>true</c> 表示对已有工具调用的增量更新，为 <c>false</c> 表示新发起的工具调用。</summary>
    public bool IsUpdate { get; init; }

    public string? Title { get; init; }

    public string? Kind { get; init; }

    /// <summary>常见取值：<c>pending</c>、<c>in_progress</c>、<c>completed</c>、<c>failed</c>。</summary>
    public string? Status { get; init; }

    public JsonNode? RawInput { get; init; }

    public JsonNode? RawOutput { get; init; }

    public List<ToolLocation> Locations { get; init; } = new();

    public List<ToolDiff> Diffs { get; init; } = new();

    public List<ContentBlock> Content { get; init; } = new();

    public List<string> TerminalIds { get; init; } = new();
}

/// <summary>执行计划中的单条任务项。</summary>
public sealed record PlanEntry
{
    public string Content { get; init; } = "";

    public string Priority { get; init; } = "";

    public string Status { get; init; } = "";
}

/// <summary>Agent 发布的执行计划更新（映射自 ACP <c>plan</c>）。</summary>
public sealed class PlanMessage : AgentMessage
{
    public override string Type => MessageTypes.Plan;

    public List<PlanEntry> Entries { get; init; } = new();
}

/// <summary>系统控制与元信息消息（初始化、模式变更、可用斜杠命令变更等）。</summary>
public sealed class SystemMessage : AgentMessage
{
    public override string Type => MessageTypes.System;

    public string Subtype { get; init; } = "";

    public JsonObject Data { get; init; } = new();
}

/// <summary>单轮对话的最终结果标记，作为 <see cref="IMessageIterator"/> 的回合边界。</summary>
public sealed class ResultMessage : AgentMessage
{
    public override string Type => MessageTypes.Result;

    public string Subtype { get; init; } = "success";

    public string StopReason { get; init; } = StopReasons.EndTurn;

    public bool IsError { get; init; }

    public int DurationMs { get; init; }

    public int NumTurns { get; init; } = 1;

    public string? Result { get; init; }

    public List<string>? Errors { get; init; }

    public Usage? Usage { get; init; }

    public JsonObject? RawUsage { get; init; }

    public JsonObject? RawMeta { get; init; }

    public bool HasUsage() => Usage is not null;
}

/// <summary>向前兼容：上游推送但 SDK 尚未建模的消息。</summary>
public sealed class RawMessage : AgentMessage
{
    public override string Type => MessageTypes.Raw;

    public string MessageType { get; init; } = "";

    public JsonObject Data { get; init; } = new();
}

/// <summary>发送给 Agent 的单条提示片段（支持纯文本、图片、音频、资源链接）。</summary>
public sealed class PromptContent
{
    public string Type { get; init; } = ContentBlockTypes.Text;

    public string? Text { get; init; }

    public string? Data { get; init; }

    public string? MimeType { get; init; }

    public string? Uri { get; init; }

    public string? Name { get; init; }

    public string? Description { get; init; }

    public static PromptContent FromText(string text) => new()
    {
        Type = ContentBlockTypes.Text,
        Text = text,
    };

    public static PromptContent FromImageBase64(string base64Data, string mimeType, string? uri = null) => new()
    {
        Type = ContentBlockTypes.Image,
        Data = base64Data,
        MimeType = mimeType,
        Uri = uri,
    };

    public static PromptContent FromAudioBase64(string base64Data, string mimeType) => new()
    {
        Type = ContentBlockTypes.Audio,
        Data = base64Data,
        MimeType = mimeType,
    };

    public static PromptContent FromResourceLink(string name, string uri, string? mimeType = null, string? description = null) => new()
    {
        Type = ContentBlockTypes.ResourceLink,
        Name = name,
        Uri = uri,
        MimeType = mimeType,
        Description = description,
    };

    internal JsonObject ToAcpJson()
    {
        return Type switch
        {
            ContentBlockTypes.Text => new JsonObject
            {
                ["type"] = "text",
                ["text"] = Text ?? "",
            },
            ContentBlockTypes.Image => BuildImageJson(),
            ContentBlockTypes.Audio => new JsonObject
            {
                ["type"] = "audio",
                ["data"] = Data ?? "",
                ["mimeType"] = MimeType ?? "audio/wav",
            },
            ContentBlockTypes.ResourceLink => BuildResourceLinkJson(),
            _ => new JsonObject
            {
                ["type"] = Type,
                ["text"] = Text,
            },
        };
    }

    private JsonObject BuildImageJson()
    {
        var obj = new JsonObject
        {
            ["type"] = "image",
            ["data"] = Data ?? "",
            ["mimeType"] = MimeType ?? "image/png",
        };
        if (!string.IsNullOrEmpty(Uri))
        {
            obj["uri"] = Uri;
        }

        return obj;
    }

    private JsonObject BuildResourceLinkJson()
    {
        var obj = new JsonObject
        {
            ["type"] = "resource_link",
            ["name"] = Name ?? "",
            ["uri"] = Uri ?? "",
        };
        if (!string.IsNullOrEmpty(MimeType))
        {
            obj["mimeType"] = MimeType;
        }

        if (!string.IsNullOrEmpty(Description))
        {
            obj["description"] = Description;
        }

        return obj;
    }
}

/// <summary>发送给 Agent 的完整一轮用户输入。</summary>
public sealed class PromptInput
{
    /// <summary>可选：指定目标会话 ID；为空时使用当前活跃会话。</summary>
    public string? SessionId { get; init; }

    /// <summary>多模态内容片段列表。</summary>
    public List<PromptContent> Parts { get; init; } = new();

    /// <summary>可选：透传到 ACP 请求 <c>_meta</c> 的扩展字段。</summary>
    public JsonObject? Meta { get; init; }

    public static PromptInput FromText(string prompt, string? sessionId = null) => new()
    {
        SessionId = sessionId,
        Parts = new List<PromptContent> { PromptContent.FromText(prompt) },
    };
}

/// <summary>按到达顺序枚举单个回合内来自 Agent 的消息。</summary>
public interface IMessageIterator
{
    /// <summary>返回下一条消息；当前回合或流结束时返回 <c>null</c>。</summary>
    Task<AgentMessage?> NextAsync(CancellationToken cancellationToken = default);

    /// <summary>关闭或释放迭代器。</summary>
    Task CloseAsync(CancellationToken cancellationToken = default);
}
