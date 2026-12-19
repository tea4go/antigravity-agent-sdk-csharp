using System.Text;
using System.Threading.Channels;

namespace AntigravityAgentSDK.Tests.Helpers;

/// <summary>
/// 基于无界 <see cref="Channel{T}"/> 的内存行流管道，用于无外部进程依赖地测试 JSON-RPC 与 ACP 全链路。
/// </summary>
internal sealed class InMemoryLinePipe
{
    private readonly Channel<string> _channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
    {
        SingleReader = false,
        SingleWriter = false,
    });

    internal TextReader Reader { get; }

    internal TextWriter Writer { get; }

    internal InMemoryLinePipe()
    {
        Reader = new ChannelLineReader(_channel.Reader);
        Writer = new ChannelLineWriter(_channel.Writer);
    }

    internal void Complete() => _channel.Writer.TryComplete();

    private sealed class ChannelLineReader : TextReader
    {
        private readonly ChannelReader<string> _reader;

        internal ChannelLineReader(ChannelReader<string> reader) => _reader = reader;

        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            while (await _reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (_reader.TryRead(out var line))
                {
                    return line;
                }
            }

            return null;
        }

        public override Task<string?> ReadLineAsync() => ReadLineAsync(CancellationToken.None).AsTask();
    }

    private sealed class ChannelLineWriter : TextWriter
    {
        private readonly ChannelWriter<string> _writer;

        internal ChannelLineWriter(ChannelWriter<string> writer) => _writer = writer;

        public override Encoding Encoding => Encoding.UTF8;

        public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
        {
            var text = buffer.ToString();
            return _writer.WriteAsync(text, cancellationToken).AsTask();
        }

        public override Task WriteLineAsync(string? value)
        {
            return _writer.WriteAsync(value ?? "").AsTask();
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override Task FlushAsync() => Task.CompletedTask;
    }
}
