using System.Text.Json.Nodes;

namespace AntigravityAgentSDK;

/// <summary>
/// SDK 中所有异常的基类。<see cref="ErrorType"/> 提供稳定的错误分类标识，
/// 调用方据此分支而无需强绑定具体异常子类。
/// </summary>
public class AntigravityAgentException : Exception
{
    public AntigravityAgentException(string message)
        : base(message)
    {
    }

    public AntigravityAgentException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }

    /// <summary>错误分类标识。</summary>
    public virtual string ErrorType => "base_error";
}

/// <summary>建立、维持或关闭与 Antigravity Agent 传输连接时发生的错误。</summary>
public sealed class ConnectionException : AntigravityAgentException
{
    public ConnectionException(string message, Exception? cause = null)
        : base(message, cause)
    {
    }

    private ConnectionException(string message, bool isNotConnected)
        : base(message) => IsNotConnected = isNotConnected;

    /// <summary>当调用发生在 Connect 之前或 Disconnect 之后时为 <c>true</c>。</summary>
    public bool IsNotConnected { get; }

    public override string ErrorType => "connection_error";

    internal static ConnectionException NotConnected() =>
        new("Not connected to Antigravity agent. Call ConnectAsync first.", true);
}

/// <summary>无法定位 Antigravity CLI (<c>agy</c>) 可执行文件。</summary>
public sealed class CliNotFoundException : AntigravityAgentException
{
    public CliNotFoundException(string path, string message)
        : base(string.IsNullOrEmpty(path) ? message : $"{message}: {path}")
    {
        Path = path;
    }

    public override string ErrorType => "cli_not_found_error";

    /// <summary>探测过的路径；未指定路径时为空字符串。</summary>
    public string Path { get; }
}

/// <summary>CLI 子进程异常退出。</summary>
public sealed class ProcessException : AntigravityAgentException
{
    public ProcessException(string message, int exitCode, string stderr)
        : base(message)
    {
        ExitCode = exitCode;
        Stderr = stderr;
    }

    public override string ErrorType => "process_error";

    /// <summary>子进程退出码。</summary>
    public int ExitCode { get; }

    /// <summary>子进程捕获的标准错误输出尾部。</summary>
    public string Stderr { get; }

    public override string Message
    {
        get
        {
            var message = base.Message;
            if (ExitCode != 0)
            {
                message = $"{message} (exit code: {ExitCode})";
            }

            if (Stderr.Length > 0)
            {
                message = $"{message}\nStderr:\n{Stderr}";
            }

            return message;
        }
    }
}

/// <summary>ACP / JSON-RPC 协议层返回的错误响应。</summary>
public class ProtocolException : AntigravityAgentException
{
    public ProtocolException(string message, int code, JsonNode? errorData = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
        ErrorData = errorData;
    }

    public override string ErrorType => "protocol_error";

    /// <summary>JSON-RPC 错误码。</summary>
    public int Code { get; }

    /// <summary>服务端附带的错误详情数据。</summary>
    public JsonNode? ErrorData { get; }
}

/// <summary>Agent 返回需要身份认证（ACP 错误码 -32000）。</summary>
public sealed class AuthenticationRequiredException : ProtocolException
{
    public AuthenticationRequiredException(string message, JsonNode? errorData = null)
        : base(message, Acp.AcpErrorCodes.AuthenticationRequired, errorData)
    {
    }

    public override string ErrorType => "authentication_required";
}

/// <summary>指定的会话不存在或无法加载（ACP 错误码 -32002）。</summary>
public sealed class SessionNotFoundException : ProtocolException
{
    public SessionNotFoundException(string message, string? sessionId = null, JsonNode? errorData = null)
        : base(message, Acp.AcpErrorCodes.SessionNotFound, errorData)
    {
        SessionId = sessionId;
    }

    public override string ErrorType => "session_not_found";

    /// <summary>请求的会话 ID（若有）。</summary>
    public string? SessionId { get; }
}

/// <summary>收到无法解析为合法 JSON 的报文行。</summary>
public sealed class JsonDecodeException : AntigravityAgentException
{
    private const int MaxLineDisplayLength = 120;

    public JsonDecodeException(string line, Exception? cause = null)
        : base(BuildMessage(line), cause)
    {
        Line = line;
    }

    public override string ErrorType => "json_decode_error";

    /// <summary>完整的原始报文行。</summary>
    public string Line { get; }

    private static string BuildMessage(string line)
    {
        var display = line.Length > MaxLineDisplayLength ? line[..MaxLineDisplayLength] + "..." : line;
        return $"Failed to decode JSON line from agent: {display}";
    }
}

/// <summary>SDK 异常类型判断扩展，支持沿 <see cref="Exception.InnerException"/> 链检索。</summary>
public static class SdkErrors
{
    public static bool IsConnectionError(this Exception? error) => AsConnectionError(error) is not null;

    public static ConnectionException? AsConnectionError(this Exception? error) => Find<ConnectionException>(error);

    public static bool IsNotConnected(this Exception? error) => AsConnectionError(error) is { IsNotConnected: true };

    public static bool IsCliNotFoundError(this Exception? error) => Find<CliNotFoundException>(error) is not null;

    public static CliNotFoundException? AsCliNotFoundError(this Exception? error) => Find<CliNotFoundException>(error);

    public static bool IsProcessError(this Exception? error) => Find<ProcessException>(error) is not null;

    public static ProcessException? AsProcessError(this Exception? error) => Find<ProcessException>(error);

    public static bool IsAuthenticationRequired(this Exception? error) =>
        Find<AuthenticationRequiredException>(error) is not null;

    public static bool IsSessionNotFound(this Exception? error) =>
        Find<SessionNotFoundException>(error) is not null;

    public static ProtocolException? AsProtocolError(this Exception? error) => Find<ProtocolException>(error);

    private static T? Find<T>(Exception? error)
        where T : Exception
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is T match)
            {
                return match;
            }
        }

        return null;
    }
}
