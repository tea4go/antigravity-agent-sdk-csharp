using System.Text.Json;
using System.Text.Json.Nodes;
using AntigravityAgentSDK.Acp;
using AntigravityAgentSDK.Tests.Helpers;

namespace AntigravityAgentSDK.Tests;

public sealed class AcpJsonRpcEndpointTests
{
    [Fact]
    public async Task SendRequestAsync_ShouldRoundTrip_AndIgnoreNonJsonNoise()
    {
        var clientToServer = new InMemoryLinePipe();
        var serverToClient = new InMemoryLinePipe();

        await using var endpoint = new AcpJsonRpcEndpoint(serverToClient.Reader, clientToServer.Writer);
        endpoint.Start();

        var serverTask = Task.Run(async () =>
        {
            var line = await clientToServer.Reader.ReadLineAsync();
            var req = JsonNode.Parse(line!)!.AsObject();
            req["method"]!.GetValue<string>().Should().Be("ping");

            // 模拟 CLI 在 stdout 上混入非 JSON 杂讯行
            await serverToClient.Writer.WriteLineAsync("INFO: starting acp bridge");
            await serverToClient.Writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = req["id"]!.DeepClone(),
                ["result"] = new JsonObject { ["pong"] = true },
            }.ToJsonString());
        });

        var result = await endpoint.SendRequestAsync("ping", new JsonObject());
        await serverTask;

        result.Should().NotBeNull();
        result!["pong"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public async Task Eof_ShouldFailAllPendingRequests_WithoutHanging()
    {
        var clientToServer = new InMemoryLinePipe();
        var serverToClient = new InMemoryLinePipe();

        var closedSignal = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var endpoint = new AcpJsonRpcEndpoint(
            serverToClient.Reader,
            clientToServer.Writer,
            diagnosticsProvider: () => "Stderr: simulated crash",
            onClosed: err => closedSignal.TrySetResult(err));
        endpoint.Start();

        var pending = endpoint.SendRequestAsync("initialize", new JsonObject());

        // 等客户端把请求写出去，然后服务端直接关闭 stdout（模拟子进程崩溃 EOF）
        _ = await clientToServer.Reader.ReadLineAsync();
        serverToClient.Complete();

        var act = async () => await pending.WaitAsync(TimeSpan.FromSeconds(3));
        var ex = await act.Should().ThrowAsync<ConnectionException>();
        ex.Which.Message.Should().Contain("EOF").And.Contain("simulated crash");

        var closedErr = await closedSignal.Task.WaitAsync(TimeSpan.FromSeconds(3));
        closedErr.Should().BeOfType<ConnectionException>();
    }

    [Fact]
    public async Task ErrorCodes_ShouldMapToTypedExceptions()
    {
        var clientToServer = new InMemoryLinePipe();
        var serverToClient = new InMemoryLinePipe();

        await using var endpoint = new AcpJsonRpcEndpoint(serverToClient.Reader, clientToServer.Writer);
        endpoint.Start();

        var serverTask = Task.Run(async () =>
        {
            // 1. -32000 AuthenticationRequired
            var line1 = await clientToServer.Reader.ReadLineAsync();
            var req1 = JsonNode.Parse(line1!)!.AsObject();
            await serverToClient.Writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = req1["id"]!.DeepClone(),
                ["error"] = new JsonObject
                {
                    ["code"] = AcpErrorCodes.AuthenticationRequired,
                    ["message"] = "Authentication required",
                },
            }.ToJsonString());

            // 2. -32002 SessionNotFound
            var line2 = await clientToServer.Reader.ReadLineAsync();
            var req2 = JsonNode.Parse(line2!)!.AsObject();
            await serverToClient.Writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = req2["id"]!.DeepClone(),
                ["error"] = new JsonObject
                {
                    ["code"] = AcpErrorCodes.SessionNotFound,
                    ["message"] = "Session not found",
                },
            }.ToJsonString());
        });

        var authAct = async () => await endpoint.SendRequestAsync(AcpAgentMethods.SessionNew, new JsonObject());
        await authAct.Should().ThrowAsync<AuthenticationRequiredException>();

        var notFoundAct = async () => await endpoint.SendRequestAsync(
            AcpAgentMethods.SessionLoad,
            new JsonObject { ["sessionId"] = "sess-missing" });
        var notFoundEx = await notFoundAct.Should().ThrowAsync<SessionNotFoundException>();
        notFoundEx.Which.SessionId.Should().Be("sess-missing");

        await serverTask;
    }

    [Fact]
    public async Task InboundRequest_ShouldNotBlockConcurrentNotifications()
    {
        var clientToServer = new InMemoryLinePipe();
        var serverToClient = new InMemoryLinePipe();

        var permissionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePermission = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notificationReceived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var endpoint = new AcpJsonRpcEndpoint(serverToClient.Reader, clientToServer.Writer);
        endpoint.SetRequestHandler(AcpClientMethods.SessionRequestPermission, async (_, ct) =>
        {
            permissionStarted.TrySetResult();
            await releasePermission.Task.WaitAsync(ct);
            return new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "cancelled" } };
        });
        endpoint.SetNotificationHandler(AcpClientMethods.SessionUpdate, (notif, _) =>
        {
            notificationReceived.TrySetResult(notif.Params?["marker"]?.GetValue<string>() ?? "");
            return Task.CompletedTask;
        });

        endpoint.Start();

        // 服务端先发一个会等待用户 UI 确认的入站请求
        await serverToClient.Writer.WriteLineAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = "perm-1",
            ["method"] = AcpClientMethods.SessionRequestPermission,
            ["params"] = new JsonObject(),
        }.ToJsonString());

        await permissionStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // 权限尚未放行时，服务端继续发通知 —— 不应被阻塞
        await serverToClient.Writer.WriteLineAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = AcpClientMethods.SessionUpdate,
            ["params"] = new JsonObject { ["marker"] = "not-blocked" },
        }.ToJsonString());

        var marker = await notificationReceived.Task.WaitAsync(TimeSpan.FromSeconds(2));
        marker.Should().Be("not-blocked");

        releasePermission.TrySetResult();
        var respLine = await clientToServer.Reader.ReadLineAsync();
        var respObj = JsonNode.Parse(respLine!)!.AsObject();
        respObj["id"]!.GetValue<string>().Should().Be("perm-1");
    }
}
