using System.Runtime.CompilerServices;

namespace AntigravityAgentSDK;

/// <summary>消息迭代器的便捷异步枚举扩展。</summary>
public static class MessageIteratorExtensions
{
    /// <summary>将 <see cref="IMessageIterator"/> 包装为标准 <see cref="IAsyncEnumerable{T}"/>。</summary>
    public static async IAsyncEnumerable<AgentMessage> AsAsyncEnumerable(
        this IMessageIterator iterator,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(iterator);
        while (await iterator.NextAsync(cancellationToken).ConfigureAwait(false) is { } message)
        {
            yield return message;
        }
    }
}
