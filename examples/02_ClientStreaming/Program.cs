using AntigravityAgentSDK;

var options = new AntigravityAgentOptions
{
    Cwd = Directory.GetCurrentDirectory(),
    IncludePartialMessages = true,
    PermissionMode = PermissionModes.Default,
    StderrCallback = line => Console.Error.WriteLine($"[agy stderr] {line}"),
    CanUseTool = (toolName, input, context, _) =>
    {
        Console.WriteLine($"\n[Permission] {context.Title} ({toolName})");
        Console.Write("允许执行吗? [y/N]: ");
        var answer = Console.ReadLine()?.Trim();
        var allowed = string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase);
        return Task.FromResult<PermissionResult?>(
            allowed ? new PermissionResultAllow() : new PermissionResultDeny { Cancel = true });
    },
};

await using var client = new AntigravityAgentClient(options);
await client.ConnectAsync();

Console.WriteLine($"已连接 Antigravity CLI，SessionId = {client.SessionId}");
Console.WriteLine("输入内容开始对话；支持 /model <id>、/mode <id>、/exit。");

// 消费初始化事件
var initEvent = await client.ReceiveResponse().NextAsync();
if (initEvent is SystemMessage init)
{
    Console.WriteLine($"[Init] {init.Data.ToJsonString()}");
}

Console.CancelKeyPress += async (_, e) =>
{
    e.Cancel = true;
    try
    {
        await client.InterruptAsync();
    }
    catch
    {
        // 连接已关闭时忽略中断异常。
    }
};

while (true)
{
    Console.Write("\nYou> ");
    var line = Console.ReadLine();
    if (line is null || string.Equals(line.Trim(), "/exit", StringComparison.OrdinalIgnoreCase))
    {
        break;
    }

    if (line.StartsWith("/model ", StringComparison.OrdinalIgnoreCase))
    {
        var modelId = line["/model ".Length..].Trim();
        await client.SetModelAsync(modelId);
        Console.WriteLine($"已切换模型为: {modelId}");
        continue;
    }

    if (line.StartsWith("/mode ", StringComparison.OrdinalIgnoreCase))
    {
        var modeId = line["/mode ".Length..].Trim();
        await client.SetPermissionModeAsync(modeId);
        Console.WriteLine($"已切换模式为: {modeId}");
        continue;
    }

    await client.QueryAsync(line);

    var iterator = client.ReceiveResponse();
    while (await iterator.NextAsync() is { } msg)
    {
        switch (msg)
        {
            case StreamEvent { EventKind: "text_delta", Text: { Length: > 0 } text }:
                Console.Write(text);
                break;

            case ToolCallMessage tool:
                Console.WriteLine($"\n[Tool {(tool.IsUpdate ? "Update" : "Call")}] {tool.Title ?? tool.ToolCallId} -> {tool.Status}");
                break;

            case PlanMessage plan:
                Console.WriteLine($"\n[Plan] {plan.Entries.Count} items");
                break;

            case ResultMessage result:
                Console.WriteLine($"\n[Turn Finished: {result.StopReason}, {result.DurationMs}ms]");
                break;
        }
    }
}
