using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using AcpAgentSDK.Internal.Proxy;

namespace AcpAgentSDK.Tests;

public sealed class GeminiToOpenAiProxyTests
{
    [Fact]
    public async Task Proxy_ShouldTranslateStreamingSseWithAuthAndTools()
    {
        string? capturedAuth = null;
        JsonObject? capturedBody = null;

        await using var upstream = new MockOpenAiServer(async (req, stream, ct) =>
        {
            capturedAuth = req.GetHeader("Authorization");
            capturedBody = JsonNode.Parse(Encoding.UTF8.GetString(req.Body))!.AsObject();

            var sse =
                "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"思考中\"}}]}\r\n\r\n" +
                "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"答案是 3\"}}]}\r\n\r\n" +
                "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5,\"total_tokens\":15}}\r\n\r\n" +
                "data: [DONE]\r\n\r\n";
            var payload = Encoding.UTF8.GetBytes(sse);
            var head = "HTTP/1.1 200 OK\r\n" +
                       "Content-Type: text/event-stream; charset=utf-8\r\n" +
                       $"Content-Length: {payload.Length}\r\n" +
                       "Connection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
            await stream.WriteAsync(payload, ct);
        });
        upstream.Start();

        await using var proxy = new GeminiToOpenAiProxy(new OpenAiProxyOptions
        {
            BaseUrl = upstream.BaseUrl,
            ApiKey = "sk-proxy-test",
            Model = "deepseek-v4-flash",
        });
        proxy.Start();

        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var geminiReq = """
        {
          "systemInstruction": { "parts": [{ "text": "sys" }] },
          "contents": [{ "role": "user", "parts": [{ "text": "1+2=" }] }],
          "tools": [{ "functionDeclarations": [{ "name": "read_file", "description": "read", "parametersJsonSchema": { "type": "object" } }] }]
        }
        """;
        using var resp = await http.PostAsync(
            $"{proxy.BaseUrl}/v1beta/models/gemini-3.1-pro-preview:streamGenerateContent?alt=sse",
            new StringContent(geminiReq, Encoding.UTF8, "application/json"));

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        resp.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");

        var body = await resp.Content.ReadAsStringAsync();
        var events = body.Split("\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.StartsWith("data:", StringComparison.Ordinal))
            .Select(l => JsonNode.Parse(l[5..].Trim())!.AsObject())
            .ToList();

        capturedAuth.Should().Be("Bearer sk-proxy-test");
        capturedBody!["model"]!.GetValue<string>().Should().Be("deepseek-v4-flash");
        capturedBody["stream"]!.GetValue<bool>().Should().BeTrue();
        capturedBody["tools"]!.AsArray().Should().HaveCount(1);

        events.Should().HaveCount(3);
        events[0]["candidates"]![0]!["content"]!["parts"]![0]!["thought"]!.GetValue<bool>().Should().BeTrue();
        events[1]["candidates"]![0]!["content"]!["parts"]![0]!["text"]!.GetValue<string>().Should().Be("答案是 3");
        events[2]["candidates"]![0]!["finishReason"]!.GetValue<string>().Should().Be("STOP");
        events[2]["usageMetadata"]!["totalTokenCount"]!.GetValue<int>().Should().Be(15);
    }

    [Fact]
    public async Task Proxy_ShouldTranslateNonStreamingTitleRequestAndModelsEndpoint()
    {
        string? capturedModel = null;

        await using var upstream = new MockOpenAiServer(async (req, stream, ct) =>
        {
            var body = JsonNode.Parse(Encoding.UTF8.GetString(req.Body))!.AsObject();
            capturedModel = body["model"]!.GetValue<string>();

            var json = new JsonObject
            {
                ["choices"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["index"] = 0,
                        ["finish_reason"] = "stop",
                        ["message"] = new JsonObject
                        {
                            ["role"] = "assistant",
                            ["content"] = "Simple Addition",
                        },
                    },
                },
            };
            await ProxyHttpResponse.WriteJsonAsync(stream, HttpStatusCode.OK, json, ct);
        });
        upstream.Start();

        await using var proxy = new GeminiToOpenAiProxy(new OpenAiProxyOptions
        {
            BaseUrl = upstream.BaseUrl,
            ApiKey = "sk-proxy-test",
            Model = "deepseek-v4-flash",
        });
        proxy.Start();

        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });

        // 1. GET /v1beta/models
        using var modelsResp = await http.GetAsync($"{proxy.BaseUrl}/v1beta/models?pageSize=1000");
        modelsResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var modelsJson = JsonNode.Parse(await modelsResp.Content.ReadAsStringAsync())!.AsObject();
        modelsJson["models"]!.AsArray().Should().BeEmpty();

        // 2. Non-streaming title request
        var reqBody = """{"contents":[{"role":"user","parts":[{"text":"1+2="}]}]}""";
        using var genResp = await http.PostAsync(
            $"{proxy.BaseUrl}/v1beta/models/gemini-3.1-flash-lite:generateContent",
            new StringContent(reqBody, Encoding.UTF8, "application/json"));

        genResp.StatusCode.Should().Be(HttpStatusCode.OK);
        capturedModel.Should().Be("deepseek-v4-flash");
        var genJson = JsonNode.Parse(await genResp.Content.ReadAsStringAsync())!.AsObject();
        genJson["candidates"]![0]!["content"]!["parts"]![0]!["text"]!.GetValue<string>().Should().Be("Simple Addition");
    }

    [Fact]
    public async Task Proxy_ShouldForwardUpstreamErrorAndRejectInvalidRequests()
    {
        await using var upstream = new MockOpenAiServer(async (_, stream, ct) =>
        {
            var err = new JsonObject
            {
                ["error"] = new JsonObject
                {
                    ["message"] = "rate limit exceeded",
                },
            };
            await ProxyHttpResponse.WriteJsonAsync(stream, HttpStatusCode.TooManyRequests, err, ct);
        });
        upstream.Start();

        await using var proxy = new GeminiToOpenAiProxy(new OpenAiProxyOptions
        {
            BaseUrl = upstream.BaseUrl,
            ApiKey = "sk-proxy-test",
            Model = "deepseek-v4-flash",
        });
        proxy.Start();

        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });

        // 上游 429 透传
        using var errResp = await http.PostAsync(
            $"{proxy.BaseUrl}/v1beta/models/gemini-3.1-pro-preview:generateContent",
            new StringContent("""{"contents":[{"role":"user","parts":[{"text":"hi"}]}]}""", Encoding.UTF8, "application/json"));
        errResp.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        var errJson = JsonNode.Parse(await errResp.Content.ReadAsStringAsync())!.AsObject();
        errJson["error"]!["message"]!.GetValue<string>().Should().Contain("rate limit exceeded");

        // 非法 JSON -> 400
        using var badResp = await http.PostAsync(
            $"{proxy.BaseUrl}/v1beta/models/gemini-3.1-pro-preview:generateContent",
            new StringContent("{invalid", Encoding.UTF8, "application/json"));
        badResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // 未知路径 -> 404
        using var notFoundResp = await http.GetAsync($"{proxy.BaseUrl}/v1beta/unknown");
        notFoundResp.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Proxy_ShouldFailFastWhenImageModelNotConfigured()
    {
        var upstreamCalled = false;
        await using var upstream = new MockOpenAiServer(async (_, stream, ct) =>
        {
            upstreamCalled = true;
            await ProxyHttpResponse.WriteJsonAsync(stream, HttpStatusCode.OK, new JsonObject(), ct);
        });
        upstream.Start();

        await using var proxy = new GeminiToOpenAiProxy(new OpenAiProxyOptions
        {
            BaseUrl = upstream.BaseUrl,
            ApiKey = "sk-proxy-test",
            Model = "deepseek-v4-flash",
        });
        proxy.Start();

        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var geminiReq = """
        {
          "contents": [{ "role": "user", "parts": [{ "text": "draw a rocket" }] }],
          "generationConfig": { "responseModalities": ["IMAGE"] }
        }
        """;
        using var resp = await http.PostAsync(
            $"{proxy.BaseUrl}/v1beta/models/gemini-2.5-flash-image:generateContent",
            new StringContent(geminiReq, Encoding.UTF8, "application/json"));

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        upstreamCalled.Should().BeFalse();
        var body = await resp.Content.ReadAsStringAsync();
        body.Should().Contain("Image generation is not supported");
    }

    [Fact]
    public async Task Proxy_ShouldRouteImageGenerationToImagesEndpointAndReturnInlineData()
    {
        string? capturedPath = null;
        string? capturedAuth = null;
        JsonObject? capturedBody = null;
        var expectedB64 = Convert.ToBase64String(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });

        await using var imageUpstream = new MockOpenAiServer(async (req, stream, ct) =>
        {
            capturedPath = req.Path;
            capturedAuth = req.GetHeader("Authorization");
            capturedBody = JsonNode.Parse(Encoding.UTF8.GetString(req.Body))!.AsObject();

            var json = new JsonObject
            {
                ["data"] = new JsonArray
                {
                    new JsonObject { ["b64_json"] = expectedB64 },
                },
            };
            await ProxyHttpResponse.WriteJsonAsync(stream, HttpStatusCode.OK, json, ct);
        });
        imageUpstream.Start();

        await using var proxy = new GeminiToOpenAiProxy(new OpenAiProxyOptions
        {
            BaseUrl = "http://127.0.0.1:1",
            ApiKey = "sk-chat-key",
            Model = "deepseek-v4-flash",
            ImageBaseUrl = imageUpstream.BaseUrl,
            ImageApiKey = "sk-image-key",
            ImageModel = "gpt-image-1",
        });
        proxy.Start();

        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var geminiReq = """
        {
          "contents": [{ "role": "user", "parts": [{ "text": "white rocket on navy blue" }] }],
          "generationConfig": {
            "responseModalities": ["IMAGE"],
            "imageConfig": { "aspectRatio": "16:9" }
          }
        }
        """;
        using var resp = await http.PostAsync(
            $"{proxy.BaseUrl}/v1beta/models/gemini-2.5-flash-image:generateContent",
            new StringContent(geminiReq, Encoding.UTF8, "application/json"));

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        capturedPath.Should().Be("/v1/images/generations");
        capturedAuth.Should().Be("Bearer sk-image-key");
        capturedBody!["model"]!.GetValue<string>().Should().Be("gpt-image-1");
        capturedBody["prompt"]!.GetValue<string>().Should().Be("white rocket on navy blue");
        capturedBody["size"]!.GetValue<string>().Should().Be("1536x1024");

        var geminiResp = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!.AsObject();
        var inlineData = geminiResp["candidates"]![0]!["content"]!["parts"]![0]!["inlineData"]!.AsObject();
        inlineData["mimeType"]!.GetValue<string>().Should().Be("image/png");
        inlineData["data"]!.GetValue<string>().Should().Be(expectedB64);
    }

    [Fact]
    public async Task Proxy_ShouldDownloadImageUrlFallbackAndReturnInlineData()
    {
        var imageBytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 };
        var expectedB64 = Convert.ToBase64String(imageBytes);

        MockOpenAiServer? server = null;
        server = new MockOpenAiServer(async (req, stream, ct) =>
        {
            if (req.Path == "/generated.jpg")
            {
                var head = "HTTP/1.1 200 OK\r\n" +
                           "Content-Type: image/jpeg\r\n" +
                           $"Content-Length: {imageBytes.Length}\r\n" +
                           "Connection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
                await stream.WriteAsync(imageBytes, ct);
                return;
            }

            var json = new JsonObject
            {
                ["data"] = new JsonArray
                {
                    new JsonObject { ["url"] = $"{server!.BaseUrl}/generated.jpg" },
                },
            };
            await ProxyHttpResponse.WriteJsonAsync(stream, HttpStatusCode.OK, json, ct);
        });
        await using (server)
        {
            server.Start();

            await using var proxy = new GeminiToOpenAiProxy(new OpenAiProxyOptions
            {
                BaseUrl = server.BaseUrl,
                ApiKey = "sk-proxy-test",
                ImageModel = "dall-e-3",
            });
            proxy.Start();

            using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
            var geminiReq = """
            {
              "contents": [{ "role": "user", "parts": [{ "text": "test badge" }] }]
            }
            """;
            using var resp = await http.PostAsync(
                $"{proxy.BaseUrl}/v1beta/models/gemini-2.5-flash-image:generateContent",
                new StringContent(geminiReq, Encoding.UTF8, "application/json"));

            resp.StatusCode.Should().Be(HttpStatusCode.OK);
            var geminiResp = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!.AsObject();
            var inlineData = geminiResp["candidates"]![0]!["content"]!["parts"]![0]!["inlineData"]!.AsObject();
            inlineData["mimeType"]!.GetValue<string>().Should().Be("image/jpeg");
            inlineData["data"]!.GetValue<string>().Should().Be(expectedB64);
        }
    }

    private sealed class MockOpenAiServer : IAsyncDisposable
    {
        private readonly Func<ProxyHttpRequest, Stream, CancellationToken, Task> _handler;
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private Task? _loop;

        public MockOpenAiServer(Func<ProxyHttpRequest, Stream, CancellationToken, Task> handler)
        {
            _handler = handler;
        }

        public string BaseUrl { get; private set; } = "";

        public void Start()
        {
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}";
            _loop = Task.Run(AcceptAsync);
        }

        private async Task AcceptAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                    using (var stream = client.GetStream())
                    {
                        var req = await ProxyHttpRequestReader.ReadAsync(stream, _cts.Token);
                        if (req is not null)
                        {
                            await _handler(req, stream, _cts.Token);
                        }
                    }
                });
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            if (_loop is not null)
            {
                try
                {
                    await _loop.WaitAsync(TimeSpan.FromSeconds(2));
                }
                catch
                {
                    // ignore
                }
            }

            _cts.Dispose();
        }
    }
}
