using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace AntigravityAgentSDK;

/// <summary>
/// 抽象与 Antigravity Agent 后端之间的通信传输层。
/// 默认实现为基于 <c>agy acp</c> 的 <see cref="AcpSubprocessTransport"/>；
/// 预留该接口以便后续无缝扩展 <c>localharness</c>（WebSocket + Protobuf）、
/// 远程代理或单元测试自定义实现。
/// </summary>
public interface IAntigravityTransport
{
    /// <summary>传输层类型标识，例如 <c>acp-subprocess</c>、<c>acp-stream</c>、<c>localharness</c>。</summary>
    string TransportType { get; }

    /// <summary>当前已建立或已加载的活跃会话 ID；未连接时为空字符串。</summary>
    string SessionId { get; }

    /// <summary>
    /// 建立传输连接并完成协议握手与初始会话准备。
    /// <paramref name="cancellationToken"/> 仅作用于连接握手阶段。
    /// </summary>
    Task ConnectAsync(CancellationToken cancellationToken = default);

    /// <summary>向当前会话（或指定会话）发送一轮用户输入，立即开始流式推送该轮事件。</summary>
    Task SendPromptAsync(PromptInput input, CancellationToken cancellationToken = default);

    /// <summary>返回底层输出的消息通道与终止性错误通道。</summary>
    (ChannelReader<AgentMessage> Messages, ChannelReader<Exception> Errors) ReceiveMessages();

    /// <summary>请求中断当前正在执行的回合，但保持会话连接不断开。</summary>
    Task InterruptAsync(CancellationToken cancellationToken = default);

    /// <summary>动态切换当前会话后续使用的模型。</summary>
    Task SetModelAsync(string? model, CancellationToken cancellationToken = default);

    /// <summary>动态切换当前会话的权限/执行模式。</summary>
    Task SetPermissionModeAsync(string mode, CancellationToken cancellationToken = default);

    /// <summary>列举 Agent 保存的历史会话。</summary>
    Task<IReadOnlyList<AntigravitySessionInfo>> ListSessionsAsync(
        SessionListOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>加载并切换到指定历史会话。</summary>
    Task<SessionSnapshot> LoadSessionAsync(string sessionId, CancellationToken cancellationToken = default);

    /// <summary>在当前连接上创建并切换到一个全新会话。</summary>
    Task<SessionSnapshot> NewSessionAsync(string? cwd = null, CancellationToken cancellationToken = default);

    /// <summary>执行认证流程（如 ACP <c>authenticate</c>）。</summary>
    Task AuthenticateAsync(string methodId, CancellationToken cancellationToken = default);

    /// <summary>获取 Agent 公布的斜杠命令列表。</summary>
    Task<IReadOnlyList<SlashCommand>> GetSlashCommandsAsync(CancellationToken cancellationToken = default);

    /// <summary>获取连接初始化返回的服务端元信息与能力快照。</summary>
    Task<JsonObject> GetServerInfoAsync(CancellationToken cancellationToken = default);

    /// <summary>优雅关闭传输连接并释放相关资源。</summary>
    Task CloseAsync();
}

/// <summary>由能够报告子进程退出状态的传输层实现。</summary>
public interface IProcessWatcher
{
    /// <summary>子进程退出时完成。</summary>
    Task Done { get; }

    /// <summary>子进程异常退出的原因；正常运行期间或正常关闭时为 <c>null</c>。</summary>
    Exception? Err { get; }
}

/// <summary>由支持强制终止子进程树的传输层实现。</summary>
public interface IAbortableTransport
{
    /// <summary>立即强杀底层子进程树。</summary>
    Task AbortAsync();
}
