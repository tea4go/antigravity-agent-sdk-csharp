using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AcpAgentSDK.Internal.Proxy;

/// <summary>
/// OpenAI Chat Completions SSE 增量解析器。
/// 输入为原始 UTF-8 字节流（支持跨 chunk 的多字节字符与多行 data），输出解析后的 JSON 对象。
/// </summary>
internal sealed class OpenAiSseReader
{
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private readonly StringBuilder _buffer = new();

    /// <summary>喂入一段 UTF-8 字节，返回本次完整收到的 JSON 块。</summary>
    public List<JsonObject> Feed(ReadOnlySpan<byte> bytes)
    {
        var results = new List<JsonObject>();
        if (bytes.Length == 0)
        {
            return results;
        }

        // 无论是否立即产出字符，都必须调用 GetChars，才能把不完整的多字节 UTF-8 前缀写入解码器内部状态。
        var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
        var written = _decoder.GetChars(bytes, chars, flush: false);
        if (written > 0)
        {
            _buffer.Append(chars, 0, written);
        }

        DrainLines(results);
        return results;
    }

    /// <summary>输入结束，冲刷编码器与缓冲区中残留的最后一行。</summary>
    public List<JsonObject> Flush()
    {
        var results = new List<JsonObject>();
        var charCount = _decoder.GetCharCount(ReadOnlySpan<byte>.Empty, flush: true);
        if (charCount > 0)
        {
            var chars = new char[charCount];
            var written = _decoder.GetChars(ReadOnlySpan<byte>.Empty, chars, flush: true);
            _buffer.Append(chars, 0, written);
        }

        DrainLines(results);

        if (_buffer.Length > 0)
        {
            var tail = _buffer.ToString();
            _buffer.Clear();
            ProcessLine(tail, results);
        }

        return results;
    }

    private void DrainLines(List<JsonObject> results)
    {
        while (true)
        {
            var text = _buffer.ToString();
            var idx = FindLineBreak(text);
            if (idx < 0)
            {
                break;
            }

            // 若最后一个字符是 '\r'，先保留等待下一包确认是否为 '\r\n'，除非由 Flush 触发。
            if (text[idx] == '\r' && idx + 1 == text.Length)
            {
                break;
            }

            var line = text[..idx];
            var consumed = idx + (text[idx] == '\r' && idx + 1 < text.Length && text[idx + 1] == '\n' ? 2 : 1);
            _buffer.Remove(0, consumed);

            ProcessLine(line, results);
        }
    }

    private static int FindLineBreak(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n' || text[i] == '\r')
            {
                return i;
            }
        }

        return -1;
    }

    private static void ProcessLine(string line, List<JsonObject> results)
    {
        if (line.Length == 0)
        {
            return;
        }

        if (!line.StartsWith("data:", StringComparison.Ordinal))
        {
            return;
        }

        var data = line[5..].Trim();
        if (data.Length == 0 || string.Equals(data, "[DONE]", StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            var node = JsonNode.Parse(data);
            if (node is JsonObject obj)
            {
                results.Add(obj);
            }
        }
        catch (JsonException)
        {
            // 忽略畸形 SSE 数据块。
        }
    }
}
