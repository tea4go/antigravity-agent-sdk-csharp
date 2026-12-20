using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AcpAgentSDK.Internal.Proxy;

/// <summary>
/// 进程内轻量 Gemini→OpenAI 本地转发代理（仅监听 127.0.0.1，零第三方依赖）。
/// </summary>
internal sealed class GeminiToOpenAiProxy : IAsyncDisposable
{
    private readonly OpenAiProxyOptions _options;
    private readonly string _upstreamUrl;
    private readonly string _imageUpstreamUrl;
    private readonly string _imageApiKey;
    private readonly HttpClient _httpClient;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();

    private Task? _acceptTask;
    private int _port;
    private bool _started;
    private bool _disposed;

    public GeminiToOpenAiProxy(OpenAiProxyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _upstreamUrl = GeminiOpenAiTranslator.ResolveChatCompletionsUrl(options.BaseUrl);
        _imageUpstreamUrl = GeminiOpenAiTranslator.ResolveImagesGenerationsUrl(
            string.IsNullOrWhiteSpace(options.ImageBaseUrl) ? options.BaseUrl : options.ImageBaseUrl!);
        _imageApiKey = string.IsNullOrWhiteSpace(options.ImageApiKey) ? options.ApiKey : options.ImageApiKey!;

        // 本地转发代理请求第三方 OpenAI 上游时直连，避免被注入给 agy 子进程的代理误拦截。
        var handler = new HttpClientHandler
        {
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };
        _httpClient = new HttpClient(handler)
        {
            Timeout = options.UpstreamTimeout,
        };
        _listener = new TcpListener(IPAddress.Loopback, 0);
    }

    /// <summary>代理监听根地址（例如 <c>http://127.0.0.1:54321</c>）。</summary>
    public string BaseUrl => _port > 0
        ? $"http://127.0.0.1:{_port}"
        : throw new InvalidOperationException("Proxy has not been started.");

    /// <summary>启动本地监听循环。</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(GeminiToOpenAiProxy));
            }

            if (_started)
            {
                return;
            }

            _listener.Start();
            _port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _started = true;
            _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? acceptTask;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            acceptTask = _acceptTask;
            _acceptTask = null;
        }

        try
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }
        catch
        {
            // 忽略取消阶段异常。
        }

        try
        {
            _listener.Stop();
        }
        catch
        {
            // 忽略停止监听异常。
        }

        if (acceptTask is not null)
        {
            try
            {
                await acceptTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // 最佳努力等待接受循环退出。
            }
        }

        _httpClient.Dispose();
        _cts.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client, cancellationToken), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            client.NoDelay = true;
            using var stream = client.GetStream();

            try
            {
                var request = await ProxyHttpRequestReader.ReadAsync(stream, cancellationToken).ConfigureAwait(false);
                if (request is null)
                {
                    return;
                }

                await DispatchRequestAsync(request, stream, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 连接被取消或代理关闭。
            }
            catch (IOException)
            {
                // 对端断开连接。
            }
            catch (Exception ex)
            {
                try
                {
                    await ProxyHttpResponse.WriteErrorAsync(
                        stream,
                        HttpStatusCode.InternalServerError,
                        $"Local Gemini-to-OpenAI proxy error: {ex.Message}",
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // 忽略写回错误响应时的管道异常。
                }
            }
        }
    }

    private async Task DispatchRequestAsync(
        ProxyHttpRequest request,
        Stream responseStream,
        CancellationToken cancellationToken)
    {
        // GET /v1beta/models* -> 返回空列表，兼容 agy 启动时的模型探测。
        if (string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase)
            && request.Path.StartsWith("/v1beta/models", StringComparison.OrdinalIgnoreCase))
        {
            await ProxyHttpResponse.WriteJsonAsync(
                responseStream,
                HttpStatusCode.OK,
                new JsonObject { ["models"] = new JsonArray() },
                cancellationToken).ConfigureAwait(false);
            return;
        }

        // POST /v1beta/models/<model>:streamGenerateContent 或 :generateContent
        if (string.Equals(request.Method, "POST", StringComparison.OrdinalIgnoreCase)
            && (request.Path.Contains(":streamGenerateContent", StringComparison.OrdinalIgnoreCase)
                || request.Path.Contains(":generateContent", StringComparison.OrdinalIgnoreCase)))
        {
            await HandleGenerateContentAsync(request, responseStream, cancellationToken).ConfigureAwait(false);
            return;
        }

        await ProxyHttpResponse.WriteErrorAsync(
            responseStream,
            HttpStatusCode.NotFound,
            $"Unsupported Gemini proxy endpoint: {request.Method} {request.Path}",
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleGenerateContentAsync(
        ProxyHttpRequest request,
        Stream responseStream,
        CancellationToken cancellationToken)
    {
        JsonObject geminiBody;
        try
        {
            var bodyText = Encoding.UTF8.GetString(request.Body);
            geminiBody = JsonNode.Parse(bodyText) as JsonObject
                ?? throw new JsonException("Request body must be a JSON object.");
        }
        catch (Exception ex)
        {
            await ProxyHttpResponse.WriteErrorAsync(
                responseStream,
                HttpStatusCode.BadRequest,
                $"Invalid Gemini request JSON: {ex.Message}",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var isStreaming = GeminiOpenAiTranslator.IsStreamingRequest(request.Path, request.Query);
        var pathModel = GeminiOpenAiTranslator.ExtractModelFromPath(request.Path);

        if (GeminiOpenAiTranslator.IsImageGenerationRequest(geminiBody, pathModel))
        {
            await HandleImageGenerationAsync(geminiBody, isStreaming, responseStream, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var targetModel = !string.IsNullOrWhiteSpace(_options.Model) ? _options.Model! : pathModel;

        var openAiRequestJson = GeminiOpenAiTranslator.TranslateRequest(geminiBody, targetModel, isStreaming);

        using var upstreamReq = new HttpRequestMessage(HttpMethod.Post, _upstreamUrl)
        {
            Content = new StringContent(openAiRequestJson.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        upstreamReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);

        HttpResponseMessage upstreamResp;
        try
        {
            upstreamResp = await _httpClient.SendAsync(
                upstreamReq,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            await ProxyHttpResponse.WriteErrorAsync(
                responseStream,
                HttpStatusCode.BadGateway,
                $"Failed to reach OpenAI upstream '{_upstreamUrl}': {ex.Message}",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        using (upstreamResp)
        {
            if (!upstreamResp.IsSuccessStatusCode)
            {
                var errText = await upstreamResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var message = ExtractUpstreamErrorMessage(errText, upstreamResp.StatusCode);
                await ProxyHttpResponse.WriteErrorAsync(
                    responseStream,
                    upstreamResp.StatusCode,
                    message,
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            if (isStreaming)
            {
                await StreamOpenAiToGeminiAsync(upstreamResp, responseStream, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var raw = await upstreamResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                JsonObject openAiObj;
                try
                {
                    openAiObj = JsonNode.Parse(raw) as JsonObject
                        ?? throw new JsonException("Upstream response is not a JSON object.");
                }
                catch (Exception ex)
                {
                    await ProxyHttpResponse.WriteErrorAsync(
                        responseStream,
                        HttpStatusCode.BadGateway,
                        $"Invalid JSON from OpenAI upstream: {ex.Message}",
                        cancellationToken).ConfigureAwait(false);
                    return;
                }

                var geminiResp = GeminiOpenAiTranslator.TranslateNonStreamingResponse(openAiObj);
                await ProxyHttpResponse.WriteJsonAsync(
                    responseStream,
                    HttpStatusCode.OK,
                    geminiResp,
                    cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleImageGenerationAsync(
        JsonObject geminiBody,
        bool isStreaming,
        Stream responseStream,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.ImageModel))
        {
            await ProxyHttpResponse.WriteErrorAsync(
                responseStream,
                HttpStatusCode.BadRequest,
                "Image generation is not supported by the current model configuration (OpenAiProxy.ImageModel is not set).",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var imageReqJson = GeminiOpenAiTranslator.TranslateImageGenerationRequest(geminiBody, _options.ImageModel!);
        using var upstreamReq = new HttpRequestMessage(HttpMethod.Post, _imageUpstreamUrl)
        {
            Content = new StringContent(imageReqJson.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        upstreamReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _imageApiKey);

        HttpResponseMessage upstreamResp;
        try
        {
            upstreamResp = await _httpClient.SendAsync(
                upstreamReq,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            await ProxyHttpResponse.WriteErrorAsync(
                responseStream,
                HttpStatusCode.BadGateway,
                $"Failed to reach OpenAI image upstream '{_imageUpstreamUrl}': {ex.Message}",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        using (upstreamResp)
        {
            var raw = await upstreamResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!upstreamResp.IsSuccessStatusCode)
            {
                var message = ExtractUpstreamErrorMessage(raw, upstreamResp.StatusCode);
                await ProxyHttpResponse.WriteErrorAsync(
                    responseStream,
                    upstreamResp.StatusCode,
                    message,
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            JsonObject imageRespObj;
            try
            {
                imageRespObj = JsonNode.Parse(raw) as JsonObject
                    ?? throw new JsonException("Upstream image response is not a JSON object.");
            }
            catch (Exception ex)
            {
                await ProxyHttpResponse.WriteErrorAsync(
                    responseStream,
                    HttpStatusCode.BadGateway,
                    $"Invalid JSON from OpenAI image upstream: {ex.Message}",
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            var firstItem = imageRespObj["data"] is JsonArray dataArr && dataArr.Count > 0
                ? dataArr[0] as JsonObject
                : null;
            if (firstItem is null)
            {
                await ProxyHttpResponse.WriteErrorAsync(
                    responseStream,
                    HttpStatusCode.BadGateway,
                    "OpenAI image upstream returned empty data array.",
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            var base64 = GeminiOpenAiTranslator.GetNonEmptyString(firstItem["b64_json"]);
            var mimeType = ResolveImageMimeType(GeminiOpenAiTranslator.GetNonEmptyString(imageRespObj["output_format"]));

            if (base64 is null)
            {
                var imageUrl = GeminiOpenAiTranslator.GetNonEmptyString(firstItem["url"]);
                if (imageUrl is null)
                {
                    await ProxyHttpResponse.WriteErrorAsync(
                        responseStream,
                        HttpStatusCode.BadGateway,
                        "OpenAI image upstream returned neither b64_json nor url.",
                        cancellationToken).ConfigureAwait(false);
                    return;
                }

                try
                {
                    using var dlResp = await _httpClient.GetAsync(imageUrl, cancellationToken).ConfigureAwait(false);
                    if (!dlResp.IsSuccessStatusCode)
                    {
                        await ProxyHttpResponse.WriteErrorAsync(
                            responseStream,
                            HttpStatusCode.BadGateway,
                            $"Failed to download generated image from '{imageUrl}': HTTP {(int)dlResp.StatusCode}.",
                            cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    var bytes = await dlResp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                    base64 = Convert.ToBase64String(bytes);
                    if (dlResp.Content.Headers.ContentType?.MediaType is { Length: > 0 } contentType
                        && contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                    {
                        mimeType = contentType;
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }

                    await ProxyHttpResponse.WriteErrorAsync(
                        responseStream,
                        HttpStatusCode.BadGateway,
                        $"Failed to download generated image from '{imageUrl}': {ex.Message}",
                        cancellationToken).ConfigureAwait(false);
                    return;
                }
            }

            var geminiResp = GeminiOpenAiTranslator.BuildGeminiImageResponse(base64, mimeType);
            if (isStreaming)
            {
                await ProxyHttpResponse.StartSseAsync(responseStream, cancellationToken).ConfigureAwait(false);
                await ProxyHttpResponse.WriteSseDataAsync(responseStream, geminiResp, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await ProxyHttpResponse.WriteJsonAsync(
                    responseStream,
                    HttpStatusCode.OK,
                    geminiResp,
                    cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static string ResolveImageMimeType(string? outputFormat)
    {
        return outputFormat?.Trim().ToLowerInvariant() switch
        {
            "jpeg" or "jpg" => "image/jpeg",
            "webp" => "image/webp",
            _ => "image/png",
        };
    }

    private static async Task StreamOpenAiToGeminiAsync(
        HttpResponseMessage upstreamResp,
        Stream responseStream,
        CancellationToken cancellationToken)
    {
        await ProxyHttpResponse.StartSseAsync(responseStream, cancellationToken).ConfigureAwait(false);

        await using var upstreamStream = await upstreamResp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var sseReader = new OpenAiSseReader();
        var converter = GeminiOpenAiTranslator.CreateStreamConverter();
        var buffer = new byte[4096];

        while (true)
        {
            var read = await upstreamStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            foreach (var chunk in sseReader.Feed(buffer.AsSpan(0, read)))
            {
                if (converter.ProcessChunk(chunk) is { } geminiChunk)
                {
                    await ProxyHttpResponse.WriteSseDataAsync(responseStream, geminiChunk, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }

        foreach (var chunk in sseReader.Flush())
        {
            if (converter.ProcessChunk(chunk) is { } geminiChunk)
            {
                await ProxyHttpResponse.WriteSseDataAsync(responseStream, geminiChunk, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        if (converter.FlushPending() is { } pending)
        {
            await ProxyHttpResponse.WriteSseDataAsync(responseStream, pending, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static string ExtractUpstreamErrorMessage(string rawBody, HttpStatusCode status)
    {
        if (!string.IsNullOrWhiteSpace(rawBody))
        {
            try
            {
                var node = JsonNode.Parse(rawBody);
                if (node?["error"] is JsonObject errObj
                    && GeminiOpenAiTranslator.GetNonEmptyString(errObj["message"]) is { } msg)
                {
                    return msg;
                }

                if (node?["error"] is JsonValue errVal && errVal.TryGetValue<string>(out var errStr) && errStr.Length > 0)
                {
                    return errStr;
                }
            }
            catch (JsonException)
            {
                // 非 JSON 错误正文直接回退原文。
            }

            return rawBody.Length > 1000 ? rawBody[..1000] : rawBody;
        }

        return $"OpenAI upstream returned HTTP {(int)status} ({status}).";
    }
}
