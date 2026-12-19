using System.Text.Json.Nodes;
using System.Threading.Channels;
using AntigravityAgentSDK;

// 演示如何通过自定义 IAntigravityTransport 扩展新协议（例如后续接入 localharness 或远程代理）。
var transport = new DemoEchoTransport();
await using var client = new AntigravityAgentClient(transport);

await client.ConnectAsync();
Console.WriteLine($"Connected via transport '{transport.TransportType}', SessionId = {client.SessionId}");

await client.QueryAsync("Hello custom transport!");
await foreach (var message in client.ReceiveResponse().AsAsyncEnumerable())
{
    switch (message)
    {
        case StreamEvent { EventKind: "text_delta", Text: { Length: > 0 } delta }:
            Console.Write(delta);
            break;
        case ResultMessage result:
            Console.WriteLine($"\nResult: {result.Result} (stopReason={result.StopReason})");
            break;
    }
}

sealed class DemoEchoTransport : IAntigravityTransport
{
    private readonly Channel<AgentMessage> _messages = Channel.CreateUnbounded<AgentMessage>();
    private readonly Channel<Exception> _errors = Channel.CreateUnbounded<Exception>();

    public string TransportType => "demo-custom";

    public string SessionId => "demo-session-1";

    public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public async Task SendPromptAsync(PromptInput input, CancellationToken cancellationToken = default)
    {
        var promptText = input.Parts.FirstOrDefault()?.Text ?? "";
        var reply = $"[Echo from custom transport] {promptText}";

        await _messages.Writer.WriteAsync(
            new StreamEvent { SessionId = SessionId, EventKind = "text_delta", Text = reply },
            cancellationToken);

        await _messages.Writer.WriteAsync(
            new AssistantMessage
            {
                SessionId = SessionId,
                Content = new List<ContentBlock> { new TextBlock { Text = reply } },
            },
            cancellationToken);

        await _messages.Writer.WriteAsync(
            new ResultMessage
            {
                SessionId = SessionId,
                StopReason = StopReasons.EndTurn,
                Result = reply,
            },
            cancellationToken);
    }

    public (ChannelReader<AgentMessage> Messages, ChannelReader<Exception> Errors) ReceiveMessages() =>
        (_messages.Reader, _errors.Reader);

    public Task InterruptAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task SetModelAsync(string? model, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task SetPermissionModeAsync(string mode, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<IReadOnlyList<AntigravitySessionInfo>> ListSessionsAsync(
        SessionListOptions? options = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AntigravitySessionInfo>>(Array.Empty<AntigravitySessionInfo>());

    public Task<SessionSnapshot> LoadSessionAsync(string sessionId, CancellationToken cancellationToken = default) =>
        Task.FromResult(new SessionSnapshot { SessionId = sessionId });

    public Task<SessionSnapshot> NewSessionAsync(string? cwd = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new SessionSnapshot { SessionId = SessionId });

    public Task AuthenticateAsync(string methodId, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<IReadOnlyList<SlashCommand>> GetSlashCommandsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SlashCommand>>(Array.Empty<SlashCommand>());

    public Task<JsonObject> GetServerInfoAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new JsonObject { ["transport_type"] = TransportType });

    public Task CloseAsync()
    {
        _messages.Writer.TryComplete();
        _errors.Writer.TryComplete();
        return Task.CompletedTask;
    }
}
