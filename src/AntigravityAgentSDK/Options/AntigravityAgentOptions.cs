using AntigravityAgentSDK.Acp;

namespace AntigravityAgentSDK;

/// <summary>底层传输协议类型。</summary>
public enum AntigravityTransportKind
{
    /// <summary>通过 <c>agy acp</c> 子进程走标准 ACP JSON-RPC over stdio（默认推荐）。</summary>
    Acp = 0,

    /// <summary>预留：后续可扩展支持官方 Python SDK 同款 <c>localharness</c> WebSocket/Protobuf 协议。</summary>
    LocalHarness = 1,
}

/// <summary>配置 Antigravity Agent SDK 的连接与会话行为。</summary>
public sealed class AntigravityAgentOptions
{
    /// <summary>使用的默认传输协议类型；默认 <see cref="AntigravityTransportKind.Acp"/>。</summary>
    public AntigravityTransportKind TransportKind { get; init; } = AntigravityTransportKind.Acp;

    /// <summary>工作目录；为空时默认使用当前进程的工作目录。</summary>
    public string? Cwd { get; init; }

    /// <summary>会话初始模型 ID（连接建立后自动调用 <c>session/set_model</c> 应用）。</summary>
    public string? Model { get; init; }

    /// <summary>会话初始权限/执行模式（连接建立后自动调用 <c>session/set_mode</c> 应用），参见 <see cref="PermissionModes"/>。</summary>
    public string? PermissionMode { get; init; }

    /// <summary>要恢复的历史会话 ID；非空时连接阶段调用 <c>session/load</c> 而非 <c>session/new</c>。</summary>
    public string? Resume { get; init; }

    /// <summary>是否发射流式增量 <see cref="StreamEvent"/>；默认 <c>true</c>。</summary>
    public bool IncludePartialMessages { get; init; } = true;

    /// <summary>MCP 服务器配置列表（在 <c>session/new</c> 与 <c>session/load</c> 时下发）。</summary>
    public List<McpServerConfig> McpServers { get; init; } = new();

    /// <summary>当 Agent 请求工具执行权限时触发的回调；未设置时默认选择首个允许选项（或拒绝，视安全策略）。</summary>
    public CanUseToolCallback? CanUseTool { get; init; }

    /// <summary>
    /// 当未配置 <see cref="CanUseTool"/> 时的默认权限策略：
    /// <c>false</c>（默认）拒绝/取消未处理的权限请求；<c>true</c> 自动放行。
    /// </summary>
    public bool AutoApprovePermissions { get; init; }

    /// <summary>可选：客户端文件系统回调处理器。仅在非空时向 Agent 声明 <c>fs</c> 能力。</summary>
    public IAcpFileSystemHandler? FileSystemHandler { get; init; }

    /// <summary>可选：客户端终端托管回调处理器。仅在非空时向 Agent 声明 <c>terminal</c> 能力。</summary>
    public IAcpTerminalHandler? TerminalHandler { get; init; }

    /// <summary>ACP <c>initialize</c> 协议版本号；默认 1。</summary>
    public ushort ProtocolVersion { get; init; } = SdkInfo.DefaultAcpProtocolVersion;

    /// <summary>ACP <c>initialize</c> 上报的客户端名称。</summary>
    public string ClientName { get; init; } = SdkInfo.Name;

    /// <summary>ACP <c>initialize</c> 上报的客户端版本。</summary>
    public string ClientVersion { get; init; } = SdkInfo.Version;

    /// <summary>可选：若连接/建会话返回认证错误，自动使用该 <c>methodId</c> 调用一次 <c>authenticate</c>。</summary>
    public string? AutoAuthenticateMethodId { get; init; }

    /// <summary>CLI 可执行文件路径覆盖；为空时自动探测本机 <c>agy</c>。</summary>
    public string? CliPath { get; init; }

    /// <summary>启动 CLI 的子命令参数；默认 <c>["acp"]</c>。</summary>
    public List<string>? CliArgs { get; init; }

    /// <summary>附加到 CLI 命令行的额外参数（键为参数名，值为可选参数值）。</summary>
    public Dictionary<string, string?> ExtraArgs { get; init; } = new();

    /// <summary>注入子进程的额外环境变量（如 <c>GEMINI_API_KEY</c>、<c>GOOGLE_GEMINI_BASE_URL</c>）。</summary>
    public Dictionary<string, string> ExtraEnv { get; init; } = new();

    /// <summary>启动子进程前从继承环境中删除的环境变量名。</summary>
    public List<string> EnvToRemove { get; init; } = new();

    /// <summary>单行 JSON 报文的字符数上限；默认 16 MB。</summary>
    public int MaxBufferSize { get; init; } = 16 * 1024 * 1024;

    /// <summary>控制类 RPC 请求（initialize / session/new / set_model 等）的超时时间；默认 60 秒。</summary>
    public TimeSpan ControlRequestTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>子进程调试输出写入目标。</summary>
    public TextWriter? DebugWriter { get; init; }

    /// <summary>逐行接收子进程 stderr；优先级高于 <see cref="DebugWriter"/>。</summary>
    public Action<string>? StderrCallback { get; init; }

    /// <summary>子进程启动前回调完整命令行参数（首项为可执行文件路径），便于日志记录。</summary>
    public Action<IReadOnlyList<string>>? CommandLineCallback { get; init; }

    /// <summary>校验配置合法性。</summary>
    public void Validate()
    {
        if (MaxBufferSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxBufferSize), "MaxBufferSize must be positive.");
        }

        if (ControlRequestTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ControlRequestTimeout), "ControlRequestTimeout must be positive.");
        }

        if (string.IsNullOrWhiteSpace(ClientName))
        {
            throw new ArgumentException("ClientName cannot be empty.", nameof(ClientName));
        }

        foreach (var server in McpServers)
        {
            if (string.IsNullOrWhiteSpace(server.Name))
            {
                throw new ArgumentException("Every MCP server config must have a non-empty Name.", nameof(McpServers));
            }
        }
    }

    /// <summary>浅拷贝并复制可变集合，避免调用方在连接后修改影响运行态。</summary>
    public AntigravityAgentOptions Clone() => new()
    {
        TransportKind = TransportKind,
        Cwd = Cwd,
        Model = Model,
        PermissionMode = PermissionMode,
        Resume = Resume,
        IncludePartialMessages = IncludePartialMessages,
        McpServers = new List<McpServerConfig>(McpServers),
        CanUseTool = CanUseTool,
        AutoApprovePermissions = AutoApprovePermissions,
        FileSystemHandler = FileSystemHandler,
        TerminalHandler = TerminalHandler,
        ProtocolVersion = ProtocolVersion,
        ClientName = ClientName,
        ClientVersion = ClientVersion,
        AutoAuthenticateMethodId = AutoAuthenticateMethodId,
        CliPath = CliPath,
        CliArgs = CliArgs is null ? null : new List<string>(CliArgs),
        ExtraArgs = new Dictionary<string, string?>(ExtraArgs, StringComparer.Ordinal),
        ExtraEnv = new Dictionary<string, string>(ExtraEnv, StringComparer.Ordinal),
        EnvToRemove = new List<string>(EnvToRemove),
        MaxBufferSize = MaxBufferSize,
        ControlRequestTimeout = ControlRequestTimeout,
        DebugWriter = DebugWriter,
        StderrCallback = StderrCallback,
        CommandLineCallback = CommandLineCallback,
    };
}
