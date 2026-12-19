using System.Text.Json.Nodes;

namespace AntigravityAgentSDK;

/// <summary>内容块类型常量。</summary>
public static class ContentBlockTypes
{
    public const string Text = "text";
    public const string Thinking = "thinking";
    public const string ToolUse = "tool_use";
    public const string ToolResult = "tool_result";
    public const string Image = "image";
    public const string Audio = "audio";
    public const string ResourceLink = "resource_link";
    public const string Resource = "resource";
}

/// <summary>消息中的内容块基类。</summary>
public abstract class ContentBlock
{
    public abstract string BlockType { get; }
}

/// <summary>纯文本内容块。</summary>
public sealed class TextBlock : ContentBlock
{
    public override string BlockType => ContentBlockTypes.Text;

    public string Text { get; init; } = "";
}

/// <summary>模型思考过程内容块。</summary>
public sealed class ThinkingBlock : ContentBlock
{
    public override string BlockType => ContentBlockTypes.Thinking;

    public string Thinking { get; init; } = "";
}

/// <summary>工具涉及的文件位置。</summary>
public sealed record ToolLocation(string Path, int? Line = null);

/// <summary>工具产生的文本差异。</summary>
public sealed record ToolDiff(string Path, string? OldText, string NewText);

/// <summary>工具调用发起内容块。</summary>
public sealed class ToolUseBlock : ContentBlock
{
    public override string BlockType => ContentBlockTypes.ToolUse;

    public string ToolUseId { get; init; } = "";

    public string Name { get; init; } = "";

    public string Title { get; init; } = "";

    public string Kind { get; init; } = "";

    public JsonObject Input { get; init; } = new();

    public List<ToolLocation> Locations { get; init; } = new();
}

/// <summary>工具调用结果内容块。</summary>
public sealed class ToolResultBlock : ContentBlock
{
    public override string BlockType => ContentBlockTypes.ToolResult;

    public string ToolUseId { get; init; } = "";

    public string Status { get; init; } = "";

    public JsonNode? Content { get; init; }

    public List<ToolDiff> Diffs { get; init; } = new();

    public bool IsError { get; init; }
}

/// <summary>图像内容块（Base64）。</summary>
public sealed class ImageBlock : ContentBlock
{
    public override string BlockType => ContentBlockTypes.Image;

    public string Data { get; init; } = "";

    public string MimeType { get; init; } = "";

    public string? Uri { get; init; }
}

/// <summary>音频内容块（Base64）。</summary>
public sealed class AudioBlock : ContentBlock
{
    public override string BlockType => ContentBlockTypes.Audio;

    public string Data { get; init; } = "";

    public string MimeType { get; init; } = "";
}

/// <summary>资源链接内容块。</summary>
public sealed class ResourceLinkBlock : ContentBlock
{
    public override string BlockType => ContentBlockTypes.ResourceLink;

    public string Name { get; init; } = "";

    public string Uri { get; init; } = "";

    public string? Title { get; init; }

    public string? Description { get; init; }

    public string? MimeType { get; init; }

    public long? Size { get; init; }
}

/// <summary>向前兼容：SDK 未显式建模的内容块类型。</summary>
public sealed class RawContentBlock : ContentBlock
{
    public override string BlockType => BlockTypeName;

    public string BlockTypeName { get; init; } = "";

    public JsonObject Data { get; init; } = new();
}
