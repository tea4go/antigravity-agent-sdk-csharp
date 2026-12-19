using System.Threading.Channels;

namespace AntigravityAgentSDK.Internal.Runtime;

internal sealed class NoMoreMessagesException : Exception
{
    internal NoMoreMessagesException()
        : base("No more messages.")
    {
    }
}

/// <summary>
/// 读取消息通道与错误通道：保证已缓冲的消息全部投递完成后再抛出终止性错误。
/// </summary>
internal sealed class AgentStreamReader
{
    private readonly ChannelReader<AgentMessage> _messages;
    private readonly ChannelReader<Exception> _errors;
    private readonly object _gate = new();
    private Exception? _pendingError;

    internal AgentStreamReader(ChannelReader<AgentMessage> messages, ChannelReader<Exception> errors)
    {
        _messages = messages;
        _errors = errors;
    }

    internal async Task<AgentMessage> NextAsync(CancellationToken cancellationToken)
    {
        var errorsDone = false;

        while (true)
        {
            if (_messages.TryRead(out var buffered))
            {
                return buffered;
            }

            if (TakePending() is { } pending)
            {
                throw pending;
            }

            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var msgWait = _messages.WaitToReadAsync(waitCts.Token).AsTask();
            Task<bool>? errWait = errorsDone ? null : _errors.WaitToReadAsync(waitCts.Token).AsTask();

            Task<bool> completed;
            if (errWait is null)
            {
                completed = msgWait;
                await msgWait.ConfigureAwait(false);
            }
            else
            {
                completed = await Task.WhenAny(msgWait, errWait).ConfigureAwait(false);
                await waitCts.CancelAsync().ConfigureAwait(false);
            }

            if (completed == msgWait)
            {
                if (!await msgWait.ConfigureAwait(false))
                {
                    throw EndOfStream();
                }

                continue;
            }

            if (completed == errWait)
            {
                if (await errWait.ConfigureAwait(false))
                {
                    if (_errors.TryRead(out var error))
                    {
                        SetPending(error);
                    }

                    continue;
                }

                errorsDone = true;
            }
        }
    }

    private Exception EndOfStream()
    {
        if (TakePending() is { } pending)
        {
            return pending;
        }

        if (_errors.TryRead(out var error))
        {
            return error;
        }

        return new NoMoreMessagesException();
    }

    private void SetPending(Exception error)
    {
        lock (_gate)
        {
            _pendingError = error;
        }
    }

    private Exception? TakePending()
    {
        lock (_gate)
        {
            var err = _pendingError;
            _pendingError = null;
            return err;
        }
    }
}

/// <summary>单轮消息迭代器：读到 <see cref="ResultMessage"/> 后该迭代器自动结束，下一轮可再次调用 ReceiveResponse。</summary>
internal sealed class ClientMessageIterator : IMessageIterator
{
    private readonly AgentStreamReader _reader;
    private bool _finished;

    internal ClientMessageIterator(AgentStreamReader reader)
    {
        _reader = reader;
    }

    public async Task<AgentMessage?> NextAsync(CancellationToken cancellationToken = default)
    {
        if (_finished)
        {
            return null;
        }

        AgentMessage message;
        try
        {
            message = await _reader.NextAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (NoMoreMessagesException)
        {
            _finished = true;
            return null;
        }

        if (message is ResultMessage)
        {
            _finished = true;
        }

        return message;
    }

    public Task CloseAsync(CancellationToken cancellationToken = default)
    {
        _finished = true;
        return Task.CompletedTask;
    }
}

/// <summary>一次性查询迭代器：流结束或关闭时自动断开并释放内部客户端。</summary>
internal sealed class OneShotQueryIterator : IMessageIterator
{
    private readonly AntigravityAgentClient _client;
    private readonly IMessageIterator _inner;
    private int _closed;

    internal OneShotQueryIterator(AntigravityAgentClient client, IMessageIterator inner)
    {
        _client = client;
        _inner = inner;
    }

    public async Task<AgentMessage?> NextAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            return null;
        }

        try
        {
            var message = await _inner.NextAsync(cancellationToken).ConfigureAwait(false);
            if (message is null)
            {
                await CloseAsync(CancellationToken.None).ConfigureAwait(false);
            }

            return message;
        }
        catch
        {
            await CloseAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        await _inner.CloseAsync(cancellationToken).ConfigureAwait(false);
        await _client.DisposeAsync().ConfigureAwait(false);
    }
}

internal static class EmptyChannels
{
    internal static ChannelReader<T> ClosedReader<T>()
    {
        var channel = Channel.CreateBounded<T>(1);
        channel.Writer.TryComplete();
        return channel.Reader;
    }
}
