namespace AcpAgentSDK.Acp;

/// <summary>ACP 协议中由客户端调用的 Agent 侧方法名。</summary>
public static class AcpAgentMethods
{
    public const string Initialize = "initialize";
    public const string Authenticate = "authenticate";
    public const string SessionNew = "session/new";
    public const string SessionLoad = "session/load";
    public const string SessionList = "session/list";
    public const string SessionFork = "session/fork";
    public const string SessionResume = "session/resume";
    public const string SessionClose = "session/close";
    public const string SessionPrompt = "session/prompt";
    public const string SessionCancel = "session/cancel";
    public const string SessionSetMode = "session/set_mode";
    public const string SessionSetModel = "session/set_model";
    public const string SessionSetConfigOption = "session/set_config_option";
}

/// <summary>ACP 协议中由 Agent 回调的客户端侧方法与通知名。</summary>
public static class AcpClientMethods
{
    public const string SessionUpdate = "session/update";
    public const string SessionRequestPermission = "session/request_permission";
    public const string FsReadTextFile = "fs/read_text_file";
    public const string FsWriteTextFile = "fs/write_text_file";
    public const string TerminalCreate = "terminal/create";
    public const string TerminalOutput = "terminal/output";
    public const string TerminalWaitForExit = "terminal/wait_for_exit";
    public const string TerminalKill = "terminal/kill";
    public const string TerminalRelease = "terminal/release";
}

/// <summary>JSON-RPC 2.0 及 ACP 标准错误码。</summary>
public static class AcpErrorCodes
{
    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;

    /// <summary>ACP：需要用户完成身份认证。</summary>
    public const int AuthenticationRequired = -32000;

    /// <summary>ACP：请求的会话不存在或不可访问。</summary>
    public const int SessionNotFound = -32002;
}
