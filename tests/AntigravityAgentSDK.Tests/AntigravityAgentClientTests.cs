using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace AntigravityAgentSDK.Tests;

public sealed class AntigravityAgentClientTests
{
    [Fact]
    public async Task QueryBeforeConnect_ShouldThrowNotConnected()
    {
        await using var client = new AntigravityAgentClient(new StubTransport());

        var act = async () => await client.QueryAsync("hello");
        var ex = await act.Should().ThrowAsync<ConnectionException>();
        ex.Which.IsNotConnected.Should().BeTrue();
        client.Err.IsNotConnected().Should().BeTrue();
    }

    [Fact]
    public async Task MultiTurn_WithCustomTransport_ShouldIsolateTurnsByResultMessage()
    {
        var transport = new StubTransport();
        await using var client = new AntigravityAgentClient(transport);

        await client.ConnectAsync();
        client.IsConnected.Should().BeTrue();
        client.SessionId.Should().Be("stub-session");

        // 第一轮
        await client.QueryAsync("first");
        var turn1 = new List<AgentMessage>();
        await foreach (var msg in client.ReceiveResponse().AsAsyncEnumerable())
        {
            turn1.Add(msg);
        }

        turn1.Should().HaveCount(2);
        turn1[0].Should().BeOfType<AssistantMessage>();
        ((ResultMessage)turn1[1]).Result.Should().Be("Echo: first");

        // 第二轮
        await client.QueryAsync("second");
        var turn2 = new List<AgentMessage>();
        await foreach (var msg in client.ReceiveResponse().AsAsyncEnumerable())
        {
            turn2.Add(msg);
        }

        turn2.Should().HaveCount(2);
        ((ResultMessage)turn2[1]).Result.Should().Be("Echo: second");

        await client.DisconnectAsync();
        client.IsConnected.Should().BeFalse();
        transport.Closed.Should().BeTrue();
    }

    [Fact]
    public async Task LocalHarnessTransportKind_ShouldThrowNotSupportedWithGuidance()
    {
        await using var client = new AntigravityAgentClient(new AntigravityAgentOptions
        {
            TransportKind = AntigravityTransportKind.LocalHarness,
        });

        var act = async () => await client.ConnectAsync();
        await act.Should().ThrowAsync<NotSupportedException>()
            .WithMessage("*IAntigravityTransport*");
    }

    [Fact]
    public async Task OneShotQuery_ShouldAutoCloseTransportAfterTurn()
    {
        var transport = new StubTransport();
        var iterator = await AntigravityAgentQuery.QueryWithTransportAsync("ping", transport);

        var messages = new List<AgentMessage>();
        await foreach (var msg in iterator.AsAsyncEnumerable())
        {
            messages.Add(msg);
        }

        messages.OfType<ResultMessage>().Single().Result.Should().Be("Echo: ping");
        transport.Closed.Should().BeTrue();
    }

    [Fact]
    public void Options_ValidateAndClone_ShouldGuardInvalidValuesAndIsolateCollections()
    {
        var original = new AntigravityAgentOptions
        {
            ExtraEnv = new Dictionary<string, string> { ["A"] = "1" },
        };

        var copy = original.Clone();
        original.ExtraEnv["A"] = "modified";
        copy.ExtraEnv["A"].Should().Be("1");

        var invalid = new AntigravityAgentOptions { MaxBufferSize = 0 };
        var act = () => invalid.Validate();
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    private sealed class StubTransport : IAntigravityTransport
    {
        private readonly Channel<AgentMessage> _messages = Channel.CreateUnbounded<AgentMessage>();
        private readonly Channel<Exception> _errors = Channel.CreateUnbounded<Exception>();

        public bool Closed { get; private set; }

        public string TransportType => "stub";

        public string SessionId => "stub-session";

        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async Task SendPromptAsync(PromptInput input, CancellationToken cancellationToken = default)
        {
            var text = input.Parts.FirstOrDefault()?.Text ?? "";
            var reply = $"Echo: {text}";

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
            Closed = true;
            _messages.Writer.TryComplete();
            _errors.Writer.TryComplete();
            return Task.CompletedTask;
        }
    }
}
