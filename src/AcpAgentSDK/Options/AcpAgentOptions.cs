using AcpAgentSDK.Acp;

namespace AcpAgentSDK;

/// <summary>底层传输协议类型。</summary>
public enum AcpTransportKind
{
    /// <summary>通过 <c>agy acp</c> 子进程走标准 ACP JSON-RPC over stdio（默认推荐）。</summary>
    Acp = 0,

    /// <summary>预留：后续可扩展支持官方 Python SDK 同款 <c>localharness</c> WebSocket/Protobuf 协议。</summary>
    LocalHarness = 1,
}

/// <summary>配置 ACP Agent SDK 的连接与会话行为。</summary>
public sealed class AcpAgentOptions
{
    /// <summary>使用的默认传输协议类型；默认 <see cref="AcpTransportKind.Acp"/>。</summary>
    public AcpTransportKind TransportKind { get; init; } = AcpTransportKind.Acp;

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

    /// <summary>
    /// 可选：启用内置 Gemini↔OpenAI 本地转发代理（仅监听 127.0.0.1）。
    /// 非空且包含 BaseUrl 与 ApiKey 时生效；通过隔离 <c>--gemini-dir</c> 让 <c>agy acp</c> 经本地代理调用 OpenAI Chat Completions 兼容上游。
    /// </summary>
    public OpenAiProxyOptions? OpenAiProxy { get; init; }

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

        OpenAiProxy?.Validate();
    }

    /// <summary>浅拷贝并复制可变集合，避免调用方在连接后修改影响运行态。</summary>
    public AcpAgentOptions Clone() => new()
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
        OpenAiProxy = OpenAiProxy?.Clone(),
    };
}

/// <summary>内置 Gemini↔OpenAI 本地转发代理配置（用于通过 <c>agy acp</c> 接入 OpenAI Chat Completions 兼容第三方模型）。</summary>
public sealed class OpenAiProxyOptions
{
    /// <summary>OpenAI Chat Completions 兼容上游根地址（例如 <c>https://gz.nbotu.com</c>）。</summary>
    public string BaseUrl { get; init; } = "";

    /// <summary>上游 API Key（注入 <c>Authorization: Bearer</c> 请求头）。</summary>
    public string ApiKey { get; init; } = "";

    /// <summary>上游目标模型 ID（如 <c>deepseek-v4-flash</c>）；为空时沿用请求路径中的模型名。</summary>
    public string? Model { get; init; }

    /// <summary>可选：生图目标模型 ID（如 <c>gpt-image-1</c>、<c>dall-e-3</c>）；为空时遇到生图请求直接快速返回不支持错误。</summary>
    public string? ImageModel { get; init; }

    /// <summary>可选：独立生图上游根地址；为空时复用 <see cref="BaseUrl"/>。</summary>
    public string? ImageBaseUrl { get; init; }

    /// <summary>可选：独立生图上游 API Key；为空时复用 <see cref="ApiKey"/>。</summary>
    public string? ImageApiKey { get; init; }

    /// <summary>
    /// 可选：注入给 ACP 子进程的 HTTP/HTTPS 代理地址（用于 <c>agy</c> 访问 Google 域名）；
    /// 未填时自动回退到环境变量或系统代理。本地转发代理请求 OpenAI 上游时始终直连（不走该代理）。
    /// </summary>
    public string? ChildHttpProxy { get; init; }

    /// <summary>
    /// 可选：隔离的 <c>--gemini-dir</c> 根目录；为空时默认使用持久目录 <c>~/.gemini</c>
    /// （配合 <see cref="AppDataDirName"/> 落盘在 <c>~/.gemini/antigravity-cli-proxy</c>，不改动 <c>antigravity-cli</c> 登录态，且保留历史会话）。
    /// </summary>
    public string? IsolatedGeminiDir { get; init; }

    /// <summary>传递给 <c>--app-data-dir</c> 的相对目录名（<c>agy</c> 要求不得为绝对路径）；默认 <c>antigravity-cli-proxy</c>。</summary>
    public string AppDataDirName { get; init; } = "antigravity-cli-proxy";

    /// <summary>本地代理请求上游 OpenAI 接口的超时时间；默认 10 分钟。</summary>
    public TimeSpan UpstreamTimeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>是否已满足启用条件（BaseUrl 与 ApiKey 均非空）。</summary>
    public bool IsEnabled => !string.IsNullOrWhiteSpace(BaseUrl) && !string.IsNullOrWhiteSpace(ApiKey);

    public void Validate()
    {
        var hasBaseUrl = !string.IsNullOrWhiteSpace(BaseUrl);
        var hasApiKey = !string.IsNullOrWhiteSpace(ApiKey);
        if (!hasBaseUrl && !hasApiKey)
        {
            return;
        }

        if (!hasBaseUrl)
        {
            throw new ArgumentException("OpenAiProxy.BaseUrl cannot be empty when ApiKey is set.", nameof(BaseUrl));
        }

        if (!hasApiKey)
        {
            throw new ArgumentException("OpenAiProxy.ApiKey cannot be empty when BaseUrl is set.", nameof(ApiKey));
        }

        if (!Uri.TryCreate(BaseUrl.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException($"OpenAiProxy.BaseUrl must be an absolute HTTP/HTTPS URI: '{BaseUrl}'.", nameof(BaseUrl));
        }

        if (!string.IsNullOrWhiteSpace(ImageBaseUrl)
            && (!Uri.TryCreate(ImageBaseUrl.Trim(), UriKind.Absolute, out var imageUri)
                || (imageUri.Scheme != Uri.UriSchemeHttp && imageUri.Scheme != Uri.UriSchemeHttps)))
        {
            throw new ArgumentException($"OpenAiProxy.ImageBaseUrl must be an absolute HTTP/HTTPS URI: '{ImageBaseUrl}'.", nameof(ImageBaseUrl));
        }

        if (string.IsNullOrWhiteSpace(AppDataDirName)
            || Path.IsPathRooted(AppDataDirName)
            || AppDataDirName.Contains('/')
            || AppDataDirName.Contains('\\')
            || AppDataDirName.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"OpenAiProxy.AppDataDirName must be a single relative directory name: '{AppDataDirName}'.",
                nameof(AppDataDirName));
        }

        if (UpstreamTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(UpstreamTimeout), "OpenAiProxy.UpstreamTimeout must be positive.");
        }
    }

    public OpenAiProxyOptions Clone() => new()
    {
        BaseUrl = BaseUrl,
        ApiKey = ApiKey,
        Model = Model,
        ImageModel = ImageModel,
        ImageBaseUrl = ImageBaseUrl,
        ImageApiKey = ImageApiKey,
        ChildHttpProxy = ChildHttpProxy,
        IsolatedGeminiDir = IsolatedGeminiDir,
        AppDataDirName = AppDataDirName,
        UpstreamTimeout = UpstreamTimeout,
    };
}
