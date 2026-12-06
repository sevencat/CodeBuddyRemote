using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace Cbr.Protocol;

/// <summary>The version of the messages inside the secure channel, and the error codes both sides use.</summary>
public static class RemoteProtocol
{
    public const int Version = 1;

    public const string Hello = "hello";

    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;
    /// <summary>A request, answer or event does not fit in one frame. The connection stays up.</summary>
    public const int MessageTooLarge = -33004;
}

/// <summary>Names of payload compression algorithms negotiated in <see cref="TransportNegotiation.Compression"/>.</summary>
public static class CompressionAlgorithms
{
    public const string Brotli = "brotli";
    public const string Deflate = "deflate";
}

/// <summary>Protocol constants shared by both sides.</summary>
public static class RemoteMethods
{
    /// <summary>The chunk size of a binary stream frame (<see cref="FrameType.StreamData"/>).</summary>
    public const int StreamChunkBytes = 64 * 1024;
}

/// <summary>The other side answered a request with an error.</summary>
public sealed class RemoteException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}

/// <summary>Frame-level negotiation exchanged inside <see cref="HelloMessage.Transport"/>.</summary>
public sealed class TransportNegotiation
{
    public int FrameVersion { get; set; } = 2;
    /// <summary>Supported compression algorithms in preference order; the host's answer lists the single chosen algorithm.</summary>
    public List<string>? Compression { get; set; }
    /// <summary>Minimum payload size in bytes before compression is attempted.</summary>
    public int? CompressThreshold { get; set; }
    /// <summary>The largest frame payload, once decompressed, this side accepts.</summary>
    public int? MaxPayloadBytes { get; set; }

    public static TransportNegotiation CreateDefault() => new()
    {
        FrameVersion = 2,
        Compression = [CompressionAlgorithms.Brotli, CompressionAlgorithms.Deflate],
        CompressThreshold = 1024,
        MaxPayloadBytes = 16 * 1024 * 1024,
    };
}

/// <summary>What each side tells the other first: its protocol version, its app, and what it can do.</summary>
public sealed class HelloMessage
{
    public int Protocol { get; set; } = RemoteProtocol.Version;
    public string AppVersion { get; set; } = "";
    /// <summary>Features this side has, by name. A feature is used only when both sides list it.</summary>
    public List<string> Capabilities { get; set; } = [];
    public TransportNegotiation? Transport { get; set; }
}

/// <summary>What a device signs when it registers a control connection at a relay: <c>SHA-256("cbr-relay/1 host\n" ‖ nonce)</c>.</summary>
public static class RelayRegistration
{
    /// <summary>The label a host signs at <c>/v1/host</c>; the same one a relay verifies.</summary>
    public static readonly byte[] HostLabel = "cbr-relay/1 host\n"u8.ToArray();

    /// <summary>The label a device signs at <c>/v1/auth/key</c>; the same one a relay verifies.</summary>
    public static readonly byte[] KeyLoginLabel = "cbr-relay/1 key-login\n"u8.ToArray();

    public static byte[] Hash(ReadOnlySpan<byte> label, ReadOnlySpan<byte> value)
    {
        var input = new byte[label.Length + value.Length];
        label.CopyTo(input);
        value.CopyTo(input.AsSpan(label.Length));
        return SHA256.HashData(input);
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(HelloMessage))]
[JsonSerializable(typeof(TransportNegotiation))]
[JsonSerializable(typeof(Nothing))]
public sealed partial class RemoteJsonContext : JsonSerializerContext;

/// <summary>An empty answer.</summary>
public sealed class Nothing
{
    public static Nothing Value { get; } = new();
}
