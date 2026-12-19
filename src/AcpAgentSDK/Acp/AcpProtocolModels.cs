using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AcpAgentSDK.Acp;

internal static class AcpJson
{
    internal static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    internal static JsonNode? SerializeToNode<T>(T value) =>
        JsonSerializer.SerializeToNode(value, SerializerOptions);

    internal static T? Deserialize<T>(JsonNode? node) =>
        node is null ? default : node.Deserialize<T>(SerializerOptions);
}

public sealed record AcpImplementation
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("version")]
    public required string Version { get; init; }

    [JsonPropertyName("title")]
    public string? Title { get; init; }
}

public sealed record AcpFileSystemCapability
{
    [JsonPropertyName("readTextFile")]
    public bool ReadTextFile { get; init; }

    [JsonPropertyName("writeTextFile")]
    public bool WriteTextFile { get; init; }
}

public sealed record AcpClientCapabilities
{
    [JsonPropertyName("fs")]
    public AcpFileSystemCapability? Fs { get; init; }

    [JsonPropertyName("terminal")]
    public bool? Terminal { get; init; }

    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; init; }
}

public sealed record AcpPromptCapabilities
{
    [JsonPropertyName("audio")]
    public bool Audio { get; init; }

    [JsonPropertyName("image")]
    public bool Image { get; init; }

    [JsonPropertyName("embeddedContext")]
    public bool EmbeddedContext { get; init; }
}

public sealed record AcpMcpCapabilities
{
    [JsonPropertyName("http")]
    public bool Http { get; init; }

    [JsonPropertyName("sse")]
    public bool Sse { get; init; }
}

public sealed record AcpSessionCapabilities
{
    [JsonPropertyName("list")]
    public JsonObject? List { get; init; }

    [JsonPropertyName("fork")]
    public JsonObject? Fork { get; init; }

    [JsonPropertyName("resume")]
    public JsonObject? Resume { get; init; }

    [JsonPropertyName("close")]
    public JsonObject? Close { get; init; }
}

public sealed record AcpAgentCapabilities
{
    [JsonPropertyName("loadSession")]
    public bool LoadSession { get; init; }

    [JsonPropertyName("promptCapabilities")]
    public AcpPromptCapabilities? PromptCapabilities { get; init; }

    [JsonPropertyName("mcpCapabilities")]
    public AcpMcpCapabilities? McpCapabilities { get; init; }

    [JsonPropertyName("sessionCapabilities")]
    public AcpSessionCapabilities? SessionCapabilities { get; init; }

    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; init; }
}

public sealed record AcpAuthMethod
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = "";

    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; init; }
}

public sealed record AcpInitializeRequest
{
    [JsonPropertyName("protocolVersion")]
    public ushort ProtocolVersion { get; init; } = SdkInfo.DefaultAcpProtocolVersion;

    [JsonPropertyName("clientCapabilities")]
    public AcpClientCapabilities? ClientCapabilities { get; init; }

    [JsonPropertyName("clientInfo")]
    public AcpImplementation? ClientInfo { get; init; }

    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; init; }
}

public sealed record AcpInitializeResponse
{
    [JsonPropertyName("protocolVersion")]
    public ushort ProtocolVersion { get; init; }

    [JsonPropertyName("agentCapabilities")]
    public AcpAgentCapabilities? AgentCapabilities { get; init; }

    [JsonPropertyName("agentInfo")]
    public AcpImplementation? AgentInfo { get; init; }

    [JsonPropertyName("authMethods")]
    public AcpAuthMethod[] AuthMethods { get; init; } = [];

    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; init; }
}

public sealed record AcpAuthenticateRequest
{
    [JsonPropertyName("methodId")]
    public required string MethodId { get; init; }

    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; init; }
}

public sealed record AcpAuthenticateResponse
{
    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; init; }
}

public sealed record AcpEnvVariable
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("value")]
    public required string Value { get; init; }
}

public sealed record AcpHttpHeader
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("value")]
    public required string Value { get; init; }
}

public sealed record AcpModelInfo
{
    [JsonPropertyName("modelId")]
    public string ModelId { get; init; } = "";

    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    [JsonPropertyName("description")]
    public string? Description { get; init; }
}

public sealed record AcpSessionModelState
{
    [JsonPropertyName("currentModelId")]
    public string CurrentModelId { get; init; } = "";

    [JsonPropertyName("availableModels")]
    public AcpModelInfo[] AvailableModels { get; init; } = [];
}

public sealed record AcpSessionMode
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = "";

    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    [JsonPropertyName("description")]
    public string? Description { get; init; }
}

public sealed record AcpSessionModeState
{
    [JsonPropertyName("currentModeId")]
    public string CurrentModeId { get; init; } = "";

    [JsonPropertyName("availableModes")]
    public AcpSessionMode[] AvailableModes { get; init; } = [];
}

public sealed record AcpNewSessionRequest
{
    [JsonPropertyName("cwd")]
    public required string Cwd { get; init; }

    [JsonPropertyName("mcpServers")]
    public required JsonArray McpServers { get; init; }

    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; init; }
}

public sealed record AcpNewSessionResponse
{
    [JsonPropertyName("sessionId")]
    public string SessionId { get; init; } = "";

    [JsonPropertyName("models")]
    public AcpSessionModelState? Models { get; init; }

    [JsonPropertyName("modes")]
    public AcpSessionModeState? Modes { get; init; }

    [JsonPropertyName("configOptions")]
    public JsonArray? ConfigOptions { get; init; }

    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; init; }
}

public sealed record AcpLoadSessionRequest
{
    [JsonPropertyName("sessionId")]
    public required string SessionId { get; init; }

    [JsonPropertyName("cwd")]
    public required string Cwd { get; init; }

    [JsonPropertyName("mcpServers")]
    public required JsonArray McpServers { get; init; }

    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; init; }
}

public sealed record AcpLoadSessionResponse
{
    [JsonPropertyName("models")]
    public AcpSessionModelState? Models { get; init; }

    [JsonPropertyName("modes")]
    public AcpSessionModeState? Modes { get; init; }

    [JsonPropertyName("configOptions")]
    public JsonArray? ConfigOptions { get; init; }

    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; init; }
}

public sealed record AcpListSessionsRequest
{
    [JsonPropertyName("cwd")]
    public string? Cwd { get; init; }

    [JsonPropertyName("cursor")]
    public string? Cursor { get; init; }

    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; init; }
}

public sealed record AcpSessionSummary
{
    [JsonPropertyName("sessionId")]
    public string SessionId { get; init; } = "";

    [JsonPropertyName("cwd")]
    public string? Cwd { get; init; }

    [JsonPropertyName("title")]
    public string? Title { get; init; }

    [JsonPropertyName("updatedAt")]
    public string? UpdatedAt { get; init; }

    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; init; }
}

public sealed record AcpListSessionsResponse
{
    [JsonPropertyName("sessions")]
    public AcpSessionSummary[] Sessions { get; init; } = [];

    [JsonPropertyName("nextCursor")]
    public string? NextCursor { get; init; }

    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; init; }
}

public sealed record AcpPromptRequest
{
    [JsonPropertyName("sessionId")]
    public required string SessionId { get; init; }

    [JsonPropertyName("prompt")]
    public required JsonArray Prompt { get; init; }

    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; init; }
}

public sealed record AcpPromptResponse
{
    /// <summary>停止原因，如 <c>end_turn</c>、<c>max_tokens</c>、<c>refusal</c>、<c>cancelled</c>。</summary>
    [JsonPropertyName("stopReason")]
    public string StopReason { get; init; } = "end_turn";

    [JsonPropertyName("usage")]
    public JsonObject? Usage { get; init; }

    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; init; }
}

public sealed record AcpCancelNotification
{
    [JsonPropertyName("sessionId")]
    public required string SessionId { get; init; }

    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; init; }
}

public sealed record AcpSetSessionModeRequest
{
    [JsonPropertyName("sessionId")]
    public required string SessionId { get; init; }

    [JsonPropertyName("modeId")]
    public required string ModeId { get; init; }

    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; init; }
}

public sealed record AcpSetSessionModelRequest
{
    [JsonPropertyName("sessionId")]
    public required string SessionId { get; init; }

    [JsonPropertyName("modelId")]
    public required string ModelId { get; init; }

    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; init; }
}

public sealed record AcpSetConfigOptionRequest
{
    [JsonPropertyName("sessionId")]
    public required string SessionId { get; init; }

    [JsonPropertyName("configId")]
    public required string ConfigId { get; init; }

    [JsonPropertyName("value")]
    public required string Value { get; init; }

    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; init; }
}

public sealed record AcpCloseSessionRequest
{
    [JsonPropertyName("sessionId")]
    public required string SessionId { get; init; }

    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; init; }
}

public sealed record AcpPermissionOption
{
    [JsonPropertyName("optionId")]
    public string OptionId { get; init; } = "";

    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    /// <summary>常见取值：<c>allow_once</c>、<c>allow_always</c>、<c>reject_once</c>、<c>reject_always</c>。</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; init; } = "";
}

public sealed record AcpRequestPermissionRequest
{
    [JsonPropertyName("sessionId")]
    public string SessionId { get; init; } = "";

    [JsonPropertyName("toolCall")]
    public JsonObject? ToolCall { get; init; }

    [JsonPropertyName("options")]
    public AcpPermissionOption[] Options { get; init; } = [];

    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; init; }
}

public sealed record AcpPermissionOutcome
{
    [JsonPropertyName("outcome")]
    public required string Outcome { get; init; }

    [JsonPropertyName("optionId")]
    public string? OptionId { get; init; }

    public static AcpPermissionOutcome Selected(string optionId) => new()
    {
        Outcome = "selected",
        OptionId = optionId,
    };

    public static AcpPermissionOutcome Cancelled() => new()
    {
        Outcome = "cancelled",
    };
}

public sealed record AcpRequestPermissionResponse
{
    [JsonPropertyName("outcome")]
    public required AcpPermissionOutcome Outcome { get; init; }

    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; init; }
}

public sealed record AcpReadTextFileRequest
{
    [JsonPropertyName("sessionId")]
    public string SessionId { get; init; } = "";

    [JsonPropertyName("path")]
    public string Path { get; init; } = "";

    [JsonPropertyName("line")]
    public int? Line { get; init; }

    [JsonPropertyName("limit")]
    public int? Limit { get; init; }
}

public sealed record AcpReadTextFileResponse
{
    [JsonPropertyName("content")]
    public required string Content { get; init; }
}

public sealed record AcpWriteTextFileRequest
{
    [JsonPropertyName("sessionId")]
    public string SessionId { get; init; } = "";

    [JsonPropertyName("path")]
    public string Path { get; init; } = "";

    [JsonPropertyName("content")]
    public string Content { get; init; } = "";
}

public sealed record AcpWriteTextFileResponse;

public sealed record AcpCreateTerminalRequest
{
    [JsonPropertyName("sessionId")]
    public string SessionId { get; init; } = "";

    [JsonPropertyName("command")]
    public string Command { get; init; } = "";

    [JsonPropertyName("args")]
    public string[]? Args { get; init; }

    [JsonPropertyName("cwd")]
    public string? Cwd { get; init; }

    [JsonPropertyName("env")]
    public AcpEnvVariable[]? Env { get; init; }

    [JsonPropertyName("outputByteLimit")]
    public ulong? OutputByteLimit { get; init; }
}

public sealed record AcpCreateTerminalResponse
{
    [JsonPropertyName("terminalId")]
    public required string TerminalId { get; init; }
}

public sealed record AcpTerminalOutputRequest
{
    [JsonPropertyName("sessionId")]
    public string SessionId { get; init; } = "";

    [JsonPropertyName("terminalId")]
    public string TerminalId { get; init; } = "";
}

public sealed record AcpTerminalExitStatus
{
    [JsonPropertyName("exitCode")]
    public int? ExitCode { get; init; }

    [JsonPropertyName("signal")]
    public string? Signal { get; init; }
}

/// <summary>修复了参考实现中误用 Request 作为响应类型的缺陷。</summary>
public sealed record AcpTerminalOutputResponse
{
    [JsonPropertyName("output")]
    public required string Output { get; init; }

    [JsonPropertyName("truncated")]
    public bool Truncated { get; init; }

    [JsonPropertyName("exitStatus")]
    public AcpTerminalExitStatus? ExitStatus { get; init; }
}

public sealed record AcpWaitForTerminalExitRequest
{
    [JsonPropertyName("sessionId")]
    public string SessionId { get; init; } = "";

    [JsonPropertyName("terminalId")]
    public string TerminalId { get; init; } = "";
}

public sealed record AcpWaitForTerminalExitResponse
{
    [JsonPropertyName("exitCode")]
    public int? ExitCode { get; init; }

    [JsonPropertyName("signal")]
    public string? Signal { get; init; }
}

public sealed record AcpKillTerminalCommandRequest
{
    [JsonPropertyName("sessionId")]
    public string SessionId { get; init; } = "";

    [JsonPropertyName("terminalId")]
    public string TerminalId { get; init; } = "";
}

public sealed record AcpKillTerminalCommandResponse;

public sealed record AcpReleaseTerminalRequest
{
    [JsonPropertyName("sessionId")]
    public string SessionId { get; init; } = "";

    [JsonPropertyName("terminalId")]
    public string TerminalId { get; init; } = "";
}

public sealed record AcpReleaseTerminalResponse;

/// <summary>ACP 客户端文件系统回调接口（按需注入后自动在 initialize 中声明能力）。</summary>
public interface IAcpFileSystemHandler
{
    Task<AcpReadTextFileResponse> ReadTextFileAsync(
        AcpReadTextFileRequest request,
        CancellationToken cancellationToken = default);

    Task<AcpWriteTextFileResponse> WriteTextFileAsync(
        AcpWriteTextFileRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>ACP 客户端终端托管回调接口（按需注入后自动在 initialize 中声明能力）。</summary>
public interface IAcpTerminalHandler
{
    Task<AcpCreateTerminalResponse> CreateTerminalAsync(
        AcpCreateTerminalRequest request,
        CancellationToken cancellationToken = default);

    Task<AcpTerminalOutputResponse> GetTerminalOutputAsync(
        AcpTerminalOutputRequest request,
        CancellationToken cancellationToken = default);

    Task<AcpWaitForTerminalExitResponse> WaitForTerminalExitAsync(
        AcpWaitForTerminalExitRequest request,
        CancellationToken cancellationToken = default);

    Task<AcpKillTerminalCommandResponse> KillTerminalAsync(
        AcpKillTerminalCommandRequest request,
        CancellationToken cancellationToken = default);

    Task<AcpReleaseTerminalResponse> ReleaseTerminalAsync(
        AcpReleaseTerminalRequest request,
        CancellationToken cancellationToken = default);
}
