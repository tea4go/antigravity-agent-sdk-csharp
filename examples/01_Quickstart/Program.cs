using AntigravityAgentSDK;

var prompt = args.Length > 0 ? string.Join(' ', args) : "用三句话介绍一下当前工作目录。";

var options = new AntigravityAgentOptions
{
    Cwd = Directory.GetCurrentDirectory(),
    IncludePartialMessages = true,
    AutoApprovePermissions = false,
};

var iterator = await AntigravityAgentQuery.QueryAsync(prompt, options);
try
{
    await foreach (var message in iterator.AsAsyncEnumerable())
    {
        switch (message)
        {
            case StreamEvent { EventKind: "thinking_delta", Text: { Length: > 0 } thought }:
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.Write(thought);
                Console.ResetColor();
                break;

            case StreamEvent { EventKind: "text_delta", Text: { Length: > 0 } delta }:
                Console.Write(delta);
                break;

            case ToolCallMessage tool when !tool.IsUpdate:
                Console.WriteLine($"\n[Tool] {tool.Title} ({tool.Kind})");
                break;

            case ResultMessage result:
                Console.WriteLine($"\n\n--- Done: stopReason={result.StopReason}, duration={result.DurationMs}ms ---");
                if (result.IsError && result.Errors is { Count: > 0 })
                {
                    Console.Error.WriteLine("Errors: " + string.Join("; ", result.Errors));
                }

                break;
        }
    }
}
finally
{
    await iterator.CloseAsync();
}
