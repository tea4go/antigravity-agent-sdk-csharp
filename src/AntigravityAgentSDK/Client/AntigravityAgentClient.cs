using System.Text.Json.Nodes;
using System.Threading.Channels;
using AntigravityAgentSDK.Internal.Runtime;

namespace AntigravityAgentSDK;

/// <summary>
/// <see cref="IAntigravityAgentClient"/> 的默认实现。
/// 默认使用 <see cref="AcpSubprocessTransport"/> 驱动 <c>agy acp</c>，
/// 同时支持注入任意自定义 <see cref="IAntigravityTransport"/>（如后续的 <c>localharness</c> 或测试桩）。
/// </summary>
public sealed class AntigravityAgentClient : IAntigravityAgentClient
{
    private const int MessageBufferSize = 256;

    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly object _stateGate = new();
    private readonly IAntigravityTransport? _customTransport;
    private readonly AntigravityAgentOptions _options;

    private IAntigravityTransport? _transport;
    private Channel<AgentMessage>? _messages;
    private AgentStreamReader? _stream;
    private CancellationTokenSource? _mergeCts;
    private Task? _mergeTask;
    private TaskCompletionSource? _disconnected;
    private IProcessWatcher? _watcher;
    private bool _connected;
    private bool _watchActive;

    /// <summary>创建使用默认传输层（由 <see cref="AntigravityAgentOptions.TransportKind"/> 决定）的客户端。</summary>
    public AntigravityAgentClient(AntigravityAgentOptions? options = null)
    {
        _options = (options ?? new AntigravityAgentOptions()).Clone();
        _options.Validate();
    }

    /// <summary>创建使用调用方自定义 <see cref="IAntigravityTransport"/> 的客户端。</summary>
    public AntigravityAgentClient(IAntigravityTransport transport, AntigravityAgentOptions? options = null)
        : this(options)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _customTransport = transport;
    }

    public Task Done
    {
        get
        {
            lock (_stateGate)
            {
                if (!_watchActive)
                {
                    return Task.CompletedTask;
                }

                return _watcher?.Done ?? _disconnected?.Task ?? Task.CompletedTask;
            }
        }
    }

    public Exception? Err
    {
        get
        {
            lock (_stateGate)
            {
                if (!_watchActive)
                {
                    return ConnectionException.NotConnected();
                }

                return _watcher?.Err;
            }
        }
    }

    public string SessionId
    {
        get
        {
            lock (_stateGate)
            {
                return _connected && _transport is not null ? _transport.SessionId : "";
            }
        }
    }

    public bool IsConnected
    {
        get
        {
            lock (_stateGate)
            {
                return _connected && _transport is not null;
            }
        }
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (IsConnected)
            {
                return;
            }

            var transport = _customTransport ?? CreateDefaultTransport(_options);

            try
            {
                await transport.ConnectAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException and not AntigravityAgentException)
            {
                throw new ConnectionException($"Failed to connect Antigravity transport: {error.Message}", error);
            }

            var (sourceMessages, sourceErrors) = transport.ReceiveMessages();
            var merged = Channel.CreateBounded<AgentMessage>(new BoundedChannelOptions(MessageBufferSize)
            {
                SingleReader = false,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            });
            var mergedErrors = Channel.CreateBounded<Exception>(new BoundedChannelOptions(8)
            {
                SingleReader = false,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            });

            var mergeCts = new CancellationTokenSource();
            var sourceStream = new AgentStreamReader(sourceMessages, sourceErrors);
            var mergeTask = MergeAsync(sourceStream, merged.Writer, mergedErrors.Writer, mergeCts.Token);
            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            lock (_stateGate)
            {
                _transport = transport;
                _messages = merged;
                _stream = new AgentStreamReader(merged.Reader, mergedErrors.Reader);
                _mergeCts = mergeCts;
                _mergeTask = mergeTask;
                _disconnected = disconnected;
                _watcher = transport as IProcessWatcher;
                _connected = true;
                _watchActive = true;
            }
        }
        finally
        {
            _connectGate.Release();
        }
    }

    public async Task DisconnectAsync()
    {
        await _connectGate.WaitAsync().ConfigureAwait(false);
        try
        {
            IProcessWatcher? watcher;
            CancellationTokenSource? mergeCts;
            Task? mergeTask;
            IAntigravityTransport? transport;
            TaskCompletionSource? disconnected;
            bool wasConnected;

            lock (_stateGate)
            {
                watcher = _watcher;
                _watcher = null;
                _watchActive = false;
                mergeCts = _mergeCts;
                _mergeCts = null;
                mergeTask = _mergeTask;
                _mergeTask = null;
                transport = _transport;
                disconnected = _disconnected;
                wasConnected = _connected;
            }

            if (mergeCts is not null)
            {
                await mergeCts.CancelAsync().ConfigureAwait(false);
            }

            if (mergeTask is not null)
            {
                try
                {
                    await mergeTask.ConfigureAwait(false);
                }
                catch
                {
                    // 断开阶段忽略取消异常。
                }
            }

            mergeCts?.Dispose();

            if (transport is not null && wasConnected)
            {
                try
                {
                    await transport.CloseAsync().ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    lock (_stateGate)
                    {
                        _watcher = watcher;
                        _watchActive = true;
                    }

                    throw new ConnectionException($"Failed to close Antigravity transport: {error.Message}", error);
                }
            }

            lock (_stateGate)
            {
                if (wasConnected)
                {
                    disconnected?.TrySetResult();
                }

                _connected = false;
                _transport = null;
                _messages = null;
                _stream = null;
                _disconnected = null;
            }
        }
        finally
        {
            _connectGate.Release();
        }
    }

    public async Task AbortAsync()
    {
        IAntigravityTransport? transport;
        bool connected;
        lock (_stateGate)
        {
            transport = _transport;
            connected = _connected;
        }

        if (!connected)
        {
            return;
        }

        Exception? abortError = null;
        if (transport is IAbortableTransport abortable)
        {
            try
            {
                await abortable.AbortAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                abortError = error;
            }
        }

        Exception? closeError = null;
        try
        {
            await DisconnectAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            closeError = error;
        }

        if (abortError is not null)
        {
            throw new ConnectionException($"Failed to abort Antigravity transport: {abortError.Message}", abortError);
        }

        if (closeError is not null)
        {
            throw closeError;
        }
    }

    public Task QueryAsync(string prompt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        return QueryAsync(PromptInput.FromText(prompt), cancellationToken);
    }

    public Task QueryWithSessionAsync(string prompt, string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        return QueryAsync(PromptInput.FromText(prompt, sessionId), cancellationToken);
    }

    public async Task QueryAsync(PromptInput input, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(input);
        var transport = GetLiveTransport();
        await transport.SendPromptAsync(input, cancellationToken).ConfigureAwait(false);
    }

    public ChannelReader<AgentMessage> ReceiveMessages()
    {
        lock (_stateGate)
        {
            return _connected && _messages is not null
                ? _messages.Reader
                : EmptyChannels.ClosedReader<AgentMessage>();
        }
    }

    public IMessageIterator ReceiveResponse()
    {
        lock (_stateGate)
        {
            if (!_connected || _stream is null)
            {
                return new ClientMessageIterator(
                    new AgentStreamReader(EmptyChannels.ClosedReader<AgentMessage>(), EmptyChannels.ClosedReader<Exception>()));
            }

            return new ClientMessageIterator(_stream);
        }
    }

    public async Task InterruptAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await GetLiveTransport().InterruptAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetModelAsync(string? model, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await GetLiveTransport().SetModelAsync(model, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetPermissionModeAsync(string mode, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await GetLiveTransport().SetPermissionModeAsync(mode, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AntigravitySessionInfo>> ListSessionsAsync(
        SessionListOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await GetLiveTransport().ListSessionsAsync(options, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SessionSnapshot> LoadSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await GetLiveTransport().LoadSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SessionSnapshot> NewSessionAsync(string? cwd = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await GetLiveTransport().NewSessionAsync(cwd, cancellationToken).ConfigureAwait(false);
    }

    public async Task AuthenticateAsync(string methodId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await GetLiveTransport().AuthenticateAsync(methodId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SlashCommand>> GetSlashCommandsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await GetLiveTransport().GetSlashCommandsAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<JsonObject> GetServerInfoAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var transport = GetLiveTransport();
        var info = await transport.GetServerInfoAsync(cancellationToken).ConfigureAwait(false);
        info["connected"] = true;
        info["transport_type"] ??= transport.TransportType;
        return info;
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        _connectGate.Dispose();
        GC.SuppressFinalize(this);
    }

    private static IAntigravityTransport CreateDefaultTransport(AntigravityAgentOptions options) =>
        options.TransportKind switch
        {
            AntigravityTransportKind.Acp => new AcpSubprocessTransport(options),
            AntigravityTransportKind.LocalHarness => throw new NotSupportedException(
                "Built-in LocalHarness transport is not yet implemented. Use AntigravityTransportKind.Acp or inject a custom IAntigravityTransport implementation."),
            _ => throw new ArgumentOutOfRangeException(nameof(options), $"Unsupported TransportKind: {options.TransportKind}"),
        };

    private IAntigravityTransport GetLiveTransport()
    {
        lock (_stateGate)
        {
            if (!_connected || _transport is null)
            {
                throw ConnectionException.NotConnected();
            }

            if (_transport is IProcessWatcher watcher && watcher.Err is { } error)
            {
                throw new ConnectionException("Cannot communicate with terminated Antigravity CLI process.", error);
            }

            return _transport;
        }
    }

    private static async Task MergeAsync(
        AgentStreamReader source,
        ChannelWriter<AgentMessage> messages,
        ChannelWriter<Exception> errors,
        CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                AgentMessage message;
                try
                {
                    message = await source.NextAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (NoMoreMessagesException)
                {
                    return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception error)
                {
                    errors.TryWrite(error);
                    return;
                }

                await messages.WriteAsync(message, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // 客户端正在断开。
        }
        catch (ChannelClosedException)
        {
            // 通道已在别处关闭。
        }
        finally
        {
            messages.TryComplete();
            errors.TryComplete();
        }
    }
}
