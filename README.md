# ACP Agent SDK for .NET (`AcpAgentSDK`)

面向 .NET 8+ 的通用 ACP（Agent Client Protocol）Agent SDK，可用于驱动任何兼容 ACP v1 的命令行智能体（如 Google Antigravity `agy acp`、DeepSeek Harness `dsh --profile acp` 等）。

- **协议策略**：默认基于标准 **ACP（Agent Client Protocol）v1**（JSON-RPC 2.0 over stdio），支持通过 `CliPath` + `CliArgs` 切换不同 ACP 引擎；同时抽象 `IAcpTransport`，便于扩展自定义传输层、远程代理或单元测试桩。
- **API 风格**：与 `ClaudeAgentSDK`（`IClaudeAgentClient`）对齐，提供 `ConnectAsync` / `QueryAsync` / `ReceiveResponse` / `InterruptAsync` / `SetModelAsync` / `SetPermissionModeAsync` / `CanUseTool` 回调与 `ResultMessage` 回合边界，便于 `ClaudeCodeDesktop` 等桌面端统一多 Agent 抽象接入。
- **零第三方运行时依赖**：核心库仅依赖 .NET 8 BCL（`System.Text.Json`、`System.Threading.Channels`、`System.Diagnostics.Process`）。

## 目录结构

```text
AcpAgentSDK.sln
├── src/AcpAgentSDK/
│   ├── Acp/             # 健壮的异步 JSON-RPC 2.0 端点与向前兼容的 ACP v1 Schema
│   ├── Client/          # IAcpAgentClient & AcpAgentClient
│   ├── Errors/          # 统一异常体系（Connection / CliNotFound / Process / Auth / SessionNotFound）
│   ├── Messages/        # 统一流式与回合消息模型（StreamEvent / AssistantMessage / ToolCallMessage / PlanMessage / ResultMessage）
│   ├── Options/         # AcpAgentOptions / Permissions / McpServerConfig
│   ├── Query/           # AcpAgentQuery 一次性查询封装
│   ├── Sessions/        # SessionSnapshot / AcpSessionInfo / SlashCommand
│   └── Transport/       # IAcpTransport / AcpStreamTransport / AcpSubprocessTransport
├── tests/AcpAgentSDK.Tests/
└── examples/
    ├── 01_Quickstart/
    ├── 02_ClientStreaming/
    ├── 03_PermissionAndSessions/
    └── 04_CustomTransport/
```

## 前置要求

1. .NET 8.0 SDK（或更高版本）
2. 本机已安装任一支持 ACP v1 的 CLI 引擎，例如：
   - Antigravity CLI：`agy acp`（默认探测，未指定 `CliPath` 时自动回退探测 `agy`）
   - DeepSeek Harness：`dsh --profile acp`（设置 `CliPath = "dsh"`，`CliArgs = ["--profile", "acp"]`）

## 快速开始

### 1. 一次性查询

```csharp
using AcpAgentSDK;

var iterator = await AcpAgentQuery.QueryAsync("总结当前目录结构", new AcpAgentOptions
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
using AcpAgentSDK;

await using var client = new AcpAgentClient(new AcpAgentOptions
{
    CliPath = "dsh",
    CliArgs = ["--profile", "acp"],
    Cwd = Directory.GetCurrentDirectory(),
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
await client.SetModelAsync("your-model-id");
await client.SetPermissionModeAsync(PermissionModes.AcceptEdits);
```

### 3. 自定义传输层（预留 `localharness` / 测试桩扩展点）

实现 `IAcpTransport` 并传入 `new AcpAgentClient(customTransport, options)` 即可替换底层协议，无需改动上层调用代码。详见 `examples/04_CustomTransport/`。

## 构建与测试

```bash
dotnet build AcpAgentSDK.sln
dotnet test AcpAgentSDK.sln
```
