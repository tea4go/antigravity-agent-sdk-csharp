using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AntigravityAgentSDK.Acp;

/// <summary>JSON-RPC 2.0 请求 ID，支持整数和字符串。</summary>
[JsonConverter(typeof(JsonRpcRequestIdConverter))]
public readonly struct JsonRpcRequestId : IEquatable<JsonRpcRequestId>
{
    private readonly long _numberValue;
    private readonly string? _stringValue;
    private readonly byte _kind; // 0 = unset, 1 = number, 2 = string

    public JsonRpcRequestId(long value)
    {
        _numberValue = value;
        _stringValue = null;
        _kind = 1;
    }

    public JsonRpcRequestId(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        _numberValue = 0;
        _stringValue = value;
        _kind = 2;
    }

    public bool IsValid => _kind != 0;

    public bool IsNumber => _kind == 1;

    public bool IsString => _kind == 2;

    public long NumberValue => _numberValue;

    public string? StringValue => _stringValue;

    public static implicit operator JsonRpcRequestId(long value) => new(value);

    public static implicit operator JsonRpcRequestId(int value) => new(value);

    public static implicit operator JsonRpcRequestId(string value) => new(value);

    public bool Equals(JsonRpcRequestId other)
    {
        if (_kind != other._kind)
        {
            return false;
        }

        return _kind switch
        {
            1 => _numberValue == other._numberValue,
            2 => string.Equals(_stringValue, other._stringValue, StringComparison.Ordinal),
            _ => true,
        };
    }

    public override bool Equals(object? obj) => obj is JsonRpcRequestId other && Equals(other);

    public override int GetHashCode() => _kind switch
    {
        1 => HashCode.Combine(_kind, _numberValue),
        2 => HashCode.Combine(_kind, _stringValue),
        _ => 0,
    };

    public override string ToString() => _kind switch
    {
        1 => _numberValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
        2 => _stringValue ?? "",
        _ => "<unset>",
    };

    public static bool operator ==(JsonRpcRequestId left, JsonRpcRequestId right) => left.Equals(right);

    public static bool operator !=(JsonRpcRequestId left, JsonRpcRequestId right) => !left.Equals(right);
}

internal sealed class JsonRpcRequestIdConverter : JsonConverter<JsonRpcRequestId>
{
    public override JsonRpcRequestId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return reader.TokenType switch
        {
            JsonTokenType.Number => new JsonRpcRequestId(reader.GetInt64()),
            JsonTokenType.String => new JsonRpcRequestId(reader.GetString() ?? ""),
            JsonTokenType.Null => default,
            _ => throw new JsonException($"Unsupported JSON-RPC id token: {reader.TokenType}"),
        };
    }

    public override void Write(Utf8JsonWriter writer, JsonRpcRequestId value, JsonSerializerOptions options)
    {
        if (value.IsNumber)
        {
            writer.WriteNumberValue(value.NumberValue);
        }
        else if (value.IsString)
        {
            writer.WriteStringValue(value.StringValue);
        }
        else
        {
            writer.WriteNullValue();
        }
    }
}

/// <summary>JSON-RPC 2.0 错误对象。</summary>
public sealed record JsonRpcError
{
    [JsonPropertyName("code")]
    public int Code { get; init; }

    [JsonPropertyName("message")]
    public string Message { get; init; } = "";

    [JsonPropertyName("data")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonNode? Data { get; init; }
}

/// <summary>JSON-RPC 2.0 报文基类。</summary>
public abstract record JsonRpcMessage
{
    [JsonPropertyName("jsonrpc")]
    public string JsonRpc { get; init; } = "2.0";
}

/// <summary>JSON-RPC 2.0 请求报文。</summary>
public sealed record JsonRpcRequest : JsonRpcMessage
{
    [JsonPropertyName("id")]
    public JsonRpcRequestId Id { get; set; }

    [JsonPropertyName("method")]
    public required string Method { get; init; }

    [JsonPropertyName("params")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonNode? Params { get; init; }
}

/// <summary>JSON-RPC 2.0 通知报文（无 id）。</summary>
public sealed record JsonRpcNotification : JsonRpcMessage
{
    [JsonPropertyName("method")]
    public required string Method { get; init; }

    [JsonPropertyName("params")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonNode? Params { get; init; }
}

/// <summary>JSON-RPC 2.0 响应报文。</summary>
public sealed record JsonRpcResponse : JsonRpcMessage
{
    [JsonPropertyName("id")]
    public JsonRpcRequestId Id { get; init; }

    [JsonPropertyName("result")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonNode? Result { get; init; }

    [JsonPropertyName("error")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonRpcError? Error { get; init; }
}
