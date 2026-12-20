using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using AcpAgentSDK.Acp;
using AcpAgentSDK.Internal.Acp;

namespace AcpAgentSDK;

/// <summary>
/// 基于任意 <see cref="TextReader"/>/<see cref="TextWriter"/> 文本流的 ACP 协议传输层。
/// 既可被 <see cref="AcpSubprocessTransport"/> 复用，也可直接用于内存管道测试、SSH 隧道或自定义桥接。
/// </summary>
public sealed class AcpStreamTransport : IAcpTransport
{
    private readonly TextReader _reader;
    private readonly TextWriter _writer;
    private readonly AcpAgentOptions _options;
    private readonly Func<string>? _diagnosticsProvider;
    private readonly string _transportType;

    private readonly SemaphoreSlim _turnGate = new(1, 1);
    private readonly object _stateGate = new();
    private readonly AcpTurnAccumulator _accumulator = new();

    private Channel<AgentMessage>? _messages;
    private Channel<Exception>? _errors;
    private AcpJsonRpcEndpoint? _endpoint;
    private AcpInitializeResponse? _initResponse;
    private SessionSnapshot? _sessionSnapshot;
    private IReadOnlyList<SlashCommand> _slashCommands = Array.Empty<SlashCommand>();
    private string _sessionId = "";
    private string _currentModel = "";
    private string _currentMode = "";
    private bool _usesConfigOptionModel;
    private string _modelConfigId = "model";
    private IReadOnlyList<ModelInfo> _configOptionModels = Array.Empty<ModelInfo>();
    private Task? _activePromptTask;
    private bool _connected;
    private bool _closed;

    public AcpStreamTransport(
        TextReader reader,
        TextWriter writer,
        AcpAgentOptions? options = null,
        string transportType = "acp-stream",
        Func<string>? diagnosticsProvider = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(writer);

        _reader = reader;
        _writer = writer;
        _options = (options ?? new AcpAgentOptions()).Clone();
        _options.Validate();
        _transportType = transportType;
        _diagnosticsProvider = diagnosticsProvider;
    }

    public string TransportType => _transportType;

    public string SessionId
    {
        get
        {
            lock (_stateGate)
            {
                return _sessionId;
            }
        }
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        var messages = Channel.CreateBounded<AgentMessage>(new BoundedChannelOptions(256)
        {
            SingleReader = false,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
        var errors = Channel.CreateBounded<Exception>(new BoundedChannelOptions(8)
        {
            SingleReader = false,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });

        var endpoint = new AcpJsonRpcEndpoint(
            _reader,
            _writer,
            maxLineChars: _options.MaxBufferSize,
            diagnosticsProvider: _diagnosticsProvider,
            onReaderError: ex => errors.Writer.TryWrite(ex),
            onClosed: err =>
            {
                if (err is not null)
                {
                    errors.Writer.TryWrite(err);
                }

                messages.Writer.TryComplete();
                errors.Writer.TryComplete();
            });

        RegisterHandlers(endpoint, messages.Writer);

        lock (_stateGate)
        {
            _messages = messages;
            _errors = errors;
            _endpoint = endpoint;
            _closed = false;
        }

        endpoint.Start();

        try
        {
            // 1. ACP initialize 握手
            var initRequest = BuildInitializeRequest();
            var initResponse = await SendControlRequestAsync<AcpInitializeRequest, AcpInitializeResponse>(
                endpoint,
                AcpAgentMethods.Initialize,
                initRequest,
                cancellationToken).ConfigureAwait(false)
                ?? new AcpInitializeResponse { ProtocolVersion = _options.ProtocolVersion };

            lock (_stateGate)
            {
                _initResponse = initResponse;
            }

            // 2. 创建或加载会话（若启用了自动认证，遇到 -32000 自动认证并重试一次）
            SessionSnapshot snapshot;
            try
            {
                snapshot = await CreateOrResumeInitialSessionAsync(endpoint, cancellationToken).ConfigureAwait(false);
            }
            catch (AuthenticationRequiredException) when (!string.IsNullOrWhiteSpace(_options.AutoAuthenticateMethodId))
            {
                await AuthenticateInternalAsync(endpoint, _options.AutoAuthenticateMethodId!, cancellationToken)
                    .ConfigureAwait(false);
                snapshot = await CreateOrResumeInitialSessionAsync(endpoint, cancellationToken).ConfigureAwait(false);
            }

            ApplySnapshot(snapshot);

            // 3. 如用户指定了初始模型或模式，则在连接完成前应用
            if (!string.IsNullOrWhiteSpace(_options.Model)
                && !IsModelAlreadyActive(_options.Model!, snapshot.CurrentModelId))
            {
                await SetModelInternalAsync(endpoint, snapshot.SessionId, _options.Model!, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(_options.PermissionMode)
                && !string.Equals(_options.PermissionMode, snapshot.CurrentModeId, StringComparison.Ordinal))
            {
                await SetModeInternalAsync(endpoint, snapshot.SessionId, _options.PermissionMode!, cancellationToken)
                    .ConfigureAwait(false);
            }

            lock (_stateGate)
            {
                _connected = true;
            }

            // 发射 init 系统事件，方便 UI 立即获知会话 ID、可用模型与模式列表。
            await messages.Writer.WriteAsync(
                new SystemMessage
                {
                    Subtype = "init",
                    SessionId = SessionId,
                    Data = BuildServerInfoObject(),
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await CloseAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task SendPromptAsync(PromptInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        var (endpoint, messages, errors) = GetLiveEndpoint();

        await _turnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var sessionId = string.IsNullOrWhiteSpace(input.SessionId) ? SessionId : input.SessionId!;
            if (string.IsNullOrEmpty(sessionId))
            {
                throw new ConnectionException("No active ACP session.");
            }

            _accumulator.Reset();

            var promptArray = new JsonArray();
            foreach (var part in input.Parts)
            {
                promptArray.Add(part.ToAcpJson());
            }

            var request = new AcpPromptRequest
            {
                SessionId = sessionId,
                Prompt = promptArray,
                Meta = input.Meta is null ? null : (JsonObject)input.Meta.DeepClone(),
            };

            var sw = Stopwatch.StartNew();

            // StartRequestAsync 仅等待 JSON 写入完毕即返回；回合响应不绑定发送令牌，
            // 而是持续等待 Agent 完成或通过 InterruptAsync(session/cancel) / CloseAsync 结束。
            var responseTask = await endpoint.StartRequestAsync(
                AcpAgentMethods.SessionPrompt,
                AcpJson.SerializeToNode(request),
                writeCancellationToken: cancellationToken,
                responseCancellationToken: CancellationToken.None).ConfigureAwait(false);

            _activePromptTask = CompletePromptTurnAsync(responseTask, sessionId, sw, messages.Writer, errors.Writer);
        }
        catch
        {
            _turnGate.Release();
            throw;
        }
    }

    public (ChannelReader<AgentMessage> Messages, ChannelReader<Exception> Errors) ReceiveMessages()
    {
        lock (_stateGate)
        {
            if (_messages is null || _errors is null)
            {
                var emptyMsg = Channel.CreateBounded<AgentMessage>(1);
                var emptyErr = Channel.CreateBounded<Exception>(1);
                emptyMsg.Writer.TryComplete();
                emptyErr.Writer.TryComplete();
                return (emptyMsg.Reader, emptyErr.Reader);
            }

            return (_messages.Reader, _errors.Reader);
        }
    }

    public async Task InterruptAsync(CancellationToken cancellationToken = default)
    {
        var (endpoint, _, _) = GetLiveEndpoint();
        var sessionId = SessionId;
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        await endpoint.SendNotificationAsync(
            AcpAgentMethods.SessionCancel,
            new AcpCancelNotification { SessionId = sessionId },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task SetModelAsync(string? model, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return;
        }

        var (endpoint, _, _) = GetLiveEndpoint();
        await SetModelInternalAsync(endpoint, SessionId, model, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetPermissionModeAsync(string mode, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mode);
        var (endpoint, _, _) = GetLiveEndpoint();
        await SetModeInternalAsync(endpoint, SessionId, mode, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AcpSessionInfo>> ListSessionsAsync(
        SessionListOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var (endpoint, _, _) = GetLiveEndpoint();

        var request = new AcpListSessionsRequest
        {
            Cwd = string.IsNullOrWhiteSpace(options?.Directory) ? null : options.Directory,
            Cursor = string.IsNullOrWhiteSpace(options?.Cursor) ? null : options.Cursor,
        };

        var response = await SendControlRequestAsync<AcpListSessionsRequest, AcpListSessionsResponse>(
            endpoint,
            AcpAgentMethods.SessionList,
            request,
            cancellationToken).ConfigureAwait(false);

        if (response is null || response.Sessions.Length == 0)
        {
            return Array.Empty<AcpSessionInfo>();
        }

        var result = new List<AcpSessionInfo>(response.Sessions.Length);
        foreach (var item in response.Sessions)
        {
            DateTimeOffset? updatedAt = null;
            if (!string.IsNullOrWhiteSpace(item.UpdatedAt)
                && DateTimeOffset.TryParse(item.UpdatedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
            {
                updatedAt = parsed;
            }

            result.Add(new AcpSessionInfo
            {
                SessionId = item.SessionId,
                WorkingDirectory = item.Cwd,
                Title = item.Title,
                UpdatedAt = updatedAt,
                RawMeta = item.Meta is null ? null : (JsonObject)item.Meta.DeepClone(),
            });

            if (options?.Limit is { } limit && limit > 0 && result.Count >= limit)
            {
                break;
            }
        }

        return result;
    }

    public async Task<SessionSnapshot> LoadSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var (endpoint, _, _) = GetLiveEndpoint();

        var response = await SendControlRequestAsync<AcpLoadSessionRequest, AcpLoadSessionResponse>(
            endpoint,
            ResolveResumeMethod(),
            new AcpLoadSessionRequest
            {
                SessionId = sessionId,
                Cwd = ResolveCwd(_options.Cwd),
                McpServers = BuildMcpServersJson(),
            },
            cancellationToken).ConfigureAwait(false);

        var snapshot = ToSessionSnapshot(sessionId, response?.Models, response?.Modes, response?.ConfigOptions, response?.Meta);
        ApplySnapshot(snapshot, response?.ConfigOptions is not null, response?.ConfigOptions);
        return snapshot;
    }

    public async Task<SessionSnapshot> NewSessionAsync(string? cwd = null, CancellationToken cancellationToken = default)
    {
        var (endpoint, _, _) = GetLiveEndpoint();

        var response = await SendControlRequestAsync<AcpNewSessionRequest, AcpNewSessionResponse>(
            endpoint,
            AcpAgentMethods.SessionNew,
            new AcpNewSessionRequest
            {
                Cwd = ResolveCwd(cwd ?? _options.Cwd),
                McpServers = BuildMcpServersJson(),
            },
            cancellationToken).ConfigureAwait(false)
            ?? throw new ProtocolException("Agent returned null response for session/new.", AcpErrorCodes.InternalError);

        var snapshot = ToSessionSnapshot(response.SessionId, response.Models, response.Modes, response.ConfigOptions, response.Meta);
        ApplySnapshot(snapshot, response.ConfigOptions is not null, response.ConfigOptions);
        return snapshot;
    }

    public async Task AuthenticateAsync(string methodId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(methodId);
        var (endpoint, _, _) = GetLiveEndpoint();
        await AuthenticateInternalAsync(endpoint, methodId, cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<SlashCommand>> GetSlashCommandsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_stateGate)
        {
            return Task.FromResult(_slashCommands);
        }
    }

    public Task<JsonObject> GetServerInfoAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_stateGate)
        {
            if (!_connected)
            {
                throw ConnectionException.NotConnected();
            }

            return Task.FromResult(BuildServerInfoObject());
        }
    }

    public async Task CloseAsync()
    {
        AcpJsonRpcEndpoint? endpoint;
        Channel<AgentMessage>? messages;
        Channel<Exception>? errors;
        Task? activePrompt;
        string sessionId;
        bool supportsSessionClose;

        lock (_stateGate)
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            _connected = false;
            endpoint = _endpoint;
            messages = _messages;
            errors = _errors;
            activePrompt = _activePromptTask;
            sessionId = _sessionId;
            supportsSessionClose = _initResponse?.AgentCapabilities?.SessionCapabilities?.Close is not null;
            _endpoint = null;
        }

        if (endpoint is not null)
        {
            if (supportsSessionClose && !string.IsNullOrEmpty(sessionId))
            {
                try
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await endpoint.SendRequestAsync(
                        AcpAgentMethods.SessionClose,
                        AcpJson.SerializeToNode(new AcpCloseSessionRequest { SessionId = sessionId }),
                        closeCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // 关闭阶段最佳努力通知 Agent 释放会话，忽略网络或进程已退出异常。
                }
            }

            await endpoint.DisposeAsync().ConfigureAwait(false);
        }

        if (activePrompt is not null)
        {
            try
            {
                await activePrompt.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
                // 关闭阶段忽略被中止的回合任务。
            }
        }

        messages?.Writer.TryComplete();
        errors?.Writer.TryComplete();
    }

    private async Task CompletePromptTurnAsync(
        Task<JsonNode?> responseTask,
        string sessionId,
        Stopwatch stopwatch,
        ChannelWriter<AgentMessage> messagesWriter,
        ChannelWriter<Exception> errorsWriter)
    {
        try
        {
            var resultNode = await responseTask.ConfigureAwait(false);
            stopwatch.Stop();

            var promptResp = AcpJson.Deserialize<AcpPromptResponse>(resultNode) ?? new AcpPromptResponse();
            var model = CurrentModel;
            var (assistant, fullText, accUsage, accRawUsage) = _accumulator.BuildFinalAssistant(
                sessionId,
                model,
                promptResp.StopReason);

            var respUsage = AcpUpdateTranslator.ParseUsage(promptResp.Usage);
            var finalUsage = respUsage ?? accUsage;
            var finalRawUsage = promptResp.Usage is not null
                ? (JsonObject)promptResp.Usage.DeepClone()
                : accRawUsage;

            if (assistant is not null)
            {
                await messagesWriter.WriteAsync(assistant).ConfigureAwait(false);
            }

            var isCancelled = string.Equals(promptResp.StopReason, StopReasons.Cancelled, StringComparison.OrdinalIgnoreCase);
            await messagesWriter.WriteAsync(new ResultMessage
            {
                SessionId = sessionId,
                Subtype = isCancelled ? "cancelled" : "success",
                StopReason = promptResp.StopReason,
                IsError = false,
                DurationMs = (int)stopwatch.ElapsedMilliseconds,
                NumTurns = 1,
                Result = fullText,
                Usage = finalUsage,
                RawUsage = finalRawUsage,
                RawMeta = promptResp.Meta is null ? null : (JsonObject)promptResp.Meta.DeepClone(),
            }).ConfigureAwait(false);
        }
        catch (ProtocolException ex)
        {
            stopwatch.Stop();
            var (assistant, _, accUsage, accRawUsage) = _accumulator.BuildFinalAssistant(sessionId, CurrentModel, null);
            if (assistant is not null)
            {
                messagesWriter.TryWrite(assistant);
            }

            // 协议错误（如未认证 -32000、会话不存在 -32002）通过 ResultMessage(IsError=true) 返回给当前回合。
            messagesWriter.TryWrite(new ResultMessage
            {
                SessionId = sessionId,
                Subtype = ex.ErrorType,
                StopReason = "error",
                IsError = true,
                DurationMs = (int)stopwatch.ElapsedMilliseconds,
                Errors = new List<string> { ex.Message },
                Usage = accUsage,
                RawUsage = accRawUsage,
            });
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            messagesWriter.TryWrite(new ResultMessage
            {
                SessionId = sessionId,
                Subtype = "cancelled",
                StopReason = StopReasons.Cancelled,
                IsError = false,
                DurationMs = (int)stopwatch.ElapsedMilliseconds,
            });
        }
        catch (Exception ex)
        {
            errorsWriter.TryWrite(ex);
        }
        finally
        {
            _turnGate.Release();
        }
    }

    private void RegisterHandlers(AcpJsonRpcEndpoint endpoint, ChannelWriter<AgentMessage> messagesWriter)
    {
        endpoint.SetNotificationHandler(AcpClientMethods.SessionUpdate, async (notification, ct) =>
        {
            if (notification.Params is not JsonObject paramObj)
            {
                return;
            }

            var sessionId = AcpUpdateTranslator.GetString(paramObj, "sessionId") ?? SessionId;
            if (paramObj["update"] is not JsonObject updateObj)
            {
                return;
            }

            await HandleSessionUpdateAsync(sessionId, updateObj, messagesWriter, ct).ConfigureAwait(false);
        });

        endpoint.SetRequestHandler(AcpClientMethods.SessionRequestPermission, async (request, ct) =>
        {
            var req = AcpJson.Deserialize<AcpRequestPermissionRequest>(request.Params)
                ?? new AcpRequestPermissionRequest();
            var response = await HandlePermissionRequestAsync(req, ct).ConfigureAwait(false);
            return AcpJson.SerializeToNode(response);
        });

        if (_options.FileSystemHandler is { } fsHandler)
        {
            endpoint.SetRequestHandler(AcpClientMethods.FsReadTextFile, async (request, ct) =>
            {
                var req = AcpJson.Deserialize<AcpReadTextFileRequest>(request.Params)
                    ?? throw new ProtocolException("Missing params for fs/read_text_file.", AcpErrorCodes.InvalidParams);
                var resp = await fsHandler.ReadTextFileAsync(req, ct).ConfigureAwait(false);
                return AcpJson.SerializeToNode(resp);
            });

            endpoint.SetRequestHandler(AcpClientMethods.FsWriteTextFile, async (request, ct) =>
            {
                var req = AcpJson.Deserialize<AcpWriteTextFileRequest>(request.Params)
                    ?? throw new ProtocolException("Missing params for fs/write_text_file.", AcpErrorCodes.InvalidParams);
                var resp = await fsHandler.WriteTextFileAsync(req, ct).ConfigureAwait(false);
                return AcpJson.SerializeToNode(resp);
            });
        }

        if (_options.TerminalHandler is { } termHandler)
        {
            endpoint.SetRequestHandler(AcpClientMethods.TerminalCreate, async (request, ct) =>
            {
                var req = AcpJson.Deserialize<AcpCreateTerminalRequest>(request.Params)
                    ?? throw new ProtocolException("Missing params for terminal/create.", AcpErrorCodes.InvalidParams);
                var resp = await termHandler.CreateTerminalAsync(req, ct).ConfigureAwait(false);
                return AcpJson.SerializeToNode(resp);
            });

            endpoint.SetRequestHandler(AcpClientMethods.TerminalOutput, async (request, ct) =>
            {
                var req = AcpJson.Deserialize<AcpTerminalOutputRequest>(request.Params)
                    ?? throw new ProtocolException("Missing params for terminal/output.", AcpErrorCodes.InvalidParams);
                var resp = await termHandler.GetTerminalOutputAsync(req, ct).ConfigureAwait(false);
                return AcpJson.SerializeToNode(resp);
            });

            endpoint.SetRequestHandler(AcpClientMethods.TerminalWaitForExit, async (request, ct) =>
            {
                var req = AcpJson.Deserialize<AcpWaitForTerminalExitRequest>(request.Params)
                    ?? throw new ProtocolException("Missing params for terminal/wait_for_exit.", AcpErrorCodes.InvalidParams);
                var resp = await termHandler.WaitForTerminalExitAsync(req, ct).ConfigureAwait(false);
                return AcpJson.SerializeToNode(resp);
            });

            endpoint.SetRequestHandler(AcpClientMethods.TerminalKill, async (request, ct) =>
            {
                var req = AcpJson.Deserialize<AcpKillTerminalCommandRequest>(request.Params)
                    ?? throw new ProtocolException("Missing params for terminal/kill.", AcpErrorCodes.InvalidParams);
                var resp = await termHandler.KillTerminalAsync(req, ct).ConfigureAwait(false);
                return AcpJson.SerializeToNode(resp);
            });

            endpoint.SetRequestHandler(AcpClientMethods.TerminalRelease, async (request, ct) =>
            {
                var req = AcpJson.Deserialize<AcpReleaseTerminalRequest>(request.Params)
                    ?? throw new ProtocolException("Missing params for terminal/release.", AcpErrorCodes.InvalidParams);
                var resp = await termHandler.ReleaseTerminalAsync(req, ct).ConfigureAwait(false);
                return AcpJson.SerializeToNode(resp);
            });
        }
    }

    private async Task HandleSessionUpdateAsync(
        string sessionId,
        JsonObject update,
        ChannelWriter<AgentMessage> messagesWriter,
        CancellationToken cancellationToken)
    {
        var updateType = AcpUpdateTranslator.GetString(update, "sessionUpdate") ?? "";
        switch (updateType)
        {
            case "agent_message_chunk":
            {
                var block = AcpUpdateTranslator.ParseContentBlock(update["content"] as JsonObject);
                if (block is TextBlock textBlock)
                {
                    _accumulator.AppendText(textBlock.Text);
                }
                else
                {
                    _accumulator.AddBlock(block);
                }

                if (_options.IncludePartialMessages)
                {
                    await messagesWriter.WriteAsync(
                        new StreamEvent
                        {
                            SessionId = sessionId,
                            EventKind = "text_delta",
                            Text = block is TextBlock tb ? tb.Text : null,
                            Content = block,
                            Event = (JsonObject)update.DeepClone(),
                        },
                        cancellationToken).ConfigureAwait(false);
                }

                break;
            }

            case "agent_thought_chunk":
            {
                var block = AcpUpdateTranslator.ParseContentBlock(update["content"] as JsonObject);
                var text = block is TextBlock tb ? tb.Text : null;
                if (!string.IsNullOrEmpty(text))
                {
                    _accumulator.AppendThinking(text);
                }

                if (_options.IncludePartialMessages)
                {
                    await messagesWriter.WriteAsync(
                        new StreamEvent
                        {
                            SessionId = sessionId,
                            EventKind = "thinking_delta",
                            Text = text,
                            Content = block,
                            Event = (JsonObject)update.DeepClone(),
                        },
                        cancellationToken).ConfigureAwait(false);
                }

                break;
            }

            case "user_message_chunk":
            {
                var block = AcpUpdateTranslator.ParseContentBlock(update["content"] as JsonObject);
                await messagesWriter.WriteAsync(
                    new UserMessage
                    {
                        SessionId = sessionId,
                        Content = new List<ContentBlock> { block },
                    },
                    cancellationToken).ConfigureAwait(false);
                break;
            }

            case "tool_call":
            {
                var toolMsg = AcpUpdateTranslator.ParseToolCall(sessionId, update, isUpdate: false);
                var inputObj = toolMsg.RawInput as JsonObject ?? new JsonObject();
                _accumulator.AddBlock(new ToolUseBlock
                {
                    ToolUseId = toolMsg.ToolCallId,
                    Name = ResolveDisplayToolName(toolMsg.Kind, toolMsg.Title),
                    Title = toolMsg.Title ?? "",
                    Kind = toolMsg.Kind ?? "",
                    Input = inputObj,
                    Locations = new List<ToolLocation>(toolMsg.Locations),
                });

                await messagesWriter.WriteAsync(toolMsg, cancellationToken).ConfigureAwait(false);
                break;
            }

            case "tool_call_update":
            {
                var toolMsg = AcpUpdateTranslator.ParseToolCall(sessionId, update, isUpdate: true);
                if (string.Equals(toolMsg.Status, "completed", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(toolMsg.Status, "failed", StringComparison.OrdinalIgnoreCase))
                {
                    _accumulator.AddBlock(new ToolResultBlock
                    {
                        ToolUseId = toolMsg.ToolCallId,
                        Status = toolMsg.Status ?? "",
                        Content = toolMsg.RawOutput?.DeepClone(),
                        Diffs = new List<ToolDiff>(toolMsg.Diffs),
                        IsError = string.Equals(toolMsg.Status, "failed", StringComparison.OrdinalIgnoreCase),
                    });
                }

                await messagesWriter.WriteAsync(toolMsg, cancellationToken).ConfigureAwait(false);
                break;
            }

            case "plan":
            {
                var planMsg = AcpUpdateTranslator.ParsePlan(sessionId, update);
                await messagesWriter.WriteAsync(planMsg, cancellationToken).ConfigureAwait(false);
                break;
            }

            case "available_commands_update":
            {
                var commands = AcpUpdateTranslator.ParseAvailableCommands(update);
                lock (_stateGate)
                {
                    _slashCommands = commands;
                }

                await messagesWriter.WriteAsync(
                    new SystemMessage
                    {
                        Subtype = "available_commands_update",
                        SessionId = sessionId,
                        Data = (JsonObject)update.DeepClone(),
                    },
                    cancellationToken).ConfigureAwait(false);
                break;
            }

            case "current_mode_update":
            {
                var modeId = AcpUpdateTranslator.GetString(update, "currentModeId");
                if (!string.IsNullOrEmpty(modeId))
                {
                    lock (_stateGate)
                    {
                        _currentMode = modeId;
                    }
                }

                await messagesWriter.WriteAsync(
                    new SystemMessage
                    {
                        Subtype = "current_mode_update",
                        SessionId = sessionId,
                        Data = (JsonObject)update.DeepClone(),
                    },
                    cancellationToken).ConfigureAwait(false);
                break;
            }

            case "usage_update":
            {
                var usageObj = update["usage"] as JsonObject ?? update;
                var usage = AcpUpdateTranslator.ParseUsage(usageObj);
                _accumulator.RecordUsage(usage, usageObj);

                await messagesWriter.WriteAsync(
                    new SystemMessage
                    {
                        Subtype = "usage_update",
                        SessionId = sessionId,
                        Data = (JsonObject)update.DeepClone(),
                    },
                    cancellationToken).ConfigureAwait(false);
                break;
            }

            case "config_option_update":
            {
                if (update["configOptions"] is JsonArray configOptions)
                {
                    UpdateModelConfigCache(configOptions);
                }

                await messagesWriter.WriteAsync(
                    new SystemMessage
                    {
                        Subtype = "config_option_update",
                        SessionId = sessionId,
                        Data = (JsonObject)update.DeepClone(),
                    },
                    cancellationToken).ConfigureAwait(false);
                break;
            }

            default:
            {
                // 向前兼容：不因未知 sessionUpdate 抛异常，保留原始 JSON 作为 RawMessage 透传。
                await messagesWriter.WriteAsync(
                    new RawMessage
                    {
                        SessionId = sessionId,
                        MessageType = updateType.Length > 0 ? updateType : "unknown_session_update",
                        Data = (JsonObject)update.DeepClone(),
                    },
                    cancellationToken).ConfigureAwait(false);
                break;
            }
        }
    }

    private async Task<AcpRequestPermissionResponse> HandlePermissionRequestAsync(
        AcpRequestPermissionRequest request,
        CancellationToken cancellationToken)
    {
        var toolCall = request.ToolCall ?? new JsonObject();
        var title = AcpUpdateTranslator.GetString(toolCall, "title") ?? "Tool execution";
        var kind = AcpUpdateTranslator.GetString(toolCall, "kind") ?? "";
        var toolCallId = AcpUpdateTranslator.GetString(toolCall, "toolCallId") ?? "";
        var toolName = ResolveDisplayToolName(kind, title);
        var input = toolCall["rawInput"] as JsonObject ?? new JsonObject();

        var options = request.Options.Select(o => new PermissionOptionInfo
        {
            OptionId = o.OptionId,
            Name = o.Name,
            Kind = o.Kind,
        }).ToArray();

        PermissionResult? decision;
        if (_options.CanUseTool is { } callback)
        {
            var context = new ToolPermissionContext
            {
                SessionId = string.IsNullOrEmpty(request.SessionId) ? SessionId : request.SessionId,
                ToolCallId = toolCallId,
                Title = title,
                Kind = kind,
                Options = options,
                RawToolCall = (JsonObject)toolCall.DeepClone(),
            };

            decision = await callback(toolName, (JsonObject)input.DeepClone(), context, cancellationToken)
                .ConfigureAwait(false);
        }
        else if (_options.AutoApprovePermissions)
        {
            decision = new PermissionResultAllow();
        }
        else
        {
            decision = new PermissionResultDeny { Cancel = true };
        }

        return new AcpRequestPermissionResponse
        {
            Outcome = MapPermissionOutcome(decision, options),
        };
    }

    internal static AcpPermissionOutcome MapPermissionOutcome(
        PermissionResult? decision,
        IReadOnlyList<PermissionOptionInfo> options)
    {
        if (decision is PermissionResultAllow allow)
        {
            if (!string.IsNullOrEmpty(allow.OptionId))
            {
                return AcpPermissionOutcome.Selected(allow.OptionId);
            }

            var preferredKind = allow.AllowAlways ? PermissionOptionKinds.AllowAlways : PermissionOptionKinds.AllowOnce;
            var fallbackKind = allow.AllowAlways ? PermissionOptionKinds.AllowOnce : PermissionOptionKinds.AllowAlways;

            var matched = options.FirstOrDefault(o => string.Equals(o.Kind, preferredKind, StringComparison.Ordinal))
                ?? options.FirstOrDefault(o => string.Equals(o.Kind, fallbackKind, StringComparison.Ordinal))
                ?? options.FirstOrDefault();

            return matched is not null
                ? AcpPermissionOutcome.Selected(matched.OptionId)
                : AcpPermissionOutcome.Cancelled();
        }

        if (decision is PermissionResultDeny deny && !deny.Cancel)
        {
            if (!string.IsNullOrEmpty(deny.OptionId))
            {
                return AcpPermissionOutcome.Selected(deny.OptionId);
            }

            var preferredKind = deny.RejectAlways ? PermissionOptionKinds.RejectAlways : PermissionOptionKinds.RejectOnce;
            var fallbackKind = deny.RejectAlways ? PermissionOptionKinds.RejectOnce : PermissionOptionKinds.RejectAlways;

            var matched = options.FirstOrDefault(o => string.Equals(o.Kind, preferredKind, StringComparison.Ordinal))
                ?? options.FirstOrDefault(o => string.Equals(o.Kind, fallbackKind, StringComparison.Ordinal));

            if (matched is not null)
            {
                return AcpPermissionOutcome.Selected(matched.OptionId);
            }
        }

        return AcpPermissionOutcome.Cancelled();
    }

    private async Task<SessionSnapshot> CreateOrResumeInitialSessionAsync(
        AcpJsonRpcEndpoint endpoint,
        CancellationToken cancellationToken)
    {
        var cwd = ResolveCwd(_options.Cwd);
        var mcpServers = BuildMcpServersJson();

        if (!string.IsNullOrWhiteSpace(_options.Resume))
        {
            var loadResp = await SendControlRequestAsync<AcpLoadSessionRequest, AcpLoadSessionResponse>(
                endpoint,
                ResolveResumeMethod(),
                new AcpLoadSessionRequest
                {
                    SessionId = _options.Resume!,
                    Cwd = cwd,
                    McpServers = mcpServers,
                },
                cancellationToken).ConfigureAwait(false);

            var loadSnapshot = ToSessionSnapshot(_options.Resume!, loadResp?.Models, loadResp?.Modes, loadResp?.ConfigOptions, loadResp?.Meta);
            ApplySnapshot(loadSnapshot, loadResp?.ConfigOptions is not null, loadResp?.ConfigOptions);
            return loadSnapshot;
        }

        var newResp = await SendControlRequestAsync<AcpNewSessionRequest, AcpNewSessionResponse>(
            endpoint,
            AcpAgentMethods.SessionNew,
            new AcpNewSessionRequest
            {
                Cwd = cwd,
                McpServers = mcpServers,
            },
            cancellationToken).ConfigureAwait(false)
            ?? throw new ProtocolException("Agent returned null response for session/new.", AcpErrorCodes.InternalError);

        var newSnapshot = ToSessionSnapshot(newResp.SessionId, newResp.Models, newResp.Modes, newResp.ConfigOptions, newResp.Meta);
        ApplySnapshot(newSnapshot, newResp.ConfigOptions is not null, newResp.ConfigOptions);
        return newSnapshot;
    }

    private string ResolveResumeMethod()
    {
        lock (_stateGate)
        {
            var caps = _initResponse?.AgentCapabilities;
            // 优先使用无重放的 session/resume（Codex/DSH 均支持），避免大历史会话在恢复时经 stdio 重放数十 MB 旧通知；
            // 仅支持 loadSession 的引擎（如 agy acp）继续走 session/load。
            if (caps?.SessionCapabilities?.Resume is not null)
            {
                return AcpAgentMethods.SessionResume;
            }
        }

        return AcpAgentMethods.SessionLoad;
    }

    private async Task AuthenticateInternalAsync(
        AcpJsonRpcEndpoint endpoint,
        string methodId,
        CancellationToken cancellationToken)
    {
        await SendControlRequestAsync<AcpAuthenticateRequest, AcpAuthenticateResponse>(
            endpoint,
            AcpAgentMethods.Authenticate,
            new AcpAuthenticateRequest { MethodId = methodId },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task SetModelInternalAsync(
        AcpJsonRpcEndpoint endpoint,
        string sessionId,
        string modelId,
        CancellationToken cancellationToken)
    {
        bool useConfigOption;
        string configId;
        string resolvedConfigValue;
        lock (_stateGate)
        {
            useConfigOption = _usesConfigOptionModel;
            configId = _modelConfigId;
            resolvedConfigValue = ResolveConfigOptionModelValueLocked(modelId);
        }

        if (useConfigOption)
        {
            await SetModelViaConfigOptionAsync(endpoint, sessionId, configId, resolvedConfigValue, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        try
        {
            await SendControlRequestAsync(
                endpoint,
                AcpAgentMethods.SessionSetModel,
                AcpJson.SerializeToNode(new AcpSetSessionModelRequest
                {
                    SessionId = sessionId,
                    ModelId = modelId,
                }),
                cancellationToken).ConfigureAwait(false);

            lock (_stateGate)
            {
                _currentModel = modelId;
            }
        }
        catch (ProtocolException ex) when (ex.Code == AcpErrorCodes.MethodNotFound)
        {
            await SetModelViaConfigOptionAsync(endpoint, sessionId, configId, resolvedConfigValue, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task SetModelViaConfigOptionAsync(
        AcpJsonRpcEndpoint endpoint,
        string sessionId,
        string configId,
        string value,
        CancellationToken cancellationToken)
    {
        var result = await SendControlRequestAsync(
            endpoint,
            AcpAgentMethods.SessionSetConfigOption,
            AcpJson.SerializeToNode(new AcpSetConfigOptionRequest
            {
                SessionId = sessionId,
                ConfigId = configId,
                Value = value,
            }),
            cancellationToken).ConfigureAwait(false);

        if (result is JsonObject obj && obj["configOptions"] is JsonArray updatedOptions)
        {
            UpdateModelConfigCache(updatedOptions);
        }

        lock (_stateGate)
        {
            _usesConfigOptionModel = true;
            _currentModel = value;
        }
    }

    private async Task SetModeInternalAsync(
        AcpJsonRpcEndpoint endpoint,
        string sessionId,
        string modeId,
        CancellationToken cancellationToken)
    {
        await SendControlRequestAsync(
            endpoint,
            AcpAgentMethods.SessionSetMode,
            AcpJson.SerializeToNode(new AcpSetSessionModeRequest
            {
                SessionId = sessionId,
                ModeId = modeId,
            }),
            cancellationToken).ConfigureAwait(false);

        lock (_stateGate)
        {
            _currentMode = modeId;
        }
    }

    private AcpInitializeRequest BuildInitializeRequest()
    {
        var capabilities = new AcpClientCapabilities
        {
            Fs = _options.FileSystemHandler is null
                ? null
                : new AcpFileSystemCapability
                {
                    ReadTextFile = true,
                    WriteTextFile = true,
                },
            Terminal = _options.TerminalHandler is null ? null : true,
        };

        return new AcpInitializeRequest
        {
            ProtocolVersion = _options.ProtocolVersion,
            ClientCapabilities = capabilities,
            ClientInfo = new AcpImplementation
            {
                Name = _options.ClientName,
                Version = _options.ClientVersion,
            },
        };
    }

    private JsonArray BuildMcpServersJson()
    {
        var array = new JsonArray();
        foreach (var server in _options.McpServers)
        {
            array.Add(server.ToAcpJson());
        }

        return array;
    }

    private void ApplySnapshot(SessionSnapshot snapshot, bool usesConfigOptionModel = false, JsonArray? configOptions = null)
    {
        lock (_stateGate)
        {
            _sessionSnapshot = snapshot;
            _sessionId = snapshot.SessionId;
            if (!string.IsNullOrEmpty(snapshot.CurrentModelId))
            {
                _currentModel = snapshot.CurrentModelId;
            }

            if (!string.IsNullOrEmpty(snapshot.CurrentModeId))
            {
                _currentMode = snapshot.CurrentModeId;
            }

            if (usesConfigOptionModel)
            {
                _usesConfigOptionModel = true;
            }
        }

        if (configOptions is not null)
        {
            UpdateModelConfigCache(configOptions);
        }
    }

    private void UpdateModelConfigCache(JsonArray configOptions)
    {
        if (!TryExtractModelConfigOption(configOptions, out var configId, out var currentValue, out var models))
        {
            return;
        }

        lock (_stateGate)
        {
            _usesConfigOptionModel = true;
            _modelConfigId = configId;
            _configOptionModels = models;
            if (!string.IsNullOrEmpty(currentValue))
            {
                _currentModel = currentValue;
            }
        }
    }

    private bool IsModelAlreadyActive(string requestedModel, string? snapshotCurrentModel)
    {
        var trimmed = requestedModel.Trim();
        var current = CurrentModel;
        if (string.Equals(trimmed, current, StringComparison.Ordinal)
            || string.Equals(trimmed, snapshotCurrentModel, StringComparison.Ordinal))
        {
            return true;
        }

        return (!string.IsNullOrEmpty(current) && TryMatchModelOptionValue(current, trimmed))
            || (!string.IsNullOrEmpty(snapshotCurrentModel) && TryMatchModelOptionValue(snapshotCurrentModel, trimmed));
    }

    private string ResolveConfigOptionModelValueLocked(string requestedModel)
    {
        var trimmed = requestedModel.Trim();
        if (_configOptionModels.Count == 0)
        {
            return trimmed;
        }

        foreach (var item in _configOptionModels)
        {
            if (string.Equals(item.ModelId, trimmed, StringComparison.Ordinal))
            {
                return item.ModelId;
            }
        }

        // 兼容 DSH 等以 JSON 数组字符串 ["provider","model"] 作为不透明选项值的引擎。
        foreach (var item in _configOptionModels)
        {
            if (TryMatchModelOptionValue(item.ModelId, trimmed)
                || string.Equals(item.Name, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return item.ModelId;
            }
        }

        return trimmed;
    }

    private static bool TryMatchModelOptionValue(string optionValue, string requestedModel)
    {
        if (!optionValue.StartsWith('['))
        {
            return false;
        }

        try
        {
            if (JsonNode.Parse(optionValue) is JsonArray arr && arr.Count >= 2)
            {
                var modelPart = arr[1]?.GetValue<string>();
                if (string.Equals(modelPart, requestedModel, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        catch
        {
            // 忽略非 JSON 数组值。
        }

        return false;
    }

    private static string ResolveDisplayToolName(string? kind, string? title)
    {
        var trimmedTitle = title?.Trim();
        var trimmedKind = kind?.Trim();
        if (!string.IsNullOrEmpty(trimmedKind)
            && !string.Equals(trimmedKind, "other", StringComparison.OrdinalIgnoreCase))
        {
            return trimmedKind;
        }

        if (!string.IsNullOrEmpty(trimmedTitle))
        {
            return trimmedTitle;
        }

        return !string.IsNullOrEmpty(trimmedKind) ? trimmedKind : "tool";
    }

    private string CurrentModel
    {
        get
        {
            lock (_stateGate)
            {
                return _currentModel;
            }
        }
    }

    private JsonObject BuildServerInfoObject()
    {
        var info = new JsonObject
        {
            ["connected"] = true,
            ["transport_type"] = _transportType,
            ["session_id"] = _sessionId,
            ["model"] = _currentModel,
            ["mode"] = _currentMode,
        };

        if (_initResponse is not null)
        {
            info["protocol_version"] = _initResponse.ProtocolVersion;
            if (_initResponse.AgentInfo is { } agent)
            {
                info["agent_info"] = new JsonObject
                {
                    ["name"] = agent.Name,
                    ["version"] = agent.Version,
                    ["title"] = agent.Title,
                };
            }

            if (_initResponse.AgentCapabilities is { } caps)
            {
                info["capabilities"] = AcpJson.SerializeToNode(caps);
            }

            if (_initResponse.AuthMethods.Length > 0)
            {
                info["auth_methods"] = AcpJson.SerializeToNode(_initResponse.AuthMethods);
            }
        }

        if (_sessionSnapshot is { } snap)
        {
            if (snap.AvailableModels.Count > 0)
            {
                var models = new JsonArray();
                foreach (var m in snap.AvailableModels)
                {
                    models.Add(new JsonObject
                    {
                        ["modelId"] = m.ModelId,
                        ["name"] = m.Name,
                        ["description"] = m.Description,
                    });
                }

                info["available_models"] = models;
            }

            if (snap.AvailableModes.Count > 0)
            {
                var modes = new JsonArray();
                foreach (var m in snap.AvailableModes)
                {
                    modes.Add(new JsonObject
                    {
                        ["modeId"] = m.ModeId,
                        ["name"] = m.Name,
                        ["description"] = m.Description,
                    });
                }

                info["available_modes"] = modes;
            }
        }

        return info;
    }

    private static SessionSnapshot ToSessionSnapshot(
        string sessionId,
        AcpSessionModelState? models,
        AcpSessionModeState? modes,
        JsonArray? configOptions,
        JsonObject? meta)
    {
        string? currentModelId = models?.CurrentModelId;
        ModelInfo[] availableModels = models?.AvailableModels
            .Select(m => new ModelInfo { ModelId = m.ModelId, Name = m.Name, Description = m.Description })
            .ToArray() ?? Array.Empty<ModelInfo>();

        if (models is null
            && configOptions is not null
            && TryExtractModelConfigOption(configOptions, out _, out var configCurrent, out var configModels))
        {
            currentModelId = configCurrent;
            availableModels = configModels;
        }

        return new SessionSnapshot
        {
            SessionId = sessionId,
            CurrentModelId = currentModelId,
            AvailableModels = availableModels,
            CurrentModeId = modes?.CurrentModeId,
            AvailableModes = modes?.AvailableModes
                .Select(m => new ModeInfo { ModeId = m.Id, Name = m.Name, Description = m.Description })
                .ToArray() ?? Array.Empty<ModeInfo>(),
            RawMeta = meta is null ? null : (JsonObject)meta.DeepClone(),
        };
    }

    private static bool TryExtractModelConfigOption(
        JsonArray configOptions,
        out string configId,
        out string? currentValue,
        out ModelInfo[] models)
    {
        configId = "model";
        currentValue = null;
        models = Array.Empty<ModelInfo>();

        JsonObject? target = null;
        foreach (var node in configOptions)
        {
            if (node is not JsonObject obj)
            {
                continue;
            }

            var id = AcpUpdateTranslator.GetString(obj, "id");
            var category = AcpUpdateTranslator.GetString(obj, "category");
            if (string.Equals(category, "model", StringComparison.OrdinalIgnoreCase)
                || string.Equals(id, "model", StringComparison.OrdinalIgnoreCase))
            {
                target = obj;
                if (!string.IsNullOrEmpty(id))
                {
                    configId = id;
                }

                break;
            }
        }

        if (target is null)
        {
            return false;
        }

        currentValue = AcpUpdateTranslator.GetString(target, "currentValue");
        var list = new List<ModelInfo>();
        if (target["options"] is JsonArray options)
        {
            CollectConfigOptionEntries(options, list);
        }

        models = list.ToArray();
        return true;
    }

    private static void CollectConfigOptionEntries(JsonArray options, List<ModelInfo> target)
    {
        foreach (var node in options)
        {
            if (node is not JsonObject obj)
            {
                continue;
            }

            // 分组选项（如 DSH 按 provider 分组：{ group, name, options: [...] }）
            if (obj["options"] is JsonArray nested)
            {
                CollectConfigOptionEntries(nested, target);
                continue;
            }

            var value = AcpUpdateTranslator.GetString(obj, "value");
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            target.Add(new ModelInfo
            {
                ModelId = value,
                Name = AcpUpdateTranslator.GetString(obj, "name") ?? value,
                Description = AcpUpdateTranslator.GetString(obj, "description"),
            });
        }
    }

    private (AcpJsonRpcEndpoint Endpoint, Channel<AgentMessage> Messages, Channel<Exception> Errors) GetLiveEndpoint()
    {
        lock (_stateGate)
        {
            if (!_connected || _endpoint is null || _messages is null || _errors is null)
            {
                throw ConnectionException.NotConnected();
            }

            return (_endpoint, _messages, _errors);
        }
    }

    private async Task<TResponse?> SendControlRequestAsync<TRequest, TResponse>(
        AcpJsonRpcEndpoint endpoint,
        string method,
        TRequest request,
        CancellationToken callerToken)
    {
        using var cts = CreateControlCts(callerToken);
        try
        {
            return await endpoint.SendRequestAsync<TRequest, TResponse>(method, request, cts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested && cts.IsCancellationRequested)
        {
            throw CreateControlTimeoutException(method, ex);
        }
    }

    private async Task<JsonNode?> SendControlRequestAsync(
        AcpJsonRpcEndpoint endpoint,
        string method,
        JsonNode? parameters,
        CancellationToken callerToken)
    {
        using var cts = CreateControlCts(callerToken);
        try
        {
            return await endpoint.SendRequestAsync(method, parameters, cts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested && cts.IsCancellationRequested)
        {
            throw CreateControlTimeoutException(method, ex);
        }
    }

    private ConnectionException CreateControlTimeoutException(string method, Exception inner)
    {
        var seconds = Math.Max(1, (int)Math.Ceiling(_options.ControlRequestTimeout.TotalSeconds));
        var diag = _diagnosticsProvider?.Invoke();
        var message = string.IsNullOrWhiteSpace(diag)
            ? $"ACP control request '{method}' timed out after {seconds}s."
            : $"ACP control request '{method}' timed out after {seconds}s. {diag}";
        return new ConnectionException(message, inner);
    }

    private CancellationTokenSource CreateControlCts(CancellationToken callerToken)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        linked.CancelAfter(_options.ControlRequestTimeout);
        return linked;
    }

    private static string ResolveCwd(string? cwd) =>
        string.IsNullOrWhiteSpace(cwd) ? Directory.GetCurrentDirectory() : Path.GetFullPath(cwd);
}
