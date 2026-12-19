using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace AntigravityAgentSDK;

/// <summary>
/// 与 Antigravity Agent 之间的双向流式通信客户端接口。
/// 方法签名与生命周期对齐 <c>IClaudeAgentClient</c>，便于桌面端统一多 Agent 抽象接入。
/// </summary>
public interface IAntigravityAgentClient : IAsyncDisposable
{
    /// <summary>建立连接并初始化会话。</summary>
    Task ConnectAsync(CancellationToken cancellationToken = default);

    /// <summary>优雅关闭连接并终止底层传输。</summary>
    Task DisconnectAsync();

    /// <summary>强制停止底层子进程树并断开连接。</summary>
    Task AbortAsync();

    /// <summary>底层进程或连接退出时完成；未连接或已断开时为已完成状态。</summary>
    Task Done { get; }

    /// <summary>运行期间为 <c>null</c>；异常退出后为错误原因；未连接时为未连接错误。</summary>
    Exception? Err { get; }

    /// <summary>当前活跃会话 ID；未连接时为空字符串。</summary>
    string SessionId { get; }

    /// <summary>当前是否处于已连接状态。</summary>
    bool IsConnected { get; }

    /// <summary>使用当前活跃会话发送文本提示。</summary>
    Task QueryAsync(string prompt, CancellationToken cancellationToken = default);

    /// <summary>发送支持多模态内容块（文本、图片、音频、资源链接）的提示。</summary>
    Task QueryAsync(PromptInput input, CancellationToken cancellationToken = default);

    /// <summary>向指定会话发送文本提示。</summary>
    Task QueryWithSessionAsync(string prompt, string sessionId, CancellationToken cancellationToken = default);

    /// <summary>返回来自 Agent 的原始消息通道。</summary>
    ChannelReader<AgentMessage> ReceiveMessages();

    /// <summary>返回单个回合的消息迭代器，读取到 <see cref="ResultMessage"/> 后结束。</summary>
    IMessageIterator ReceiveResponse();

    /// <summary>请求中断当前回合，保持连接与会话存活。</summary>
    Task InterruptAsync(CancellationToken cancellationToken = default);

    /// <summary>动态更改当前会话后续使用的模型。</summary>
    Task SetModelAsync(string? model, CancellationToken cancellationToken = default);

    /// <summary>动态更改当前会话的权限/执行模式。</summary>
    Task SetPermissionModeAsync(string mode, CancellationToken cancellationToken = default);

    /// <summary>列举 Agent 保存的历史会话。</summary>
    Task<IReadOnlyList<AntigravitySessionInfo>> ListSessionsAsync(
        SessionListOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>加载并切换到指定的历史会话。</summary>
    Task<SessionSnapshot> LoadSessionAsync(string sessionId, CancellationToken cancellationToken = default);

    /// <summary>在当前连接上新建并切换到一个全新会话。</summary>
    Task<SessionSnapshot> NewSessionAsync(string? cwd = null, CancellationToken cancellationToken = default);

    /// <summary>调用 Agent 认证方法（如收到 <see cref="AuthenticationRequiredException"/> 后）。</summary>
    Task AuthenticateAsync(string methodId, CancellationToken cancellationToken = default);

    /// <summary>获取 Agent 公布的斜杠命令列表。</summary>
    Task<IReadOnlyList<SlashCommand>> GetSlashCommandsAsync(CancellationToken cancellationToken = default);

    /// <summary>获取连接初始化返回的服务端能力与状态快照。</summary>
    Task<JsonObject> GetServerInfoAsync(CancellationToken cancellationToken = default);
}
