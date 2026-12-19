using System.Text.Json.Nodes;

namespace AntigravityAgentSDK;

/// <summary>MCP 服务器传输类型常量。</summary>
public static class McpServerTypes
{
    public const string Stdio = "stdio";
    public const string Http = "http";
    public const string Sse = "sse";
}

/// <summary>传递给 Agent 会话的 MCP 服务器配置基类。</summary>
public abstract class McpServerConfig
{
    /// <summary>服务器唯一名称。</summary>
    public string Name { get; init; } = "";

    /// <summary>传输类型（<c>stdio</c> / <c>http</c> / <c>sse</c>）。</summary>
    public abstract string Type { get; }

    internal abstract JsonObject ToAcpJson();
}

/// <summary>通过标准输入输出启动的本地子进程 MCP 服务器。</summary>
public sealed class McpStdioServerConfig : McpServerConfig
{
    public override string Type => McpServerTypes.Stdio;

    public string Command { get; init; } = "";

    public List<string> Args { get; init; } = new();

    public Dictionary<string, string> Env { get; init; } = new();

    internal override JsonObject ToAcpJson()
    {
        var argsArray = new JsonArray();
        foreach (var arg in Args)
        {
            argsArray.Add(arg);
        }

        var envArray = new JsonArray();
        foreach (var (key, value) in Env)
        {
            envArray.Add(new JsonObject
            {
                ["name"] = key,
                ["value"] = value,
            });
        }

        return new JsonObject
        {
            ["name"] = Name,
            ["type"] = Type,
            ["command"] = Command,
            ["args"] = argsArray,
            ["env"] = envArray,
        };
    }
}

/// <summary>通过 Streamable HTTP 连接的 MCP 服务器。</summary>
public sealed class McpHttpServerConfig : McpServerConfig
{
    public override string Type => McpServerTypes.Http;

    public string Url { get; init; } = "";

    public Dictionary<string, string> Headers { get; init; } = new();

    internal override JsonObject ToAcpJson()
    {
        var headersArray = new JsonArray();
        foreach (var (key, value) in Headers)
        {
            headersArray.Add(new JsonObject
            {
                ["name"] = key,
                ["value"] = value,
            });
        }

        return new JsonObject
        {
            ["name"] = Name,
            ["type"] = Type,
            ["url"] = Url,
            ["headers"] = headersArray,
        };
    }
}

/// <summary>通过 SSE 连接的 MCP 服务器。</summary>
public sealed class McpSseServerConfig : McpServerConfig
{
    public override string Type => McpServerTypes.Sse;

    public string Url { get; init; } = "";

    public Dictionary<string, string> Headers { get; init; } = new();

    internal override JsonObject ToAcpJson()
    {
        var headersArray = new JsonArray();
        foreach (var (key, value) in Headers)
        {
            headersArray.Add(new JsonObject
            {
                ["name"] = key,
                ["value"] = value,
            });
        }

        return new JsonObject
        {
            ["name"] = Name,
            ["type"] = Type,
            ["url"] = Url,
            ["headers"] = headersArray,
        };
    }
}
