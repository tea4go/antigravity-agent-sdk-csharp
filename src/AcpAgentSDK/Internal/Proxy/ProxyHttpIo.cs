using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AcpAgentSDK.Internal.Proxy;

/// <summary>最小 HTTP/1.1 请求对象，用于本地代理解析请求行、头部与正文。</summary>
internal sealed class ProxyHttpRequest
{
    public required string Method { get; init; }

    public required string Target { get; init; }

    public required string Path { get; init; }

    public required string Query { get; init; }

    public required Dictionary<string, string> Headers { get; init; }

    public required byte[] Body { get; init; }

    public string? GetHeader(string name) =>
        Headers.TryGetValue(name, out var value) ? value : null;
}

/// <summary>最小 HTTP/1.1 响应写出辅助。</summary>
internal static class ProxyHttpResponse
{
    public static async Task WriteJsonAsync(
        Stream stream,
        HttpStatusCode status,
        JsonNode? body,
        CancellationToken cancellationToken)
    {
        var payload = body is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(body.ToJsonString());
        var head = $"HTTP/1.1 {(int)status} {ReasonPhrase(status)}\r\n" +
                   "Content-Type: application/json; charset=utf-8\r\n" +
                   $"Content-Length: {payload.Length}\r\n" +
                   "Connection: close\r\n" +
                   "\r\n";
        var headBytes = Encoding.ASCII.GetBytes(head);
        await stream.WriteAsync(headBytes, cancellationToken).ConfigureAwait(false);
        if (payload.Length > 0)
        {
            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        }

        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task WriteErrorAsync(
        Stream stream,
        HttpStatusCode status,
        string message,
        CancellationToken cancellationToken)
    {
        var body = new JsonObject
        {
            ["error"] = new JsonObject
            {
                ["code"] = (int)status,
                ["message"] = message,
                ["status"] = status.ToString().ToUpperInvariant(),
            },
        };
        await WriteJsonAsync(stream, status, body, cancellationToken).ConfigureAwait(false);
    }

    public static async Task StartSseAsync(Stream stream, CancellationToken cancellationToken)
    {
        var head = "HTTP/1.1 200 OK\r\n" +
                   "Content-Type: text/event-stream; charset=utf-8\r\n" +
                   "Cache-Control: no-cache\r\n" +
                   "Connection: close\r\n" +
                   "\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task WriteSseDataAsync(Stream stream, JsonNode data, CancellationToken cancellationToken)
    {
        var line = "data: " + data.ToJsonString() + "\r\n\r\n";
        await stream.WriteAsync(Encoding.UTF8.GetBytes(line), cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string ReasonPhrase(HttpStatusCode status) => status switch
    {
        HttpStatusCode.OK => "OK",
        HttpStatusCode.BadRequest => "Bad Request",
        HttpStatusCode.Unauthorized => "Unauthorized",
        HttpStatusCode.Forbidden => "Forbidden",
        HttpStatusCode.NotFound => "Not Found",
        HttpStatusCode.RequestTimeout => "Request Timeout",
        HttpStatusCode.TooManyRequests => "Too Many Requests",
        HttpStatusCode.InternalServerError => "Internal Server Error",
        HttpStatusCode.BadGateway => "Bad Gateway",
        HttpStatusCode.ServiceUnavailable => "Service Unavailable",
        HttpStatusCode.GatewayTimeout => "Gateway Timeout",
        _ => status.ToString(),
    };
}

/// <summary>从网络流按行读取并解析最小 HTTP/1.1 请求。</summary>
internal static class ProxyHttpRequestReader
{
    private const int MaxHeaderBytes = 64 * 1024;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);

    public static async Task<ProxyHttpRequest?> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(ReadTimeout);

        using var received = new MemoryStream();
        var readBuffer = new byte[4096];
        var headerEnd = -1;

        while (headerEnd < 0)
        {
            var read = await stream.ReadAsync(readBuffer, timeoutCts.Token).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }

            received.Write(readBuffer, 0, read);
            headerEnd = FindHeaderEnd(received.GetBuffer().AsSpan(0, (int)received.Length));
            if (headerEnd < 0 && received.Length > MaxHeaderBytes)
            {
                throw new InvalidDataException("HTTP header exceeds maximum allowed size.");
            }
        }

        var headerText = Encoding.ASCII.GetString(received.GetBuffer(), 0, headerEnd);
        var lines = headerText.Split("\r\n");
        var requestLine = lines[0].Split(' ');
        if (requestLine.Length < 2)
        {
            return null;
        }

        var method = requestLine[0];
        var target = requestLine[1];
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
        }

        var (path, query) = SplitTarget(target);
        var bodyOffset = headerEnd + 4;
        var initialBodyLength = Math.Max(0, (int)received.Length - bodyOffset);
        var initialBody = initialBodyLength > 0
            ? received.GetBuffer().AsSpan(bodyOffset, initialBodyLength).ToArray()
            : Array.Empty<byte>();
        var body = await ReadBodyAsync(stream, initialBody, headers, timeoutCts.Token).ConfigureAwait(false);

        return new ProxyHttpRequest
        {
            Method = method,
            Target = target,
            Path = path,
            Query = query,
            Headers = headers,
            Body = body,
        };
    }

    private static (string Path, string Query) SplitTarget(string target)
    {
        var schemeIdx = target.IndexOf("://", StringComparison.Ordinal);
        if (schemeIdx >= 0)
        {
            var slash = target.IndexOf('/', schemeIdx + 3);
            target = slash < 0 ? "/" : target[slash..];
        }

        var q = target.IndexOf('?');
        return q < 0 ? (target, "") : (target[..q], target[(q + 1)..]);
    }

    private static int FindHeaderEnd(ReadOnlySpan<byte> span)
    {
        for (var i = 0; i + 3 < span.Length; i++)
        {
            if (span[i] == '\r' && span[i + 1] == '\n' && span[i + 2] == '\r' && span[i + 3] == '\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static async Task<byte[]> ReadBodyAsync(
        Stream stream,
        byte[] initialBody,
        Dictionary<string, string> headers,
        CancellationToken cancellationToken)
    {
        if (headers.TryGetValue("Transfer-Encoding", out var te)
            && te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            return await ReadChunkedBodyAsync(stream, initialBody, cancellationToken).ConfigureAwait(false);
        }

        if (headers.TryGetValue("Content-Length", out var lengthText)
            && int.TryParse(lengthText, out var length)
            && length >= 0)
        {
            var body = new byte[length];
            var offset = Math.Min(initialBody.Length, length);
            Array.Copy(initialBody, body, offset);
            while (offset < length)
            {
                var read = await stream.ReadAsync(body.AsMemory(offset, length - offset), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                offset += read;
            }

            return offset == length ? body : body[..offset];
        }

        return initialBody;
    }

    private static async Task<byte[]> ReadChunkedBodyAsync(
        Stream stream,
        byte[] initialBody,
        CancellationToken cancellationToken)
    {
        using var received = new MemoryStream();
        received.Write(initialBody, 0, initialBody.Length);
        using var decoded = new MemoryStream();
        var readBuffer = new byte[4096];
        var position = 0;

        while (true)
        {
            var span = received.GetBuffer().AsSpan(position, (int)received.Length - position);
            var lineEnd = span.IndexOf("\r\n"u8);
            if (lineEnd >= 0)
            {
                var sizeText = Encoding.ASCII.GetString(span[..lineEnd]).Split(';')[0].Trim();
                if (!int.TryParse(sizeText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var size))
                {
                    return decoded.ToArray();
                }

                var chunkStart = lineEnd + 2;
                if (span.Length >= chunkStart + size + 2)
                {
                    if (size == 0)
                    {
                        return decoded.ToArray();
                    }

                    decoded.Write(span.Slice(chunkStart, size));
                    position += chunkStart + size + 2;
                    continue;
                }
            }

            var read = await stream.ReadAsync(readBuffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return decoded.ToArray();
            }

            received.Write(readBuffer, 0, read);
        }
    }
}
