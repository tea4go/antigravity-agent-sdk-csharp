using AntigravityAgentSDK.Internal.Runtime;

namespace AntigravityAgentSDK;

/// <summary>
/// 一次性查询辅助类：建立连接、发送一轮提示、流式返回响应，并在消费完毕或关闭时自动释放连接。
/// </summary>
public static class AntigravityAgentQuery
{
    public static Task<IMessageIterator> QueryAsync(
        string prompt,
        AntigravityAgentOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        return QueryAsync(PromptInput.FromText(prompt), options, cancellationToken);
    }

    public static async Task<IMessageIterator> QueryAsync(
        PromptInput input,
        AntigravityAgentOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        var client = new AntigravityAgentClient(options);
        return await StartOneShotAsync(client, input, cancellationToken).ConfigureAwait(false);
    }

    public static Task<IMessageIterator> QueryWithTransportAsync(
        string prompt,
        IAntigravityTransport transport,
        AntigravityAgentOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        return QueryWithTransportAsync(PromptInput.FromText(prompt), transport, options, cancellationToken);
    }

    public static async Task<IMessageIterator> QueryWithTransportAsync(
        PromptInput input,
        IAntigravityTransport transport,
        AntigravityAgentOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(transport);
        var client = new AntigravityAgentClient(transport, options);
        return await StartOneShotAsync(client, input, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IMessageIterator> StartOneShotAsync(
        AntigravityAgentClient client,
        PromptInput input,
        CancellationToken cancellationToken)
    {
        try
        {
            await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
            await client.QueryAsync(input, cancellationToken).ConfigureAwait(false);
            return new OneShotQueryIterator(client, client.ReceiveResponse());
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
