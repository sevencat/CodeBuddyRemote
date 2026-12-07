using System.Buffers;
using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Cbr.Protocol;

namespace Cbr.Relay;

/// <summary>中转侧的一条 WebSocket（/v1/host 或 /v1/tunnel/{id}）的收发工具。</summary>
internal static class RelaySocket
{
    public const int MaxMessageBytes = 2 * 1024 * 1024;

    /// <summary>读一条完整消息（文本或二进制），连接关掉时返回 null。</summary>
    public static async Task<(byte[] Bytes, WebSocketMessageType Type)?> ReceiveAsync(WebSocket socket, int maxLength, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Min(maxLength, 16 * 1024));
        var length = 0;
        try
        {
            while (true)
            {
                ValueWebSocketReceiveResult result;
                try
                {
                    result = await socket.ReceiveAsync(buffer.AsMemory(length, Math.Min(buffer.Length, maxLength) - length), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException or IOException)
                {
                    return null;
                }
                if (result.MessageType == WebSocketMessageType.Close) return null;
                length += result.Count;
                if (result.EndOfMessage)
                {
                    if (length > maxLength) return null;
                    return (buffer.AsSpan(0, length).ToArray(), result.MessageType);
                }
                if (length == Math.Min(buffer.Length, maxLength))
                {
                    if (length >= maxLength) return null; // 对方的单条消息过长：断开，别让内存被撑爆
                    var next = ArrayPool<byte>.Shared.Rent((int)Math.Min((long)length * 2, maxLength));
                    buffer.AsSpan(0, length).CopyTo(next);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = next;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static async Task SendTextAsync(WebSocket socket, JsonNode json, CancellationToken cancellationToken = default)
    {
        var bytes = Encoding.UTF8.GetBytes(json.ToJsonString());
        await socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
    }

    public static async Task SendBinaryAsync(WebSocket socket, byte[] bytes, CancellationToken cancellationToken = default)
    {
        await socket.SendAsync(bytes, WebSocketMessageType.Binary, true, cancellationToken).ConfigureAwait(false);
    }

    public static async Task CloseAsync(WebSocket socket, int code, string reason)
    {
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await socket.CloseOutputAsync((WebSocketCloseStatus)code, reason, limit.Token).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException or IOException)
        {
        }
        socket.Abort();
    }
}

/// <summary>
/// 一台在线的计算机：中转在这条连接上推“有人要连你”。
///
/// 宿主登记之后，这条连接先只收控制消息；挂上隧道以后，它同时也是那些隧道的宿主端——
/// 主机端的每一帧都从这条连接里读出来，按帧头里的隧道号分给各自的隧道（见 <see cref="Attach"/>）。
/// 几台设备同时连同一台计算机，各走各的隧道，谁也顶不掉谁。
/// </summary>
internal sealed class HostSession(WebSocket socket, string nonce, string hostId)
{
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly object _gate = new();
    private readonly Dictionary<string, TunnelEndpoint> _attached = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, TunnelEndpoint> _byChannel = [];

    public WebSocket Socket { get; } = socket;

    /// <summary>这台计算机的设备号。</summary>
    public string HostId { get; } = hostId;

    /// <summary>这次登记用的随机数（base64）：设备据它核对“connect”确实来自中转。</summary>
    public string Nonce { get; } = nonce;

    public IReadOnlyList<string> Features { get; set; } = [];

    /// <summary>当前挂在这条连接上的隧道端点。</summary>
    public IReadOnlyCollection<TunnelEndpoint> Attached
    {
        get { lock (_gate) return [.. _attached.Values]; }
    }

    /// <summary>一条隧道在这条连接上的小号：帧头里的 Channel 就是它，0 留给控制通道。</summary>
    /// <remarks>
    /// 按（宿主设备号, 隧道 id）算，而不是按挂上的先后数：两边都不必存表，
    /// 拿同一个隧道 id 算出来的号永远一样。
    /// </remarks>
    public uint ChannelOf(string tunnelId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(HostId + "\n" + tunnelId));
        var number = BinaryPrimitives.ReadUInt32LittleEndian(hash) & 0x7FFFFFFF;
        return number == 0 ? 1 : number;
    }

    /// <summary>把隧道挂上来，并记下它的小号。同一条隧道重复挂就先摘旧的。</summary>
    public bool Attach(TunnelEndpoint endpoint, uint channel)
    {
        lock (_gate)
        {
            if (_attached.TryGetValue(endpoint.Tunnel.Id, out var replaced)) _byChannel.Remove(replaced.HostChannel);
            _attached[endpoint.Tunnel.Id] = endpoint;
            _byChannel[channel] = endpoint;
            endpoint.HostChannel = channel;
            return true;
        }
    }

    public void Detach(TunnelEndpoint endpoint)
    {
        lock (_gate)
        {
            if (_attached.TryGetValue(endpoint.Tunnel.Id, out var current) && ReferenceEquals(current, endpoint)) _attached.Remove(endpoint.Tunnel.Id);
            if (endpoint.HostChannel is var channel && channel != 0 && _byChannel.TryGetValue(channel, out var owner) && ReferenceEquals(owner, endpoint)) _byChannel.Remove(channel);
        }
    }

    private TunnelEndpoint? Find(uint channel)
    {
        lock (_gate) return _byChannel.GetValueOrDefault(channel);
    }

    /// <summary>这条连接上唯一的发送锁：控制消息与隧道数据帧共用它。</summary>
    public SemaphoreSlim SendLock { get; } = new(1, 1);

    public async Task SendAsync(JsonNode json, CancellationToken cancellationToken)
    {
        await _send.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await SendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { await RelaySocket.SendTextAsync(Socket, json, cancellationToken).ConfigureAwait(false); }
            finally { SendLock.Release(); }
        }
        finally { _send.Release(); }
    }

    /// <summary>把隧道里传来的一帧原样写给计算机。中转不改内容：端到端密文它本来就改不了。</summary>
    public async Task SendBinaryAsync(byte[] frame, CancellationToken cancellationToken)
    {
        await SendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await RelaySocket.SendBinaryAsync(Socket, frame, cancellationToken).ConfigureAwait(false); }
        finally { SendLock.Release(); }
    }

    /// <summary>
    /// 从宿主读到的一帧：按开头的隧道号分给设备端的队列，再转发——设备收到的仍是宿主发出的原样记录。
    /// 返回 false 表示这条隧道的对端已经排不进队了，读循环该收尾。
    /// </summary>
    /// <remarks>
    /// 隧道号不能放在帧尾再靠“看起来像不像”去找：密文记录是 6 字节到 1 MiB 之间的任意字节，
    /// 帧尾本来就常有 4 个字节，按启发式剥会把真实记录切坏。放在开头则每帧必然能按固定长度切开。
    /// </remarks>
    public bool ForwardFromHost(byte[] frame, out TunnelEndpoint? endpoint)
    {
        endpoint = null;
        if (!FrameHeader.TryReadTunnelTag(frame, out var channel, out var payload) || Find(channel) is not { } target) return true;

        if (target.Peer is not { } peer || !peer.TryEnqueue(payload)) return false;
        endpoint = target;
        return true;
    }

    /// <summary>这条连接已经收尾了。别在这里 Dispose 发送锁：可能有写循环正等着它。</summary>
    public void Release() => Socket.Abort();

    /// <summary>
    /// 登记连接（这条 WebSocket）里每一帧带不带隧道号。测试里直接走中转、不经宿主时关掉它：
    /// 那种情况下发帧的不是 <see cref="TunnelEndpoint"/>，不会加号，硬切反而会把密文切坏。
    /// </summary>
    internal static bool Tagged { get; set; } = true;

    /// <summary>测试用：关掉标签（或打开回来）。</summary>
    internal static void UseTunnelTags(bool tagged) => Tagged = tagged;
}

/// <summary>
/// 隧道的一端：一端发来的每条消息原样转给另一端。中转读不懂、也改不了里面的内容。
/// 设备端是自己的 WebSocket；宿主端就用宿主登记时那条连接写出去。
/// </summary>
internal sealed class TunnelEndpoint : IAsyncDisposable
{
    public const int ClosePeerGone = 4000;

    // 注意：入队的那一条就是“原文”，中转从不改写它，所以没必要在这里再抄一份。
    private readonly Channel<byte[]> _outbox = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(256)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true,
        SingleWriter = false,
    });
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _send = new(1, 1);
    private Task? _writer;
    private int _broken;

    /// <summary>“排队”这一步本身。默认排进 <see cref="_outbox"/>；测试里可以换掉。</summary>
    private Func<byte[], bool> _enqueue = null!;

    public TunnelEndpoint(RelayState.TunnelRecord tunnel, bool isHost)
    {
        Tunnel = tunnel;
        IsHost = isHost;
        _enqueue = EnqueueDefault;
    }

    public RelayState.TunnelRecord Tunnel { get; }
    public bool IsHost { get; }

    /// <summary>这条隧道在宿主登记连接上的号（见 <see cref="HostSession.ChannelOf"/>）；设备端没有号。</summary>
    public uint HostChannel { get; set; }

    /// <summary>对端：本端收到的消息都排进它的队列。</summary>
    public TunnelEndpoint? Peer { get; set; }

    public void Start(RelayState state)
    {
        _writer = Task.Run(() => WriteLoopAsync(state));
    }

    private async Task WriteLoopAsync(RelayState state)
    {
        try
        {
            await foreach (var message in _outbox.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                // 已收到的消息要发到对面才算数，所以这里不跟着 _stop 取消，只给每次发送一个上限。
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                if (IsHost)
                {
                    if (Tunnel.Host.Host is not { } host) throw new InvalidOperationException("宿主已经不在了。");
                    await host.SendBinaryAsync(message, limit.Token).ConfigureAwait(false);
                }
                else
                {
                    if (Tunnel.DeviceSocket is not { } device) throw new InvalidOperationException("设备端已经不在了。");
                    await RelaySocket.SendBinaryAsync(device, message, limit.Token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException or IOException)
        {
            // 源头只能在这里：发不出去就是对端没了，让本端也收尾。
            MarkBroken();
        }
    }

    /// <summary>写循环发现连接已坏；读循环看到它就停下来收尾。</summary>
    public bool Broken => Volatile.Read(ref _broken) != 0;

    public void MarkBroken()
    {
        Interlocked.Exchange(ref _broken, 1);
        _outbox.Writer.TryComplete();
    }

    /// <summary>收下这一端排进来的消息：默认排进发往对面的队列，测试里换成自己收下。</summary>
    internal Func<byte[], bool> Enqueue
    {
        get => _enqueue;
        set => _enqueue = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// 把一条消息排进发往对面的队列；排满了说明对面读得慢，宁可断开也不无限堆内存。
    /// 已经坏掉的端点一律拒收：这时队列已封口，硬塞进去只会让调用方以为“送出去了”。
    /// </summary>
    public bool TryEnqueue(byte[] message)
    {
        if (Broken) return false;
        return _enqueue(message);
    }

    /// <summary>默认的排队方式：排进发往对面的队列。</summary>
    private bool EnqueueDefault(byte[] message) => _outbox.Writer.TryWrite(message);

    public void Finish() => _outbox.Writer.TryComplete();

    /// <summary>隧道被关掉：让写循环发完剩下的，再把这一端对应的连接关掉。</summary>
    public void Abort(string why)
    {
        if (_stop.IsCancellationRequested) return;
        _outbox.Writer.TryComplete();
        if (Tunnel.DeviceSocket is { } device) _ = RelaySocket.CloseAsync(device, ClosePeerGone, why);
        _ = Task.Run(async () =>
        {
            // 给写循环两秒把队列里剩下的消息发完。
            if (_writer is not null) await Task.WhenAny(_writer, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
            MarkBroken();
            _stop.Cancel();
        });
    }

    public async ValueTask DisposeAsync()
    {
        _outbox.Writer.TryComplete();
        if (_writer is not null)
        {
            // 先让写循环把已经排进来的消息发完（最多两秒），再通知它停下。
            try { await _writer.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (Exception e) when (e is TimeoutException or OperationCanceledException) { }
        }
        _stop.Cancel();
        if (_writer is not null)
        {
            try { await _writer.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
        _stop.Dispose();
    }
}
