# Antigravity Agent SDK for .NET (`AntigravityAgentSDK`)

面向 .NET 8+ 的 Google Antigravity Agent SDK。

- **协议策略**：默认基于 Antigravity CLI 官方 **ACP（Agent Client Protocol）v1**（`agy acp`，JSON-RPC 2.0 over stdio），同时抽象 `IAntigravityTransport`，预留后续无缝扩展官方 Python SDK 同款 `localharness`（WebSocket + Protobuf）或远程代理传输层的能力。
- **API 风格**：与 `ClaudeAgentSDK`（`IClaudeAgentClient`）对齐，提供 `ConnectAsync` / `QueryAsync` / `ReceiveResponse` / `InterruptAsync` / `SetModelAsync` / `SetPermissionModeAsync` / `CanUseTool` 回调与 `ResultMessage` 回合边界，便于 `ClaudeCodeDesktop` 等桌面端统一多 Agent 抽象接入。
- **零第三方运行时依赖**：核心库仅依赖 .NET 8 BCL（`System.Text.Json`、`System.Threading.Channels`、`System.Diagnostics.Process`）。

## 目录结构

```text
AntigravityAgentSDK.sln
├── src/AntigravityAgentSDK/
│   ├── Acp/             # 健壮的异步 JSON-RPC 2.0 端点与向前兼容的 ACP v1 Schema
│   ├── Client/          # IAntigravityAgentClient & AntigravityAgentClient
│   ├── Errors/          # 统一异常体系（Connection / CliNotFound / Process / Auth / SessionNotFound）
│   ├── Messages/        # 统一流式与回合消息模型（StreamEvent / AssistantMessage / ToolCallMessage / PlanMessage / ResultMessage）
│   ├── Options/         # AntigravityAgentOptions / Permissions / McpServerConfig
│   ├── Query/           # AntigravityAgentQuery 一次性查询封装
│   ├── Sessions/        # SessionSnapshot / AntigravitySessionInfo / SlashCommand
│   └── Transport/       # IAntigravityTransport / AcpStreamTransport / AcpSubprocessTransport
├── tests/AntigravityAgentSDK.Tests/
└── examples/
    ├── 01_Quickstart/
    ├── 02_ClientStreaming/
    ├── 03_PermissionAndSessions/
    └── 04_CustomTransport/
```

## 前置要求

1. .NET 8.0 SDK（或更高版本）
2. 本机已安装 Antigravity CLI（`agy`）并完成登录（或配置 `GEMINI_API_KEY`）：
   - Windows (PowerShell): `irm https://antigravity.google/cli/install.ps1 | iex`
   - macOS / Linux: `curl -fsSL https://antigravity.google/cli/install.sh | bash`

## 快速开始

### 1. 一次性查询

```csharp
using AntigravityAgentSDK;

var iterator = await AntigravityAgentQuery.QueryAsync("总结当前目录结构", new AntigravityAgentOptions
{
    Cwd = Directory.GetCurrentDirectory(),
    IncludePartialMessages = true,
});

await foreach (var message in iterator.AsAsyncEnumerable())
{
    if (message is StreamEvent { EventKind: "text_delta", Text: { Length: > 0 } text })
    {
        Console.Write(text);
    }
    else if (message is ResultMessage result)
    {
        Console.WriteLine($"\nDone: {result.StopReason}");
    }
}
```

### 2. 多轮长连接客户端（对齐 `IClaudeAgentClient`）

```csharp
using AntigravityAgentSDK;

await using var client = new AntigravityAgentClient(new AntigravityAgentOptions
{
    Cwd = Directory.GetCurrentDirectory(),
    Model = "gemini-4-neon",
    PermissionMode = PermissionModes.Default,
    CanUseTool = (toolName, input, context, ct) =>
        Task.FromResult<PermissionResult?>(new PermissionResultAllow()),
});

await client.ConnectAsync();

await client.QueryAsync("帮我检查单元测试");
var iterator = client.ReceiveResponse();
while (await iterator.NextAsync() is { } msg)
{
    // 分发 StreamEvent / ToolCallMessage / PlanMessage / AssistantMessage / ResultMessage
    if (msg is ResultMessage)
    {
        break;
    }
}

// 运行时动态切换模型与权限模式
await client.SetModelAsync("gemini-4-hydrogen");
await client.SetPermissionModeAsync(PermissionModes.AcceptEdits);
```

### 3. 自定义传输层（预留 `localharness` / 测试桩扩展点）

实现 `IAntigravityTransport` 并传入 `new AntigravityAgentClient(customTransport, options)` 即可替换底层协议，无需改动上层调用代码。详见 `examples/04_CustomTransport/`。

## 构建与测试

```bash
dotnet build AntigravityAgentSDK.sln
dotnet test AntigravityAgentSDK.sln
```
