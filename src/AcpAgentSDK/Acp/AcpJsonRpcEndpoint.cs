using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AcpAgentSDK.Acp;

/// <summary>
/// 双向异步 JSON-RPC 2.0 端点（基于换行分隔 JSON 文本流）。
/// 相比社区实现重点修复了：异步取消读、EOF 退出检测与挂起请求失败传播、
/// 并发写入串行化、以及入站请求异步派发防死锁。
/// </summary>
public sealed class AcpJsonRpcEndpoint : IAsyncDisposable
{
    private readonly TextReader _reader;
    private readonly TextWriter _writer;
    private readonly int _maxLineChars;
    private readonly Func<string>? _diagnosticsProvider;
    private readonly Action<Exception>? _onReaderError;
    private readonly Action<Exception?>? _onClosed;

    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentDictionary<JsonRpcRequestId, TaskCompletionSource<JsonRpcResponse>> _pending = new();
    private readonly ConcurrentDictionary<string, Func<JsonRpcRequest, CancellationToken, Task<JsonNode?>>> _requestHandlers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Func<JsonRpcNotification, CancellationToken, Task>> _notificationHandlers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Task, byte> _inFlightInbound = new();

    private Func<JsonRpcRequest, CancellationToken, Task<JsonNode?>>? _defaultRequestHandler;
    private Func<JsonRpcNotification, CancellationToken, Task>? _defaultNotificationHandler;
    private CancellationTokenSource? _readCts;
    private Task? _readLoopTask;
    private long _nextId;
    private volatile Exception? _closedException;
    private int _closed;

    public AcpJsonRpcEndpoint(
        TextReader reader,
        TextWriter writer,
        int maxLineChars = 16 * 1024 * 1024,
        Func<string>? diagnosticsProvider = null,
        Action<Exception>? onReaderError = null,
        Action<Exception?>? onClosed = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(writer);

        _reader = reader;
        _writer = writer;
        _maxLineChars = maxLineChars > 0 ? maxLineChars : 16 * 1024 * 1024;
        _diagnosticsProvider = diagnosticsProvider;
        _onReaderError = onReaderError;
        _onClosed = onClosed;
    }

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    public void SetRequestHandler(
        string method,
        Func<JsonRpcRequest, CancellationToken, Task<JsonNode?>> handler)
    {
        ArgumentException.ThrowIfNullOrEmpty(method);
        ArgumentNullException.ThrowIfNull(handler);
        _requestHandlers[method] = handler;
    }

    public void SetNotificationHandler(
        string method,
        Func<JsonRpcNotification, CancellationToken, Task> handler)
    {
        ArgumentException.ThrowIfNullOrEmpty(method);
        ArgumentNullException.ThrowIfNull(handler);
        _notificationHandlers[method] = handler;
    }

    public void SetDefaultRequestHandler(Func<JsonRpcRequest, CancellationToken, Task<JsonNode?>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _defaultRequestHandler = handler;
    }

    public void SetDefaultNotificationHandler(Func<JsonRpcNotification, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _defaultNotificationHandler = handler;
    }

    /// <summary>启动后台读取循环。</summary>
    public void Start()
    {
        if (_readLoopTask is not null)
        {
            return;
        }

        _readCts = new CancellationTokenSource();
        _readLoopTask = Task.Run(() => ReadLoopAsync(_readCts.Token));
    }

    /// <summary>发送 JSON-RPC 请求并等待对应的响应。</summary>
    public async Task<JsonNode?> SendRequestAsync(
        string method,
        JsonNode? parameters,
        CancellationToken cancellationToken = default)
    {
        var responseTask = await StartRequestAsync(method, parameters, cancellationToken, cancellationToken)
            .ConfigureAwait(false);
        return await responseTask.ConfigureAwait(false);
    }

    /// <summary>
    /// 写入 JSON-RPC 请求报文后立即返回，返回的 <see cref="Task{TResult}"/> 在收到对应响应时完成。
    /// 适用于 <c>session/prompt</c> 这类响应晚于多条流式通知到达的长耗时 RPC；
    /// 写入取消令牌与响应等待取消令牌分离，避免调用方在发送后释放短生命周期令牌而误取消整轮等待。
    /// </summary>
    public async Task<Task<JsonNode?>> StartRequestAsync(
        string method,
        JsonNode? parameters,
        CancellationToken writeCancellationToken = default,
        CancellationToken responseCancellationToken = default)
    {
        writeCancellationToken.ThrowIfCancellationRequested();
        ThrowIfClosed();

        var id = new JsonRpcRequestId(Interlocked.Increment(ref _nextId));
        var tcs = new TaskCompletionSource<JsonRpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        // 防止在注册 pending 之前连接刚刚关闭导致永久等待。
        if (IsClosed)
        {
            _pending.TryRemove(id, out _);
            ThrowIfClosed();
        }

        var request = new JsonRpcRequest
        {
            Id = id,
            Method = method,
            Params = parameters,
        };

        try
        {
            await WriteLineAsync(JsonSerializer.Serialize(request, AcpJson.SerializerOptions), writeCancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }

        return WaitForResponseAsync(id, tcs, parameters, responseCancellationToken);
    }

    private async Task<JsonNode?> WaitForResponseAsync(
        JsonRpcRequestId id,
        TaskCompletionSource<JsonRpcResponse> tcs,
        JsonNode? parameters,
        CancellationToken cancellationToken)
    {
        using var reg = cancellationToken.Register(() =>
        {
            if (_pending.TryRemove(id, out var waiter))
            {
                waiter.TrySetCanceled(cancellationToken);
            }
        });

        var response = await tcs.Task.ConfigureAwait(false);
        if (response.Error is { } err)
        {
            throw CreateProtocolException(err, parameters);
        }

        return response.Result;
    }

    /// <summary>发送强类型请求并反序列化强类型响应。</summary>
    public async Task<TResponse?> SendRequestAsync<TRequest, TResponse>(
        string method,
        TRequest request,
        CancellationToken cancellationToken = default)
    {
        var paramsNode = AcpJson.SerializeToNode(request);
        var resultNode = await SendRequestAsync(method, paramsNode, cancellationToken).ConfigureAwait(false);
        return AcpJson.Deserialize<TResponse>(resultNode);
    }

    /// <summary>发送 JSON-RPC 单向通知。</summary>
    public Task SendNotificationAsync(
        string method,
        JsonNode? parameters,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfClosed();

        var notification = new JsonRpcNotification
        {
            Method = method,
            Params = parameters,
        };

        return WriteLineAsync(JsonSerializer.Serialize(notification, AcpJson.SerializerOptions), cancellationToken);
    }

    /// <summary>发送强类型单向通知。</summary>
    public Task SendNotificationAsync<TNotification>(
        string method,
        TNotification notification,
        CancellationToken cancellationToken = default) =>
        SendNotificationAsync(method, AcpJson.SerializeToNode(notification), cancellationToken);

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        Exception? terminalError = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                string? line;
                try
                {
                    line = await _reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                // EOF：对端已关闭 stdout（子进程退出或管道断开）。
                if (line is null)
                {
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        var diag = _diagnosticsProvider?.Invoke();
                        var msg = string.IsNullOrWhiteSpace(diag)
                            ? "Agent connection closed unexpectedly (EOF)."
                            : $"Agent connection closed unexpectedly (EOF). {diag}";
                        terminalError = new ConnectionException(msg);
                    }

                    break;
                }

                if (line.Length > _maxLineChars)
                {
                    _onReaderError?.Invoke(new JsonDecodeException(line[..Math.Min(line.Length, 200)]));
                    continue;
                }

                var trimmed = line.Trim();
                if (trimmed.Length < 2 || trimmed[0] != '{' || trimmed[^1] != '}')
                {
                    // 忽略 CLI 启动阶段偶尔打印到 stdout 的非 JSON 杂讯行。
                    continue;
                }

                JsonObject? root;
                try
                {
                    root = JsonNode.Parse(trimmed) as JsonObject;
                }
                catch (JsonException ex)
                {
                    _onReaderError?.Invoke(new JsonDecodeException(trimmed, ex));
                    continue;
                }

                if (root is null)
                {
                    continue;
                }

                var hasMethod = root.TryGetPropertyValue("method", out var methodNode)
                    && methodNode is JsonValue mv
                    && mv.TryGetValue<string>(out var methodName)
                    && !string.IsNullOrEmpty(methodName);
                var hasId = root.TryGetPropertyValue("id", out var idNode) && idNode is not null;

                if (hasMethod && hasId)
                {
                    // 入站请求（如 session/request_permission、fs/*、terminal/*）：
                    // 异步派发，避免 UI 权限确认阻塞后续 session/update 通知读取。
                    var req = new JsonRpcRequest
                    {
                        Id = ParseRequestId(idNode!),
                        Method = methodNode!.GetValue<string>(),
                        Params = root["params"],
                    };
                    TrackInboundTask(HandleInboundRequestAsync(req, cancellationToken));
                }
                else if (hasMethod)
                {
                    // 入站通知（如 session/update）：顺序处理以保证事件流严格保序。
                    var notification = new JsonRpcNotification
                    {
                        Method = methodNode!.GetValue<string>(),
                        Params = root["params"],
                    };
                    await HandleInboundNotificationAsync(notification, cancellationToken).ConfigureAwait(false);
                }
                else if (hasId)
                {
                    // 出站请求的响应。
                    var id = ParseRequestId(idNode!);
                    var error = root.TryGetPropertyValue("error", out var errorNode) && errorNode is not null
                        ? AcpJson.Deserialize<JsonRpcError>(errorNode)
                        : null;
                    var response = new JsonRpcResponse
                    {
                        Id = id,
                        Result = root["result"],
                        Error = error,
                    };

                    if (_pending.TryRemove(id, out var tcs))
                    {
                        tcs.TrySetResult(response);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            terminalError = new ConnectionException($"JSON-RPC read loop failed: {ex.Message}", ex);
            _onReaderError?.Invoke(terminalError);
        }
        finally
        {
            FailAllPendingAndClose(terminalError);
        }
    }

    private void TrackInboundTask(Task task)
    {
        _inFlightInbound[task] = 0;
        _ = task.ContinueWith(
            static (completed, state) =>
            {
                var dict = (ConcurrentDictionary<Task, byte>)state!;
                dict.TryRemove(completed, out _);
            },
            _inFlightInbound,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task HandleInboundRequestAsync(JsonRpcRequest request, CancellationToken cancellationToken)
    {
        JsonRpcResponse response;
        try
        {
            if (_requestHandlers.TryGetValue(request.Method, out var handler))
            {
                var result = await handler(request, cancellationToken).ConfigureAwait(false);
                response = new JsonRpcResponse { Id = request.Id, Result = result ?? new JsonObject() };
            }
            else if (_defaultRequestHandler is not null)
            {
                var result = await _defaultRequestHandler(request, cancellationToken).ConfigureAwait(false);
                response = new JsonRpcResponse { Id = request.Id, Result = result ?? new JsonObject() };
            }
            else
            {
                response = BuildErrorResponse(
                    request.Id,
                    AcpErrorCodes.MethodNotFound,
                    $"Method '{request.Method}' is not supported by this client.");
            }
        }
        catch (NotSupportedException ex)
        {
            response = BuildErrorResponse(request.Id, AcpErrorCodes.MethodNotFound, ex.Message);
        }
        catch (NotImplementedException ex)
        {
            response = BuildErrorResponse(request.Id, AcpErrorCodes.MethodNotFound, ex.Message);
        }
        catch (ProtocolException ex)
        {
            response = BuildErrorResponse(request.Id, ex.Code, ex.Message, ex.ErrorData);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            response = BuildErrorResponse(request.Id, AcpErrorCodes.InternalError, ex.Message);
        }

        if (IsClosed)
        {
            return;
        }

        try
        {
            await WriteLineAsync(JsonSerializer.Serialize(response, AcpJson.SerializerOptions), cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            // 写回响应期间如果连接已断开，无需向外抛出未观察异常。
        }
    }

    private async Task HandleInboundNotificationAsync(JsonRpcNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (_notificationHandlers.TryGetValue(notification.Method, out var handler))
            {
                await handler(notification, cancellationToken).ConfigureAwait(false);
            }
            else if (_defaultNotificationHandler is not null)
            {
                await _defaultNotificationHandler(notification, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 正常停止。
        }
        catch (Exception ex)
        {
            _onReaderError?.Invoke(ex);
        }
    }

    private async Task WriteLineAsync(string jsonLine, CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfClosed();
            await _writer.WriteLineAsync(jsonLine.AsMemory(), cancellationToken).ConfigureAwait(false);
            await _writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private void FailAllPendingAndClose(Exception? error)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        _closedException = error ?? new ConnectionException("ACP JSON-RPC endpoint has been closed.");

        foreach (var pair in _pending)
        {
            if (_pending.TryRemove(pair.Key, out var tcs))
            {
                tcs.TrySetException(_closedException);
            }
        }

        _onClosed?.Invoke(error);
    }

    private void ThrowIfClosed()
    {
        if (IsClosed)
        {
            throw _closedException ?? new ConnectionException("ACP JSON-RPC endpoint is closed.");
        }
    }

    private static JsonRpcRequestId ParseRequestId(JsonNode idNode)
    {
        if (idNode is JsonValue value)
        {
            if (value.TryGetValue<long>(out var number))
            {
                return new JsonRpcRequestId(number);
            }

            if (value.TryGetValue<string>(out var text))
            {
                return new JsonRpcRequestId(text);
            }
        }

        return new JsonRpcRequestId(idNode.ToJsonString());
    }

    private static JsonRpcResponse BuildErrorResponse(
        JsonRpcRequestId id,
        int code,
        string message,
        JsonNode? data = null) => new()
        {
            Id = id,
            Error = new JsonRpcError
            {
                Code = code,
                Message = message,
                Data = data,
            },
        };

    private static ProtocolException CreateProtocolException(JsonRpcError error, JsonNode? requestParams)
    {
        var message = FormatErrorMessage(error);
        if (error.Code == AcpErrorCodes.AuthenticationRequired)
        {
            return new AuthenticationRequiredException(message, error.Data);
        }

        if (error.Code == AcpErrorCodes.SessionNotFound)
        {
            var sessionId = requestParams is JsonObject obj && obj["sessionId"] is JsonValue sv
                && sv.TryGetValue<string>(out var id)
                ? id
                : null;
            return new SessionNotFoundException(message, sessionId, error.Data);
        }

        return new ProtocolException(message, error.Code, error.Data);
    }

    private static string FormatErrorMessage(JsonRpcError error)
    {
        var baseMessage = string.IsNullOrWhiteSpace(error.Message)
            ? $"JSON-RPC error ({error.Code})"
            : error.Message.Trim();
        var details = ExtractErrorDetails(error.Data);
        if (string.IsNullOrWhiteSpace(details)
            || baseMessage.Contains(details, StringComparison.OrdinalIgnoreCase))
        {
            return baseMessage;
        }

        return $"{baseMessage}: {details}";
    }

    private static string? ExtractErrorDetails(JsonNode? data)
    {
        if (data is null)
        {
            return null;
        }

        if (data is JsonValue val && val.TryGetValue<string>(out var text))
        {
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }

        if (data is JsonObject obj)
        {
            foreach (var key in new[] { "details", "detail", "message", "error", "reason" })
            {
                if (obj[key] is JsonValue field && field.TryGetValue<string>(out var fieldText)
                    && !string.IsNullOrWhiteSpace(fieldText))
                {
                    return fieldText.Trim();
                }
            }
        }

        return null;
    }

    public async ValueTask DisposeAsync()
    {
        var cts = _readCts;
        var loop = _readLoopTask;
        _readCts = null;
        _readLoopTask = null;

        if (cts is not null)
        {
            try
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }
            catch
            {
                // 忽略重复取消。
            }
        }

        FailAllPendingAndClose(null);

        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch
            {
                // 读取循环在取消时结束属于预期行为。
            }
        }

        var inbound = _inFlightInbound.Keys.ToArray();
        if (inbound.Length > 0)
        {
            try
            {
                await Task.WhenAll(inbound).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
                // 释放阶段不阻塞退出。
            }
        }

        cts?.Dispose();
        _writeGate.Dispose();
    }
}
