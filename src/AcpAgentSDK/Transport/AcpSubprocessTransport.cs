using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using AcpAgentSDK.Internal.Cli;
using AcpAgentSDK.Internal.Proxy;

namespace AcpAgentSDK;

/// <summary>
/// 通过子进程启动 <c>agy acp</c> 并走标准 ACP JSON-RPC over stdio 通信的默认传输层。
/// </summary>
public sealed class AcpSubprocessTransport : IAcpTransport, IProcessWatcher, IAbortableTransport
{
    private const int MaxCapturedStderrLines = 100;

    private readonly string _cliPath;
    private readonly AcpAgentOptions _options;
    private readonly object _stateGate = new();
    private readonly ConcurrentQueue<string> _stderrLines = new();

    private Process? _process;
    private AcpStreamTransport? _streamTransport;
    private GeminiToOpenAiProxy? _openAiProxy;
    private string? _isolatedGeminiDir;
    private bool _ownsIsolatedDir;
    private Task? _stderrTask;
    private Task? _exitWatchTask;
    private TaskCompletionSource _doneTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Exception? _exitError;
    private volatile bool _closing;

    public AcpSubprocessTransport(AcpAgentOptions? options = null)
    {
        _options = (options ?? new AcpAgentOptions()).Clone();
        _options.Validate();
        _cliPath = AcpCliDiscovery.FindCli(_options.CliPath);
    }

    public AcpSubprocessTransport(string cliPath, AcpAgentOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cliPath);
        _options = (options ?? new AcpAgentOptions()).Clone();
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
        string? proxyBaseUrl = null;
        string? isolatedGeminiDir = null;
        string? appDataDirName = null;

        try
        {
            if (_options.OpenAiProxy is { IsEnabled: true } proxyOptions)
            {
                var proxy = new GeminiToOpenAiProxy(proxyOptions);
                proxy.Start();
                proxyBaseUrl = proxy.BaseUrl;

                var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                var defaultGeminiDir = !string.IsNullOrWhiteSpace(userProfile)
                    ? Path.Combine(userProfile, ".gemini")
                    : null;
                var ownsDir = string.IsNullOrWhiteSpace(proxyOptions.IsolatedGeminiDir) && defaultGeminiDir is null;
                isolatedGeminiDir = !string.IsNullOrWhiteSpace(proxyOptions.IsolatedGeminiDir)
                    ? proxyOptions.IsolatedGeminiDir!
                    : defaultGeminiDir ?? Path.Combine(Path.GetTempPath(), $"acp-openai-{Guid.NewGuid():N}");
                appDataDirName = proxyOptions.AppDataDirName;

                PrepareIsolatedGeminiSettings(isolatedGeminiDir, appDataDirName);

                lock (_stateGate)
                {
                    _openAiProxy = proxy;
                    _isolatedGeminiDir = isolatedGeminiDir;
                    _ownsIsolatedDir = ownsDir;
                }
            }

            var args = BuildArguments(isolatedGeminiDir, appDataDirName);
            var startInfo = BuildStartInfo(args, proxyBaseUrl);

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
                    throw new ConnectionException($"Failed to start ACP CLI process: {_cliPath}");
                }
            }
            catch (Exception ex) when (ex is not ConnectionException)
            {
                process.Dispose();
                throw new ConnectionException($"Failed to start ACP CLI process '{_cliPath}': {ex.Message}", ex);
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

    public Task<IReadOnlyList<AcpSessionInfo>> ListSessionsAsync(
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
        GeminiToOpenAiProxy? openAiProxy;
        string? isolatedDir;
        bool ownsIsolatedDir;
        Task? stderrTask;
        Task? exitWatchTask;

        lock (_stateGate)
        {
            process = _process;
            streamTransport = _streamTransport;
            openAiProxy = _openAiProxy;
            isolatedDir = _isolatedGeminiDir;
            ownsIsolatedDir = _ownsIsolatedDir;
            stderrTask = _stderrTask;
            exitWatchTask = _exitWatchTask;
            _process = null;
            _streamTransport = null;
            _openAiProxy = null;
            _isolatedGeminiDir = null;
            _ownsIsolatedDir = false;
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

        if (openAiProxy is not null)
        {
            try
            {
                await openAiProxy.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // 忽略代理释放异常。
            }
        }

        if (ownsIsolatedDir && !string.IsNullOrEmpty(isolatedDir))
        {
            TryDeleteDirectory(isolatedDir);
        }
    }

    private AcpStreamTransport GetStreamTransport() =>
        _streamTransport ?? throw ConnectionException.NotConnected();

    private List<string> BuildArguments(string? isolatedGeminiDir, string? appDataDirName)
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

        if (!string.IsNullOrEmpty(isolatedGeminiDir) && !string.IsNullOrEmpty(appDataDirName))
        {
            if (!args.Contains("--gemini-dir", StringComparer.Ordinal))
            {
                args.Add("--gemini-dir");
                args.Add(isolatedGeminiDir);
            }

            if (!args.Contains("--app-data-dir", StringComparer.Ordinal))
            {
                args.Add("--app-data-dir");
                args.Add(appDataDirName);
            }

            if (!args.Contains("--disable-telemetry", StringComparer.Ordinal))
            {
                args.Add("--disable-telemetry");
            }
        }

        return args;
    }

    private ProcessStartInfo BuildStartInfo(IReadOnlyList<string> args, string? openAiProxyBaseUrl)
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

        if (!string.IsNullOrEmpty(openAiProxyBaseUrl))
        {
            startInfo.Environment["GEMINI_API_KEY"] = "acp-openai-proxy-key";
            startInfo.Environment["GOOGLE_GEMINI_BASE_URL"] = openAiProxyBaseUrl;

            var childProxy = ResolveChildHttpProxy(_options.OpenAiProxy, startInfo.Environment);
            if (!string.IsNullOrEmpty(childProxy))
            {
                startInfo.Environment["HTTP_PROXY"] = childProxy;
                startInfo.Environment["HTTPS_PROXY"] = childProxy;
                startInfo.Environment["ALL_PROXY"] = childProxy;
                startInfo.Environment["http_proxy"] = childProxy;
                startInfo.Environment["https_proxy"] = childProxy;
                startInfo.Environment["all_proxy"] = childProxy;
            }

            // 始终绕过本地环回地址，确保 agy 访问本地转换代理不走上游 HTTP 代理。
            var noProxy = MergeLoopbackNoProxy(
                TryGetEnv(startInfo.Environment, "NO_PROXY") ?? TryGetEnv(startInfo.Environment, "no_proxy"));
            startInfo.Environment["NO_PROXY"] = noProxy;
            startInfo.Environment["no_proxy"] = noProxy;
        }

        return startInfo;
    }

    private static void PrepareIsolatedGeminiSettings(string geminiDir, string appDataDirName)
    {
        var appDataPath = Path.Combine(geminiDir, appDataDirName);
        Directory.CreateDirectory(appDataPath);
        var settingsPath = Path.Combine(appDataPath, "settings.json");
        File.WriteAllText(settingsPath, "{\"modelProvider\":\"gemini\"}\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static string? ResolveChildHttpProxy(OpenAiProxyOptions? proxyOptions, IDictionary<string, string?> env)
    {
        if (!string.IsNullOrWhiteSpace(proxyOptions?.ChildHttpProxy))
        {
            return proxyOptions.ChildHttpProxy.Trim();
        }

        foreach (var key in new[] { "HTTPS_PROXY", "https_proxy", "HTTP_PROXY", "http_proxy", "ALL_PROXY", "all_proxy" })
        {
            var value = TryGetEnv(env, key);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        try
        {
            var probeUri = new Uri("https://generativelanguage.googleapis.com/");
            var systemProxy = HttpClient.DefaultProxy.GetProxy(probeUri);
            if (systemProxy is not null
                && !string.Equals(systemProxy.Host, probeUri.Host, StringComparison.OrdinalIgnoreCase))
            {
                return systemProxy.AbsoluteUri.TrimEnd('/');
            }
        }
        catch
        {
            // 系统代理读取失败时忽略。
        }

        return null;
    }

    private static string? TryGetEnv(IDictionary<string, string?> env, string key) =>
        env.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static string MergeLoopbackNoProxy(string? existing)
    {
        var items = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(existing))
        {
            foreach (var raw in existing.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (seen.Add(raw))
                {
                    items.Add(raw);
                }
            }
        }

        foreach (var required in new[] { "localhost", "127.0.0.1", "::1" })
        {
            if (seen.Add(required))
            {
                items.Add(required);
            }
        }

        return string.Join(',', items);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // 最佳努力清理临时隔离目录。
        }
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
                    _exitError = new ProcessException("ACP CLI process exited unexpectedly.", exitCode, stderrTail);
                }
            }
        }
        catch (Exception ex) when (!_closing)
        {
            lock (_stateGate)
            {
                _exitError = new ConnectionException($"Failed while watching ACP CLI process: {ex.Message}", ex);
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
