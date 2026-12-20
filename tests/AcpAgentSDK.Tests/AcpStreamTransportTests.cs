using System.Text.Json.Nodes;
using AcpAgentSDK.Acp;
using AcpAgentSDK.Tests.Helpers;

namespace AcpAgentSDK.Tests;

public sealed class AcpStreamTransportTests
{
    [Fact]
    public async Task FullAcpTurn_ShouldStreamThoughtsTextToolsPlanAndResult()
    {
        var clientToServer = new InMemoryLinePipe();
        var serverToClient = new InMemoryLinePipe();

        var permissionCalled = false;
        var options = new AcpAgentOptions
        {
            Cwd = "/tmp/workspace",
            Model = "gemini-4-neon",
            PermissionMode = PermissionModes.AcceptEdits,
            IncludePartialMessages = true,
            CanUseTool = (toolName, input, ctx, _) =>
            {
                permissionCalled = true;
                toolName.Should().Be("execute");
                ctx.Title.Should().Be("Run unit tests");
                ctx.Options.Should().HaveCount(2);
                return Task.FromResult<PermissionResult?>(new PermissionResultAllow { AllowAlways = false });
            },
        };

        var transport = new AcpStreamTransport(serverToClient.Reader, clientToServer.Writer, options);
        await using var client = new AcpAgentClient(transport, options);

        var serverTask = RunMockAcpServerAsync(clientToServer.Reader, serverToClient.Writer);

        await client.ConnectAsync();
        client.IsConnected.Should().BeTrue();
        client.SessionId.Should().Be("sess-001");

        // 消费初始化消息
        var initMsg = await client.ReceiveResponse().NextAsync();
        initMsg.Should().BeOfType<SystemMessage>();
        ((SystemMessage)initMsg!).Subtype.Should().Be("init");

        await client.QueryAsync("Fix the failing test");
        var turnMessages = new List<AgentMessage>();
        await foreach (var msg in client.ReceiveResponse().AsAsyncEnumerable())
        {
            turnMessages.Add(msg);
        }

        permissionCalled.Should().BeTrue();
        turnMessages.Should().Contain(m => m is StreamEvent && ((StreamEvent)m).EventKind == "thinking_delta");
        turnMessages.Should().Contain(m => m is StreamEvent && ((StreamEvent)m).EventKind == "text_delta");
        turnMessages.Should().Contain(m => m is ToolCallMessage && !((ToolCallMessage)m).IsUpdate);
        turnMessages.Should().Contain(m => m is ToolCallMessage && ((ToolCallMessage)m).IsUpdate && ((ToolCallMessage)m).Diffs.Count == 1);
        turnMessages.Should().Contain(m => m is PlanMessage && ((PlanMessage)m).Entries.Count == 1);
        turnMessages.Should().Contain(m => m is RawMessage && ((RawMessage)m).MessageType == "future_custom_event");

        var assistant = turnMessages.OfType<AssistantMessage>().Single();
        assistant.Model.Should().Be("gemini-4-neon");
        assistant.Content.OfType<ThinkingBlock>().Single().Thinking.Should().Be("Let me inspect the test.");
        assistant.Content.OfType<TextBlock>().Single().Text.Should().Be("All tests pass now!");
        assistant.Content.OfType<ToolUseBlock>().Should().HaveCount(1);
        assistant.Content.OfType<ToolResultBlock>().Single().Diffs.Should().HaveCount(1);

        var result = turnMessages.OfType<ResultMessage>().Single();
        result.StopReason.Should().Be(StopReasons.EndTurn);
        result.IsError.Should().BeFalse();
        result.Result.Should().Be("All tests pass now!");
        result.Usage.Should().NotBeNull();
        result.Usage!.InputTokens.Should().Be(120);
        result.Usage.OutputTokens.Should().Be(45);

        // 验证会话列表与斜杠命令
        var sessions = await client.ListSessionsAsync();
        sessions.Should().HaveCount(1);
        sessions[0].SessionId.Should().Be("sess-001");
        sessions[0].Title.Should().Be("Fix tests");

        var commands = await client.GetSlashCommandsAsync();
        commands.Should().ContainSingle(c => c.Name == "compact");

        clientToServer.Complete();
        await client.DisconnectAsync();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task AutoAuthenticate_ShouldRetrySessionNew_WhenAuthRequired()
    {
        var clientToServer = new InMemoryLinePipe();
        var serverToClient = new InMemoryLinePipe();

        var options = new AcpAgentOptions
        {
            AutoAuthenticateMethodId = "google-oauth",
        };

        var transport = new AcpStreamTransport(serverToClient.Reader, clientToServer.Writer, options);
        await using var client = new AcpAgentClient(transport, options);

        var authenticated = false;
        var serverTask = Task.Run(async () =>
        {
            while (await clientToServer.Reader.ReadLineAsync() is { } line)
            {
                var req = JsonNode.Parse(line)!.AsObject();
                var method = req["method"]?.GetValue<string>();
                var id = req["id"]?.DeepClone();

                if (method == AcpAgentMethods.Initialize)
                {
                    await WriteResultAsync(serverToClient.Writer, id!, new JsonObject
                    {
                        ["protocolVersion"] = 1,
                        ["authMethods"] = new JsonArray
                        {
                            new JsonObject { ["id"] = "google-oauth", ["name"] = "Google Account" },
                        },
                    });
                }
                else if (method == AcpAgentMethods.SessionNew && !authenticated)
                {
                    await serverToClient.Writer.WriteLineAsync(new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = id,
                        ["error"] = new JsonObject
                        {
                            ["code"] = AcpErrorCodes.AuthenticationRequired,
                            ["message"] = "Please login",
                        },
                    }.ToJsonString());
                }
                else if (method == AcpAgentMethods.Authenticate)
                {
                    authenticated = true;
                    await WriteResultAsync(serverToClient.Writer, id!, new JsonObject());
                }
                else if (method == AcpAgentMethods.SessionNew && authenticated)
                {
                    await WriteResultAsync(serverToClient.Writer, id!, new JsonObject
                    {
                        ["sessionId"] = "sess-authed",
                    });
                }
            }
        });

        await client.ConnectAsync();
        authenticated.Should().BeTrue();
        client.SessionId.Should().Be("sess-authed");

        clientToServer.Complete();
        await client.DisconnectAsync();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task TerminalOutputHandler_ShouldSerializeTerminalOutputResponseCorrectly()
    {
        var clientToServer = new InMemoryLinePipe();
        var serverToClient = new InMemoryLinePipe();

        var terminalHandler = new FakeTerminalHandler();
        var options = new AcpAgentOptions
        {
            TerminalHandler = terminalHandler,
        };

        var transport = new AcpStreamTransport(serverToClient.Reader, clientToServer.Writer, options);
        await using var client = new AcpAgentClient(transport, options);

        JsonObject? receivedTerminalOutputResult = null;

        var serverTask = Task.Run(async () =>
        {
            while (await clientToServer.Reader.ReadLineAsync() is { } line)
            {
                var msg = JsonNode.Parse(line)!.AsObject();
                var method = msg["method"]?.GetValue<string>();
                var id = msg["id"]?.DeepClone();

                if (method == AcpAgentMethods.Initialize)
                {
                    // 验证只有注入 TerminalHandler 时才声明 terminal 能力
                    msg["params"]!["clientCapabilities"]!["terminal"]!.GetValue<bool>().Should().BeTrue();
                    await WriteResultAsync(serverToClient.Writer, id!, new JsonObject { ["protocolVersion"] = 1 });
                }
                else if (method == AcpAgentMethods.SessionNew)
                {
                    await WriteResultAsync(serverToClient.Writer, id!, new JsonObject { ["sessionId"] = "sess-term" });

                    // 服务端主动回调 terminal/output
                    await serverToClient.Writer.WriteLineAsync(new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = "term-req-1",
                        ["method"] = AcpClientMethods.TerminalOutput,
                        ["params"] = new JsonObject
                        {
                            ["sessionId"] = "sess-term",
                            ["terminalId"] = "term-42",
                        },
                    }.ToJsonString());
                }
                else if (method is null && msg["id"]?.GetValue<string>() == "term-req-1")
                {
                    receivedTerminalOutputResult = msg["result"]!.AsObject();
                    break;
                }
            }
        });

        await client.ConnectAsync();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(3));

        receivedTerminalOutputResult.Should().NotBeNull();
        receivedTerminalOutputResult!["output"]!.GetValue<string>().Should().Be("hello from terminal");
        receivedTerminalOutputResult["truncated"]!.GetValue<bool>().Should().BeFalse();

        clientToServer.Complete();
        await client.DisconnectAsync();
    }

    [Theory]
    [InlineData(false, "opt-allow-once")]
    [InlineData(true, "opt-allow-always")]
    public void MapPermissionOutcome_ShouldSelectExpectedAllowOption(bool allowAlways, string expectedOptionId)
    {
        var options = new[]
        {
            new PermissionOptionInfo { OptionId = "opt-allow-once", Name = "Allow once", Kind = PermissionOptionKinds.AllowOnce },
            new PermissionOptionInfo { OptionId = "opt-allow-always", Name = "Allow always", Kind = PermissionOptionKinds.AllowAlways },
            new PermissionOptionInfo { OptionId = "opt-reject-once", Name = "Reject", Kind = PermissionOptionKinds.RejectOnce },
        };

        var outcome = AcpStreamTransport.MapPermissionOutcome(
            new PermissionResultAllow { AllowAlways = allowAlways },
            options);

        outcome.Outcome.Should().Be("selected");
        outcome.OptionId.Should().Be(expectedOptionId);
    }

    [Fact]
    public void MapPermissionOutcome_ShouldReturnCancelled_WhenDeniedWithCancel()
    {
        var options = new[]
        {
            new PermissionOptionInfo { OptionId = "opt-reject-once", Name = "Reject", Kind = PermissionOptionKinds.RejectOnce },
        };

        var outcome = AcpStreamTransport.MapPermissionOutcome(
            new PermissionResultDeny { Cancel = true },
            options);

        outcome.Outcome.Should().Be("cancelled");
        outcome.OptionId.Should().BeNull();
    }

    private static async Task RunMockAcpServerAsync(TextReader reader, TextWriter writer)
    {
        var pendingPromptId = (JsonNode?)null;

        while (await reader.ReadLineAsync() is { } line)
        {
            var msg = JsonNode.Parse(line)!.AsObject();
            var method = msg["method"]?.GetValue<string>();
            var id = msg["id"]?.DeepClone();

            if (method == AcpAgentMethods.Initialize)
            {
                await WriteResultAsync(writer, id!, new JsonObject
                {
                    ["protocolVersion"] = 1,
                    ["agentInfo"] = new JsonObject { ["name"] = "antigravity-cli", ["version"] = "2.0.0" },
                    ["agentCapabilities"] = new JsonObject { ["loadSession"] = true },
                });
            }
            else if (method == AcpAgentMethods.SessionNew)
            {
                await WriteResultAsync(writer, id!, new JsonObject
                {
                    ["sessionId"] = "sess-001",
                    ["models"] = new JsonObject
                    {
                        ["currentModelId"] = "gemini-4-hydrogen",
                        ["availableModels"] = new JsonArray
                        {
                            new JsonObject { ["modelId"] = "gemini-4-hydrogen", ["name"] = "Hydrogen" },
                            new JsonObject { ["modelId"] = "gemini-4-neon", ["name"] = "Neon" },
                        },
                    },
                    ["modes"] = new JsonObject
                    {
                        ["currentModeId"] = "default",
                        ["availableModes"] = new JsonArray
                        {
                            new JsonObject { ["id"] = "default", ["name"] = "Default" },
                            new JsonObject { ["id"] = "accept-edits", ["name"] = "Accept Edits" },
                        },
                    },
                });
            }
            else if (method is AcpAgentMethods.SessionSetModel or AcpAgentMethods.SessionSetMode)
            {
                await WriteResultAsync(writer, id!, new JsonObject());
            }
            else if (method == AcpAgentMethods.SessionList)
            {
                await WriteResultAsync(writer, id!, new JsonObject
                {
                    ["sessions"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["sessionId"] = "sess-001",
                            ["cwd"] = "/tmp/workspace",
                            ["title"] = "Fix tests",
                            ["updatedAt"] = "2026-12-19T12:00:00Z",
                        },
                    },
                });
            }
            else if (method == AcpAgentMethods.SessionPrompt)
            {
                pendingPromptId = id;

                // 1. 推送可用斜杠命令
                await WriteSessionUpdateAsync(writer, "sess-001", new JsonObject
                {
                    ["sessionUpdate"] = "available_commands_update",
                    ["availableCommands"] = new JsonArray
                    {
                        new JsonObject { ["name"] = "compact", ["description"] = "Compact context" },
                    },
                });

                // 2. 推送思考流
                await WriteSessionUpdateAsync(writer, "sess-001", new JsonObject
                {
                    ["sessionUpdate"] = "agent_thought_chunk",
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = "Let me inspect the test." },
                });

                // 3. 推送计划
                await WriteSessionUpdateAsync(writer, "sess-001", new JsonObject
                {
                    ["sessionUpdate"] = "plan",
                    ["entries"] = new JsonArray
                    {
                        new JsonObject { ["content"] = "Run dotnet test", ["priority"] = "high", ["status"] = "in_progress" },
                    },
                });

                // 4. 发起工具调用并请求权限
                await WriteSessionUpdateAsync(writer, "sess-001", new JsonObject
                {
                    ["sessionUpdate"] = "tool_call",
                    ["toolCallId"] = "tc-1",
                    ["title"] = "Run unit tests",
                    ["kind"] = "execute",
                    ["status"] = "pending",
                    ["rawInput"] = new JsonObject { ["command"] = "dotnet test" },
                });

                await writer.WriteLineAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = "perm-req-1",
                    ["method"] = AcpClientMethods.SessionRequestPermission,
                    ["params"] = new JsonObject
                    {
                        ["sessionId"] = "sess-001",
                        ["toolCall"] = new JsonObject
                        {
                            ["toolCallId"] = "tc-1",
                            ["title"] = "Run unit tests",
                            ["kind"] = "execute",
                            ["rawInput"] = new JsonObject { ["command"] = "dotnet test" },
                        },
                        ["options"] = new JsonArray
                        {
                            new JsonObject { ["optionId"] = "allow-1", ["name"] = "Allow once", ["kind"] = "allow_once" },
                            new JsonObject { ["optionId"] = "reject-1", ["name"] = "Reject", ["kind"] = "reject_once" },
                        },
                    },
                }.ToJsonString());
            }
            else if (method is null && msg["id"]?.GetValue<string>() == "perm-req-1")
            {
                msg["result"]!["outcome"]!["outcome"]!.GetValue<string>().Should().Be("selected");
                msg["result"]!["outcome"]!["optionId"]!.GetValue<string>().Should().Be("allow-1");

                // 5. 推送工具结果（含 diff）
                await WriteSessionUpdateAsync(writer, "sess-001", new JsonObject
                {
                    ["sessionUpdate"] = "tool_call_update",
                    ["toolCallId"] = "tc-1",
                    ["status"] = "completed",
                    ["content"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "diff",
                            ["path"] = "Tests.cs",
                            ["oldText"] = "Assert.False(true);",
                            ["newText"] = "Assert.True(true);",
                        },
                    },
                });

                // 6. 推送未知扩展事件（验证向前兼容不崩溃）
                await WriteSessionUpdateAsync(writer, "sess-001", new JsonObject
                {
                    ["sessionUpdate"] = "future_custom_event",
                    ["extra"] = 42,
                });

                // 7. 推送正文与用量
                await WriteSessionUpdateAsync(writer, "sess-001", new JsonObject
                {
                    ["sessionUpdate"] = "agent_message_chunk",
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = "All tests " },
                });
                await WriteSessionUpdateAsync(writer, "sess-001", new JsonObject
                {
                    ["sessionUpdate"] = "agent_message_chunk",
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = "pass now!" },
                });
                await WriteSessionUpdateAsync(writer, "sess-001", new JsonObject
                {
                    ["sessionUpdate"] = "usage_update",
                    ["usage"] = new JsonObject
                    {
                        ["inputTokens"] = 120,
                        ["outputTokens"] = 45,
                        ["totalTokens"] = 165,
                    },
                });

                // 8. 结束 prompt 回合
                await WriteResultAsync(writer, pendingPromptId!, new JsonObject
                {
                    ["stopReason"] = StopReasons.EndTurn,
                });
            }
        }
    }

    private static Task WriteResultAsync(TextWriter writer, JsonNode id, JsonObject result) =>
        writer.WriteLineAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = result,
        }.ToJsonString());

    private static Task WriteSessionUpdateAsync(TextWriter writer, string sessionId, JsonObject update) =>
        writer.WriteLineAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = AcpClientMethods.SessionUpdate,
            ["params"] = new JsonObject
            {
                ["sessionId"] = sessionId,
                ["update"] = update,
            },
        }.ToJsonString());

    [Fact]
    public async Task ControlRequestTimeout_ShouldThrowConnectionException_WithMethodAndDiagnostics()
    {
        var clientToServer = new InMemoryLinePipe();
        var serverToClient = new InMemoryLinePipe();

        var options = new AcpAgentOptions
        {
            ControlRequestTimeout = TimeSpan.FromMilliseconds(150),
        };

        var transport = new AcpStreamTransport(
            serverToClient.Reader,
            clientToServer.Writer,
            options,
            diagnosticsProvider: () => "Stderr: dial tcp i/o timeout");
        await using var client = new AcpAgentClient(transport, options);

        // 模拟 initialize 正常返回，但 session/new 一直卡住不响应
        var serverTask = Task.Run(async () =>
        {
            while (await clientToServer.Reader.ReadLineAsync() is { } line)
            {
                var req = JsonNode.Parse(line)!.AsObject();
                if (req["method"]?.GetValue<string>() == AcpAgentMethods.Initialize)
                {
                    await WriteResultAsync(serverToClient.Writer, req["id"]!.DeepClone(), new JsonObject
                    {
                        ["protocolVersion"] = 1,
                    });
                }
            }
        });

        var act = () => client.ConnectAsync();
        var ex = await act.Should().ThrowAsync<ConnectionException>();
        ex.Which.Message.Should().Contain(AcpAgentMethods.SessionNew);
        ex.Which.Message.Should().Contain("timed out");
        ex.Which.Message.Should().Contain("dial tcp i/o timeout");

        clientToServer.Complete();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task DshStyleAcp_ShouldSupportResume_ConfigOptionModelSwitch_AndSessionClose()
    {
        var clientToServer = new InMemoryLinePipe();
        var serverToClient = new InMemoryLinePipe();
        var receivedMethods = new List<string>();
        string? setConfigId = null;
        string? setConfigValue = null;
        string? closedSessionId = null;

        var options = new AcpAgentOptions
        {
            Resume = "session-dsh-123",
            Model = "deepseek-v4-pro",
            Cwd = Directory.GetCurrentDirectory(),
        };

        var transport = new AcpStreamTransport(serverToClient.Reader, clientToServer.Writer, options);
        await using var client = new AcpAgentClient(transport, options);

        var serverTask = Task.Run(async () =>
        {
            while (await clientToServer.Reader.ReadLineAsync() is { } line)
            {
                var req = JsonNode.Parse(line)!.AsObject();
                var method = req["method"]?.GetValue<string>();
                if (method is null)
                {
                    continue;
                }

                receivedMethods.Add(method);
                var id = req["id"]!.DeepClone();

                if (method == AcpAgentMethods.Initialize)
                {
                    await WriteResultAsync(serverToClient.Writer, id, new JsonObject
                    {
                        ["protocolVersion"] = 1,
                        ["agentInfo"] = new JsonObject { ["name"] = "deepseek-harness-acp", ["version"] = "0.0.1" },
                        ["agentCapabilities"] = new JsonObject
                        {
                            ["loadSession"] = false,
                            ["sessionCapabilities"] = new JsonObject
                            {
                                ["list"] = new JsonObject(),
                                ["resume"] = new JsonObject(),
                                ["close"] = new JsonObject(),
                            },
                        },
                    });
                }
                else if (method == AcpAgentMethods.SessionResume)
                {
                    await WriteResultAsync(serverToClient.Writer, id, new JsonObject
                    {
                        ["configOptions"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["id"] = "model",
                                ["name"] = "Model",
                                ["category"] = "model",
                                ["type"] = "select",
                                ["currentValue"] = "[\"ccd-active\",\"deepseek-flash\"]",
                                ["options"] = new JsonArray
                                {
                                    new JsonObject
                                    {
                                        ["group"] = "ccd-active",
                                        ["name"] = "CCD Active",
                                        ["options"] = new JsonArray
                                        {
                                            new JsonObject { ["value"] = "[\"ccd-active\",\"deepseek-flash\"]", ["name"] = "deepseek-flash" },
                                            new JsonObject { ["value"] = "[\"ccd-active\",\"deepseek-v4-pro\"]", ["name"] = "deepseek-v4-pro" },
                                        },
                                    },
                                },
                            },
                        },
                    });
                }
                else if (method == AcpAgentMethods.SessionSetConfigOption)
                {
                    setConfigId = req["params"]?["configId"]?.GetValue<string>();
                    setConfigValue = req["params"]?["value"]?.GetValue<string>();
                    await WriteResultAsync(serverToClient.Writer, id, new JsonObject());
                }
                else if (method == AcpAgentMethods.SessionClose)
                {
                    closedSessionId = req["params"]?["sessionId"]?.GetValue<string>();
                    await WriteResultAsync(serverToClient.Writer, id, new JsonObject());
                }
            }
        });

        await client.ConnectAsync();
        client.SessionId.Should().Be("session-dsh-123");

        await client.DisconnectAsync();
        clientToServer.Complete();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(3));

        receivedMethods.Should().Contain(AcpAgentMethods.SessionResume);
        receivedMethods.Should().NotContain(AcpAgentMethods.SessionLoad);
        receivedMethods.Should().Contain(AcpAgentMethods.SessionSetConfigOption);
        receivedMethods.Should().NotContain(AcpAgentMethods.SessionSetModel);
        receivedMethods.Should().Contain(AcpAgentMethods.SessionClose);
        setConfigId.Should().Be("model");
        setConfigValue.Should().Be("[\"ccd-active\",\"deepseek-v4-pro\"]");
        closedSessionId.Should().Be("session-dsh-123");
    }

    [Fact]
    public void FindCli_ShouldResolveBareCommandNameFromPath()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "acp-cli-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var originalPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            var fakeName = OperatingSystem.IsWindows() ? "dsh-fake-probe.cmd" : "dsh-fake-probe";
            var fakePath = Path.Combine(tempDir, fakeName);
            File.WriteAllText(fakePath, "echo ok");

            Environment.SetEnvironmentVariable("PATH", tempDir + Path.PathSeparator + (originalPath ?? ""));
            var resolved = AcpAgentSDK.Internal.Cli.AcpCliDiscovery.FindCli("dsh-fake-probe");
            resolved.Should().Be(fakePath);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", originalPath);
            try
            {
                Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
                // 忽略清理异常。
            }
        }
    }

    [Fact]
    public async Task CodexStyleAcp_ShouldPreferResumeOverLoad_AndSwitchModelViaConfigOption()
    {
        var clientToServer = new InMemoryLinePipe();
        var serverToClient = new InMemoryLinePipe();
        var receivedMethods = new List<string>();
        string? setConfigId = null;
        string? setConfigValue = null;

        var options = new AcpAgentOptions
        {
            Resume = "codex-thread-001",
            Cwd = Directory.GetCurrentDirectory(),
        };

        var transport = new AcpStreamTransport(serverToClient.Reader, clientToServer.Writer, options);
        await using var client = new AcpAgentClient(transport, options);

        var serverTask = Task.Run(async () =>
        {
            while (await clientToServer.Reader.ReadLineAsync() is { } line)
            {
                var req = JsonNode.Parse(line)!.AsObject();
                var method = req["method"]?.GetValue<string>();
                if (method is null)
                {
                    continue;
                }

                receivedMethods.Add(method);
                var id = req["id"]!.DeepClone();

                if (method == AcpAgentMethods.Initialize)
                {
                    await WriteResultAsync(serverToClient.Writer, id, new JsonObject
                    {
                        ["protocolVersion"] = 1,
                        ["agentCapabilities"] = new JsonObject
                        {
                            ["loadSession"] = true,
                            ["sessionCapabilities"] = new JsonObject
                            {
                                ["resume"] = new JsonObject(),
                                ["close"] = new JsonObject(),
                            },
                        },
                    });
                }
                else if (method == AcpAgentMethods.SessionResume)
                {
                    await WriteResultAsync(serverToClient.Writer, id, new JsonObject
                    {
                        ["models"] = new JsonObject
                        {
                            ["currentModelId"] = "gpt-6.3-astra[high]",
                            ["availableModels"] = new JsonArray(),
                        },
                    });
                    await WriteSessionUpdateAsync(serverToClient.Writer, "codex-thread-001", new JsonObject
                    {
                        ["sessionUpdate"] = "config_option_update",
                        ["configOptions"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["id"] = "model",
                                ["category"] = "model",
                                ["type"] = "select",
                                ["currentValue"] = "deepseek-chat",
                                ["options"] = new JsonArray
                                {
                                    new JsonObject { ["value"] = "deepseek-chat", ["name"] = "deepseek-chat" },
                                    new JsonObject { ["value"] = "glm-5", ["name"] = "glm-5" },
                                },
                            },
                        },
                    });
                }
                else if (method == AcpAgentMethods.SessionSetConfigOption)
                {
                    setConfigId = req["params"]?["configId"]?.GetValue<string>();
                    setConfigValue = req["params"]?["value"]?.GetValue<string>();
                    await WriteResultAsync(serverToClient.Writer, id, new JsonObject());
                }
                else if (method == AcpAgentMethods.SessionClose)
                {
                    await WriteResultAsync(serverToClient.Writer, id, new JsonObject());
                }
            }
        });

        await client.ConnectAsync();
        // 等待 config_option_update 被消费后再切换模型
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var reader = client.ReceiveMessages();
        while (await reader.WaitToReadAsync(cts.Token))
        {
            if (reader.TryRead(out var msg) && msg is SystemMessage { Subtype: "config_option_update" })
            {
                break;
            }
        }

        await client.SetModelAsync("glm-5");
        await client.DisconnectAsync();
        clientToServer.Complete();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(3));

        receivedMethods.Should().Contain(AcpAgentMethods.SessionResume);
        receivedMethods.Should().NotContain(AcpAgentMethods.SessionLoad);
        receivedMethods.Should().Contain(AcpAgentMethods.SessionSetConfigOption);
        receivedMethods.Should().NotContain(AcpAgentMethods.SessionSetModel);
        setConfigId.Should().Be("model");
        setConfigValue.Should().Be("glm-5");
    }

    [Fact]
    public async Task JsonRpcError_ShouldIncludeDataDetailsInProtocolExceptionMessage()
    {
        var clientToServer = new InMemoryLinePipe();
        var serverToClient = new InMemoryLinePipe();

        var options = new AcpAgentOptions
        {
            Resume = "session-locked-1",
            Cwd = Directory.GetCurrentDirectory(),
        };
        var transport = new AcpStreamTransport(serverToClient.Reader, clientToServer.Writer, options);
        await using var client = new AcpAgentClient(transport, options);

        var serverTask = Task.Run(async () =>
        {
            while (await clientToServer.Reader.ReadLineAsync() is { } line)
            {
                var req = JsonNode.Parse(line)!.AsObject();
                var method = req["method"]?.GetValue<string>();
                if (method is null)
                {
                    continue;
                }

                var id = req["id"]!.DeepClone();
                if (method == AcpAgentMethods.Initialize)
                {
                    await WriteResultAsync(serverToClient.Writer, id, new JsonObject
                    {
                        ["protocolVersion"] = 1,
                        ["agentCapabilities"] = new JsonObject
                        {
                            ["sessionCapabilities"] = new JsonObject
                            {
                                ["resume"] = new JsonObject(),
                            },
                        },
                    });
                }
                else if (method == AcpAgentMethods.SessionResume)
                {
                    var errResp = new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = id,
                        ["error"] = new JsonObject
                        {
                            ["code"] = AcpErrorCodes.InternalError,
                            ["message"] = "Internal error",
                            ["data"] = new JsonObject
                            {
                                ["details"] = "session \"session-locked-1\" is already owned by an active write handle",
                            },
                        },
                    };
                    await serverToClient.Writer.WriteLineAsync(errResp.ToJsonString());
                    await serverToClient.Writer.FlushAsync();
                    break;
                }
            }
        });

        var act = () => client.ConnectAsync();
        var ex = (await act.Should().ThrowAsync<ProtocolException>()).Which;
        ex.Code.Should().Be(AcpErrorCodes.InternalError);
        ex.Message.Should().Contain("Internal error");
        ex.Message.Should().Contain("already owned by an active write handle");

        clientToServer.Complete();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(3));
    }

    private sealed class FakeTerminalHandler : IAcpTerminalHandler
    {
        public Task<AcpCreateTerminalResponse> CreateTerminalAsync(AcpCreateTerminalRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AcpCreateTerminalResponse { TerminalId = "term-42" });

        public Task<AcpTerminalOutputResponse> GetTerminalOutputAsync(AcpTerminalOutputRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AcpTerminalOutputResponse
            {
                Output = "hello from terminal",
                Truncated = false,
                ExitStatus = new AcpTerminalExitStatus { ExitCode = 0 },
            });

        public Task<AcpWaitForTerminalExitResponse> WaitForTerminalExitAsync(AcpWaitForTerminalExitRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AcpWaitForTerminalExitResponse { ExitCode = 0 });

        public Task<AcpKillTerminalCommandResponse> KillTerminalAsync(AcpKillTerminalCommandRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AcpKillTerminalCommandResponse());

        public Task<AcpReleaseTerminalResponse> ReleaseTerminalAsync(AcpReleaseTerminalRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AcpReleaseTerminalResponse());
    }
}
