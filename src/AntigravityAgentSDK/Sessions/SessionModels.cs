using System.Text.Json.Nodes;

namespace AntigravityAgentSDK;

/// <summary>可选模型信息。</summary>
public sealed record ModelInfo
{
    public string ModelId { get; init; } = "";

    public string Name { get; init; } = "";

    public string? Description { get; init; }
}

/// <summary>可选执行/权限模式信息。</summary>
public sealed record ModeInfo
{
    public string ModeId { get; init; } = "";

    public string Name { get; init; } = "";

    public string? Description { get; init; }
}

/// <summary>Agent 公布的斜杠命令。</summary>
public sealed record SlashCommand
{
    public string Name { get; init; } = "";

    public string Description { get; init; } = "";

    public string? InputHint { get; init; }
}

/// <summary>会话建立或加载后返回的元信息快照。</summary>
public sealed class SessionSnapshot
{
    public string SessionId { get; init; } = "";

    public string? CurrentModelId { get; init; }

    public IReadOnlyList<ModelInfo> AvailableModels { get; init; } = Array.Empty<ModelInfo>();

    public string? CurrentModeId { get; init; }

    public IReadOnlyList<ModeInfo> AvailableModes { get; init; } = Array.Empty<ModeInfo>();

    public JsonObject? RawMeta { get; init; }
}

/// <summary>查询历史会话列表时的过滤参数。</summary>
public sealed class SessionListOptions
{
    /// <summary>可选：仅返回指定工作目录下的会话。</summary>
    public string? Directory { get; init; }

    /// <summary>可选：分页游标。</summary>
    public string? Cursor { get; init; }

    /// <summary>可选：最多返回的条数（在客户端侧截断）。</summary>
    public int? Limit { get; init; }
}

/// <summary>单个历史会话摘要信息。</summary>
public sealed class AntigravitySessionInfo
{
    public string SessionId { get; init; } = "";

    public string? WorkingDirectory { get; init; }

    public string? Title { get; init; }

    public DateTimeOffset? UpdatedAt { get; init; }

    public JsonObject? RawMeta { get; init; }
}
