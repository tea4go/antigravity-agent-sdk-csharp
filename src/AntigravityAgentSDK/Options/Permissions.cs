using System.Text.Json.Nodes;

namespace AntigravityAgentSDK;

/// <summary>Antigravity CLI / ACP 常用权限与执行模式常量。</summary>
public static class PermissionModes
{
    /// <summary>默认交互模式：需要审批的操作会触发权限回调。</summary>
    public const string Default = "default";

    /// <summary>自动执行模式。</summary>
    public const string Auto = "auto";

    /// <summary>仅规划模式（不直接修改文件或执行命令）。</summary>
    public const string Plan = "plan";

    /// <summary>自动放行文件编辑，其它高风险操作仍询问。</summary>
    public const string AcceptEdits = "accept-edits";

    /// <summary>跳过权限确认（与 ClaudeCodeDesktop 兼容别名）。</summary>
    public const string BypassPermissions = "bypassPermissions";
}

/// <summary>ACP 权限选项分类常量。</summary>
public static class PermissionOptionKinds
{
    public const string AllowOnce = "allow_once";
    public const string AllowAlways = "allow_always";
    public const string RejectOnce = "reject_once";
    public const string RejectAlways = "reject_always";
}

/// <summary>Agent 在请求权限时提供给用户的单个可选动作。</summary>
public sealed record PermissionOptionInfo
{
    /// <summary>ACP 选项 ID，返回给 Agent 以标识用户选择。</summary>
    public string OptionId { get; init; } = "";

    /// <summary>展示给用户的选项名称。</summary>
    public string Name { get; init; } = "";

    /// <summary>选项类别，参见 <see cref="PermissionOptionKinds"/>。</summary>
    public string Kind { get; init; } = "";
}

/// <summary>传给 <see cref="CanUseToolCallback"/> 的上下文信息。</summary>
public sealed class ToolPermissionContext
{
    /// <summary>所属会话 ID。</summary>
    public string SessionId { get; init; } = "";

    /// <summary>工具调用 ID。</summary>
    public string ToolCallId { get; init; } = "";

    /// <summary>Agent 给出的操作标题描述。</summary>
    public string Title { get; init; } = "";

    /// <summary>工具分类（如 <c>read</c>、<c>edit</c>、<c>execute</c> 等）。</summary>
    public string Kind { get; init; } = "";

    /// <summary>Agent 提供的权限选项列表（可直接映射为 UI 按钮）。</summary>
    public IReadOnlyList<PermissionOptionInfo> Options { get; init; } = Array.Empty<PermissionOptionInfo>();

    /// <summary>原始 ACP <c>toolCall</c> JSON 对象，便于需要完整细节的调用方检查。</summary>
    public JsonObject? RawToolCall { get; init; }
}

/// <summary>权限回调返回的结果基类。</summary>
public abstract class PermissionResult
{
    /// <summary>行为标识：<c>allow</c> 或 <c>deny</c>。</summary>
    public abstract string Behavior { get; }
}

/// <summary>允许执行工具调用。</summary>
public sealed class PermissionResultAllow : PermissionResult
{
    public override string Behavior => "allow";

    /// <summary>
    /// 可选：显式指定要选中的 ACP <c>optionId</c>。
    /// 为 <c>null</c> 时 SDK 会根据 <see cref="AllowAlways"/> 自动匹配 <c>allow_always</c> 或 <c>allow_once</c>。
    /// </summary>
    public string? OptionId { get; init; }

    /// <summary>为 <c>true</c> 时优先选择 <c>allow_always</c> 选项，否则优先 <c>allow_once</c>。</summary>
    public bool AllowAlways { get; init; }
}

/// <summary>拒绝或取消执行工具调用。</summary>
public sealed class PermissionResultDeny : PermissionResult
{
    public override string Behavior => "deny";

    /// <summary>
    /// 可选：显式指定要选中的 ACP <c>optionId</c>。
    /// 为 <c>null</c> 时 SDK 会根据 <see cref="RejectAlways"/> 自动匹配 <c>reject_always</c> 或 <c>reject_once</c>；
    /// 若无匹配项则返回 <c>cancelled</c>。
    /// </summary>
    public string? OptionId { get; init; }

    /// <summary>为 <c>true</c> 时优先选择 <c>reject_always</c> 选项，否则优先 <c>reject_once</c>。</summary>
    public bool RejectAlways { get; init; }

    /// <summary>为 <c>true</c> 时直接向 Agent 返回 ACP <c>cancelled</c> 结果。</summary>
    public bool Cancel { get; init; }

    /// <summary>拒绝原因说明（供日志或扩展传输层使用）。</summary>
    public string? Message { get; init; }
}

/// <summary>
/// 当 Agent 请求工具执行权限时触发的回调（签名与 <c>ClaudeAgentSDK</c> 对齐）。
/// </summary>
/// <param name="toolName">工具名称或操作标题。</param>
/// <param name="input">工具调用参数（JSON 对象）。</param>
/// <param name="context">权限上下文，含 ACP 选项清单与原始工具调用信息。</param>
/// <param name="cancellationToken">取消令牌。</param>
/// <returns>返回 <c>null</c> 时按取消/拒绝处理。</returns>
public delegate Task<PermissionResult?> CanUseToolCallback(
    string toolName,
    JsonObject input,
    ToolPermissionContext context,
    CancellationToken cancellationToken);
