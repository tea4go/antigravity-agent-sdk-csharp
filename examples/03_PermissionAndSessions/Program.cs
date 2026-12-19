using AntigravityAgentSDK;

var options = new AntigravityAgentOptions
{
    Cwd = Directory.GetCurrentDirectory(),
    CanUseTool = (toolName, input, context, _) =>
    {
        Console.WriteLine($"\n权限请求: {context.Title} ({toolName})");
        for (var i = 0; i < context.Options.Count; i++)
        {
            var opt = context.Options[i];
            Console.WriteLine($"  {i + 1}. {opt.Name} ({opt.Kind})");
        }

        Console.Write("请选择编号（留空取消）: ");
        var raw = Console.ReadLine()?.Trim();
        if (int.TryParse(raw, out var idx) && idx >= 1 && idx <= context.Options.Count)
        {
            return Task.FromResult<PermissionResult?>(new PermissionResultAllow
            {
                OptionId = context.Options[idx - 1].OptionId,
            });
        }

        return Task.FromResult<PermissionResult?>(new PermissionResultDeny { Cancel = true });
    },
};

await using var client = new AntigravityAgentClient(options);
await client.ConnectAsync();

// 列举当前工作目录的历史会话
var sessions = await client.ListSessionsAsync(new SessionListOptions
{
    Directory = Directory.GetCurrentDirectory(),
    Limit = 10,
});

Console.WriteLine($"发现 {sessions.Count} 条历史会话：");
foreach (var s in sessions)
{
    Console.WriteLine($"  - {s.SessionId} | {s.Title ?? "(无标题)"} | {s.UpdatedAt}");
}

if (sessions.Count > 0)
{
    Console.WriteLine($"\n加载最近一条会话: {sessions[0].SessionId}");
    var snapshot = await client.LoadSessionAsync(sessions[0].SessionId);
    Console.WriteLine($"当前模型: {snapshot.CurrentModelId ?? "(默认)"}，当前模式: {snapshot.CurrentModeId ?? "(默认)"}");
}
