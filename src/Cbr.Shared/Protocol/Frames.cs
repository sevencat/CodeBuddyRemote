using System.Buffers.Binary;
using Cbr.Security;

namespace Cbr.Protocol;

/// <summary>What a message inside the secure channel is (design/12-远程操作.md §6.1, design/remote/传输协议v2与多传输优化.md §3.1).</summary>
public enum FrameType : byte
{
    /// <summary>JSON: a method call that expects a <see cref="Response"/>.</summary>
    Request = 0x01,
    Response = 0x02,
    /// <summary>JSON: a method call nobody answers (an event).</summary>
    Notification = 0x03,
    /// <summary>8 bytes of timestamp ticks; answered with <see cref="Pong"/> for RTT measurement and idle keep-alive.</summary>
    Ping = 0x04,
    /// <summary>8 bytes of timestamp ticks echoed back from a <see cref="Ping"/>.</summary>
    Pong = 0x05,
    /// <summary>Host to device: 8 bytes of position, then the terminal's output from there.</summary>
    Output = 0x10,
    /// <summary>Host to device: 8 bytes of position and one of kind, then a resize or a reset that takes effect at that place in the output.</summary>
    Record = 0x11,
    /// <summary>Device to host: bytes typed into the terminal.</summary>
    Input = 0x12,
    /// <summary>Device to host: 8 bytes, the position up to which it has processed the output.</summary>
    Ack = 0x13,
    /// <summary>
    /// Host to device, right after a terminal was attached: one byte of flags (bit 0: this is the last piece), then a
    /// piece of the terminal's snapshot. The output that follows starts where the snapshot ends.
    /// </summary>
    Snapshot = 0x14,
    /// <summary>Raw binary chunk of a file or upload stream on a dedicated channel (v2).</summary>
    StreamData = 0x15,
    /// <summary>Marks the end of a binary stream on a channel: 1 byte of status (0 = completed, 1 = aborted) and optional UTF-8 error text (v2).</summary>
    StreamEnd = 0x16,
    /// <summary>Receiver to sender on a binary stream channel: 8 bytes (LE), total bytes consumed so far for sliding-window flow control (v2).</summary>
    StreamWindow = 0x17,
}

[Flags]
public enum FrameFlags : byte
{
    None = 0,
    /// <summary>A receiver that does not know this frame's type drops it instead of ending the connection.</summary>
    Droppable = 0x01,
    /// <summary>The payload is compressed with <see cref="FrameCodec"/> (1 byte algorithm id + 4 bytes uncompressed length + compressed data).</summary>
    Compressed = 0x02,
    /// <summary>Sent ahead of queued bulk frames when the connection's send lock is contended.</summary>
    HighPriority = 0x04,
}

/// <summary>The six bytes before every payload: type, flags and the channel (a terminal or binary stream on this connection; 0 for control).</summary>
public readonly record struct FrameHeader(FrameType Type, FrameFlags Flags, uint Channel)
{
    public const int Length = 6;

    public static bool IsKnown(FrameType type) =>
        type is FrameType.Request or FrameType.Response or FrameType.Notification
            or FrameType.Ping or FrameType.Pong
            or FrameType.Output or FrameType.Record or FrameType.Input or FrameType.Ack or FrameType.Snapshot
            or FrameType.StreamData or FrameType.StreamEnd or FrameType.StreamWindow;

    /// <summary>True when this frame should jump ahead of queued bulk data frames under contention.</summary>
    public bool IsHighPriority =>
        Flags.HasFlag(FrameFlags.HighPriority)
        || Type is FrameType.Input or FrameType.Ack or FrameType.Ping or FrameType.Pong or FrameType.StreamWindow;

    /// <summary>Writes the 6-byte header at the start of <paramref name="destination"/>.</summary>
    public void Write(Span<byte> destination)
    {
        destination[0] = (byte)Type;
        destination[1] = (byte)Flags;
        BinaryPrimitives.WriteUInt32LittleEndian(destination[2..], Channel);
    }

    /// <summary>The frame as one message: the header, then the payload.</summary>
    public byte[] Wrap(ReadOnlySpan<byte> payload)
    {
        var message = new byte[Length + payload.Length];
        Write(message);
        payload.CopyTo(message.AsSpan(Length));
        return message;
    }

    /// <summary>The header of a message; false when it is too short to have one.</summary>
    public static bool TryRead(ReadOnlySpan<byte> message, out FrameHeader header)
    {
        if (message.Length < Length)
        {
            header = default;
            return false;
        }
        header = new FrameHeader((FrameType)message[0], (FrameFlags)message[1], BinaryPrimitives.ReadUInt32LittleEndian(message[2..]));
        return true;
    }

    /// <summary>
    /// The relay's tunnel tag: four little-endian bytes in front of the packed frame, outside the encryption.
    /// The relay neither reads nor writes the ciphertext inside; the tag only says which tunnel's bytes these are,
    /// so a host with several tunnels on one connection can hand each frame to the right reader.
    /// </summary>
    /// <remarks>
    /// 放在开头而不是末尾：末尾只能靠长度去猜“是不是带了号”，而密文记录本身是 6 字节起的任意字节，
    /// 常有看起来像标签的帧尾，猜错就把真实记录切坏（握手、心跳都会莫名失效）。开头则每帧必然能按固定长度切开。
    /// </remarks>
    public const int TunnelTagLength = 4;

    /// <summary>Prepends the tunnel tag to an already packed frame.</summary>
    public static byte[] WithTunnelTag(ReadOnlySpan<byte> message, uint tunnel)
    {
        var tagged = new byte[TunnelTagLength + message.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(tagged, tunnel);
        message.CopyTo(tagged.AsSpan(TunnelTagLength));
        return tagged;
    }

    /// <summary>
    /// Splits a message that came over a host's registration connection into its tunnel and the frame behind the tag;
    /// false when the message is too short to carry one, or longer than any frame plus its tag.
    /// </summary>
    /// <remarks>
    /// 登记连接上的每条二进制消息都是“4 字节隧道号 + 宿主打包好的一帧”，双方按这个约定收发，所以这里不做猜测。
    /// 不要拿它去试探别的连接上的字节：那里的记录没有标签，硬切会把密文切坏。
    /// </remarks>
    public static bool TryReadTunnelTag(ReadOnlySpan<byte> message, out uint tunnel, out byte[] frame)
    {
        tunnel = 0;
        var length = message.Length - TunnelTagLength;
        if (length < FrameHeader.Length || length > SecureChannel.MaxMessageLength)
        {
            frame = [];
            return false;
        }
        tunnel = BinaryPrimitives.ReadUInt32LittleEndian(message);
        frame = message[TunnelTagLength..].ToArray();
        return true;
    }
}
