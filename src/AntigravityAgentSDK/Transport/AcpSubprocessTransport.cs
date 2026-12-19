using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using AntigravityAgentSDK.Internal.Cli;

namespace AntigravityAgentSDK;

/// <summary>
/// 通过子进程启动 <c>agy acp</c> 并走标准 ACP JSON-RPC over stdio 通信的默认传输层。
/// </summary>
public sealed class AcpSubprocessTransport : IAntigravityTransport, IProcessWatcher, IAbortableTransport
{
    private const int MaxCapturedStderrLines = 100;

    private readonly string _cliPath;
    private readonly AntigravityAgentOptions _options;
    private readonly object _stateGate = new();
    private readonly ConcurrentQueue<string> _stderrLines = new();

    private Process? _process;
    private AcpStreamTransport? _streamTransport;
    private Task? _stderrTask;
    private Task? _exitWatchTask;
    private TaskCompletionSource _doneTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Exception? _exitError;
    private volatile bool _closing;

    public AcpSubprocessTransport(AntigravityAgentOptions? options = null)
    {
        _options = (options ?? new AntigravityAgentOptions()).Clone();
        _options.Validate();
        _cliPath = AgyCliDiscovery.FindCli(_options.CliPath);
    }

    public AcpSubprocessTransport(string cliPath, AntigravityAgentOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cliPath);
        _options = (options ?? new AntigravityAgentOptions()).Clone();
        _options.Validate();
        _cliPath = cliPath;
    }

    public string TransportType => "acp-subprocess";

    public string SessionId => _streamTransport?.SessionId ?? "";

    public Task Done
    {
        get
        {
            lock (_stateGate)
            {
                return _doneTcs.Task;
            }
        }
    }

    public Exception? Err
    {
        get
        {
            lock (_stateGate)
            {
                return _exitError;
            }
        }
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        var args = BuildArguments();
        var startInfo = BuildStartInfo(args);

        if (_options.CommandLineCallback is { } cb)
        {
            var fullCommand = new List<string>(args.Count + 1) { _cliPath };
            fullCommand.AddRange(args);
            cb(fullCommand);
        }

        var process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true,
        };

        try
        {
            if (!process.Start())
            {
                throw new ConnectionException($"Failed to start Antigravity CLI process: {_cliPath}");
            }
        }
        catch (Exception ex) when (ex is not ConnectionException)
        {
            process.Dispose();
            throw new ConnectionException($"Failed to start Antigravity CLI process '{_cliPath}': {ex.Message}", ex);
        }

        var doneTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var streamTransport = new AcpStreamTransport(
            process.StandardOutput,
            process.StandardInput,
            _options,
            transportType: TransportType,
            diagnosticsProvider: BuildStderrDiagnostics);

        lock (_stateGate)
        {
            _process = process;
            _streamTransport = streamTransport;
            _doneTcs = doneTcs;
            _exitError = null;
            _closing = false;
        }

        _stderrTask = Task.Run(() => DrainStderrAsync(process.StandardError));
        _exitWatchTask = Task.Run(() => WatchProcessExitAsync(process, doneTcs));

        try
        {
            await streamTransport.ConnectAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await CloseAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task SendPromptAsync(PromptInput input, CancellationToken cancellationToken = default) =>
        GetStreamTransport().SendPromptAsync(input, cancellationToken);

    public (ChannelReader<AgentMessage> Messages, ChannelReader<Exception> Errors) ReceiveMessages() =>
        _streamTransport is { } transport
            ? transport.ReceiveMessages()
            : CreateEmptyChannels();

    public Task InterruptAsync(CancellationToken cancellationToken = default) =>
        GetStreamTransport().InterruptAsync(cancellationToken);

    public Task SetModelAsync(string? model, CancellationToken cancellationToken = default) =>
        GetStreamTransport().SetModelAsync(model, cancellationToken);

    public Task SetPermissionModeAsync(string mode, CancellationToken cancellationToken = default) =>
        GetStreamTransport().SetPermissionModeAsync(mode, cancellationToken);

    public Task<IReadOnlyList<AntigravitySessionInfo>> ListSessionsAsync(
        SessionListOptions? options = null,
        CancellationToken cancellationToken = default) =>
        GetStreamTransport().ListSessionsAsync(options, cancellationToken);

    public Task<SessionSnapshot> LoadSessionAsync(string sessionId, CancellationToken cancellationToken = default) =>
        GetStreamTransport().LoadSessionAsync(sessionId, cancellationToken);

    public Task<SessionSnapshot> NewSessionAsync(string? cwd = null, CancellationToken cancellationToken = default) =>
        GetStreamTransport().NewSessionAsync(cwd, cancellationToken);

    public Task AuthenticateAsync(string methodId, CancellationToken cancellationToken = default) =>
        GetStreamTransport().AuthenticateAsync(methodId, cancellationToken);

    public Task<IReadOnlyList<SlashCommand>> GetSlashCommandsAsync(CancellationToken cancellationToken = default) =>
        GetStreamTransport().GetSlashCommandsAsync(cancellationToken);

    public Task<JsonObject> GetServerInfoAsync(CancellationToken cancellationToken = default) =>
        GetStreamTransport().GetServerInfoAsync(cancellationToken);

    public async Task AbortAsync()
    {
        _closing = true;
        Process? process;
        lock (_stateGate)
        {
            process = _process;
        }

        if (process is not null)
        {
            TryKillProcessTree(process);
        }

        await CloseAsync().ConfigureAwait(false);
    }

    public async Task CloseAsync()
    {
        _closing = true;

        Process? process;
        AcpStreamTransport? streamTransport;
        Task? stderrTask;
        Task? exitWatchTask;

        lock (_stateGate)
        {
            process = _process;
            streamTransport = _streamTransport;
            stderrTask = _stderrTask;
            exitWatchTask = _exitWatchTask;
            _process = null;
            _streamTransport = null;
            _stderrTask = null;
            _exitWatchTask = null;
        }

        if (process is not null)
        {
            try
            {
                // 先关闭 stdin 通知 agy acp 优雅退出。
                process.StandardInput.Close();
            }
            catch
            {
                // 忽略已关闭的管道。
            }
        }

        if (streamTransport is not null)
        {
            await streamTransport.CloseAsync().ConfigureAwait(false);
        }

        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                {
                    using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    try
                    {
                        await process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        TryKillProcessTree(process);
                        try
                        {
                            using var killCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                            await process.WaitForExitAsync(killCts.Token).ConfigureAwait(false);
                        }
                        catch
                        {
                            // 最佳努力等待退出。
                        }
                    }
                }
            }
            finally
            {
                process.Dispose();
            }
        }

        if (stderrTask is not null)
        {
            try
            {
                await stderrTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
                // 忽略释放阶段的超时。
            }
        }

        if (exitWatchTask is not null)
        {
            try
            {
                await exitWatchTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
                // 忽略释放阶段的超时。
            }
        }
    }

    private AcpStreamTransport GetStreamTransport() =>
        _streamTransport ?? throw ConnectionException.NotConnected();

    private List<string> BuildArguments()
    {
        var args = _options.CliArgs is { Count: > 0 }
            ? new List<string>(_options.CliArgs)
            : new List<string> { "acp" };

        foreach (var (key, value) in _options.ExtraArgs)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            var flag = key.StartsWith('-') ? key : "--" + key;
            args.Add(flag);
            if (value is not null)
            {
                args.Add(value);
            }
        }

        return args;
    }

    private ProcessStartInfo BuildStartInfo(IReadOnlyList<string> args)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _cliPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        if (!string.IsNullOrWhiteSpace(_options.Cwd) && Directory.Exists(_options.Cwd))
        {
            startInfo.WorkingDirectory = _options.Cwd;
        }

        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        foreach (var name in _options.EnvToRemove)
        {
            if (!string.IsNullOrEmpty(name))
            {
                startInfo.Environment.Remove(name);
            }
        }

        foreach (var (key, value) in _options.ExtraEnv)
        {
            if (!string.IsNullOrEmpty(key))
            {
                startInfo.Environment[key] = value;
            }
        }

        return startInfo;
    }

    private async Task DrainStderrAsync(StreamReader stderr)
    {
        try
        {
            while (await stderr.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                _stderrLines.Enqueue(line);
                while (_stderrLines.Count > MaxCapturedStderrLines)
                {
                    _stderrLines.TryDequeue(out _);
                }

                if (_options.StderrCallback is { } cb)
                {
                    cb(line);
                }
                else if (_options.DebugWriter is { } writer)
                {
                    await writer.WriteLineAsync(line).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            // 子进程关闭时流被释放，属于正常行为。
        }
    }

    private async Task WatchProcessExitAsync(Process process, TaskCompletionSource doneTcs)
    {
        try
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            var exitCode = process.ExitCode;
            if (!_closing && exitCode != 0)
            {
                var stderrTail = string.Join('\n', _stderrLines);
                lock (_stateGate)
                {
                    _exitError = new ProcessException("Antigravity CLI process exited unexpectedly.", exitCode, stderrTail);
                }
            }
        }
        catch (Exception ex) when (!_closing)
        {
            lock (_stateGate)
            {
                _exitError = new ConnectionException($"Failed while watching Antigravity CLI process: {ex.Message}", ex);
            }
        }
        finally
        {
            doneTcs.TrySetResult();
        }
    }

    private string BuildStderrDiagnostics()
    {
        var lines = _stderrLines.ToArray();
        return lines.Length == 0 ? "" : "Stderr: " + string.Join(" | ", lines.TakeLast(10));
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // 忽略进程在 Kill 前已退出的竞争。
        }
    }

    private static (ChannelReader<AgentMessage>, ChannelReader<Exception>) CreateEmptyChannels()
    {
        var m = Channel.CreateBounded<AgentMessage>(1);
        var e = Channel.CreateBounded<Exception>(1);
        m.Writer.TryComplete();
        e.Writer.TryComplete();
        return (m.Reader, e.Reader);
    }
}
