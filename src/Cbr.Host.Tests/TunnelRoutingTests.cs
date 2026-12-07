using Cbr.Protocol;
using Cbr.Security;
using Cbr.Transport;
using Xunit;

namespace Cbr.Host.Tests;

/// <summary>
/// 隧道半死时的兜底：一声心跳都不回，就按离线处理，隧道自己收尾——不等客户端那边慢慢报错，
/// 也不再挂着冒充订阅者。
/// </summary>
/// <remarks>
/// 真实拓扑里宿主和中转共用一条登记连接、设备读的是自己那条 WebSocket，两边的读队列本来就是分开的。
/// 这里也照此摆（同 <see cref="SubscriptionIsolationTests"/> 里的 <c>Pipe</c>）：设备写出来的帧由测试搬进
/// <see cref="TunnelDevice.Deliver"/>，宿主写出来的帧投回设备的下行。谁都不会去读对方那条队列。
/// </remarks>
public sealed class TunnelRoutingTests
{
    [Fact(Timeout = 60_000)]
    public async Task SilentDeviceIsDroppedAfterIdleTimeout()
    {
        var directory = Path.Combine(Path.GetTempPath(), "cbr-host-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var settings = new HostSettings { DeviceName = "测试机" };
        // 装好的身份：宿主开机时建一次、之后一直用它，握手时设备对的正是它。
        var host = DeviceIdentity.Create();
        settings.Identity = Convert.ToBase64String(host.Export());
        settings.Save(Path.Combine(directory, "settings.json"));
        await using var hub = new HostHub(settings, Path.Combine(directory, "settings.json"), relay: null) { AutoDiscover = false };

        var beats = 0;
        var device = new TunnelDevice(hub, "tunnel-dead", "测试接收端", 7)
        {
            HeartbeatEvery = TimeSpan.FromMilliseconds(200),
            IdleAfter = TimeSpan.FromMilliseconds(600),
            HeartbeatSent = () => Interlocked.Increment(ref beats),
        };
        // 和正式运行一样，隧道登记在宿主上（推送时按它找设备）。
        hub.Track(device);
        var (upDevice, upHost) = InMemoryTransport.CreatePair();
        var (linkHost, linkRelay) = InMemoryTransport.CreatePair();
        var (downHost, downDevice) = InMemoryTransport.CreatePair();
        var token = TestContext.Current.CancellationToken;
        // 设备这一头：写走 up，读走 down（和真接收端的插座一样）。
        var pipe = new Pipe(upDevice, downDevice);
        // 中转两头各搬各的：设备写进插座的字节送进隧道队列，宿主写出来的剥掉隧道号投给设备。
        // 设备握手完就不开读循环了，帧压在下行队列里——它一声不吭，但连接还开着。
        _ = PumpAsync(upHost, device, token);
        // 宿主写出来的帧（带隧道号）由中转剥掉隧道号投回设备的下行；设备读的就是它自己的 downDevice。
        _ = PumpAsync(linkRelay, downHost, token, tagged: true);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // 宿主把看门狗开起来之后才发 Signals：从这一刻起，设备一声不吭就要被判离线。
        device.Signals += (_, _) => started.TrySetResult();
        var serving = Task.Run(() => device.ServeAsync(device.Incoming, frame => linkHost.SendAsync(frame, token),
            token), CancellationToken.None);

        // 设备这边只做握手（ConnectAsync 把 M1..M4 都走完才返回），之后不开读循环，也就不回心跳。
        var peer = await SecureChannel.ConnectAsync(pipe, DeviceIdentity.Create(),
            new DeviceDescription("测试接收端", DeviceKind.Desktop), PeerExpectation.Paired(host.PublicKey),
            cancellationToken: TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        await WaitUntilAsync(() => device.Finished, "长时间没动静后判离线", TestContext.Current.CancellationToken);

        // 设备这一侧彻底不动了：它自己的读循环没开，不会因为对端关掉而收尾。这里主动丢掉它这一半。
        await peer.DisposeAsync();
        await serving.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.True(Volatile.Read(ref beats) > 0, "判定离线之前至少该发过一次心跳");
    }

    [Fact]
    public async Task DeadTunnelDropsFramesInsteadOfThrowing()
    {
        var directory = Path.Combine(Path.GetTempPath(), "cbr-host-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var settings = new HostSettings { DeviceName = "测试机" };
        settings.Save(Path.Combine(directory, "settings.json"));
        await using var hub = new HostHub(settings, Path.Combine(directory, "settings.json"), relay: null) { AutoDiscover = false };

        var device = new TunnelDevice(hub, "tunnel-gone", "测试接收端", 8);
        device.Stop();

        // 已经结束的隧道：帧直接丢，推送也直接丢（不等连接、不报错）。
        Assert.True(device.Finished);
        device.Deliver([1, 2, 3]);
        device.Notify(SessionMethods.ConversationMessages,
            new ConversationDelta { ProjectId = "p", ConversationId = "c" },
            SessionJsonContext.Default.ConversationDelta, "p", "c");
        device.Stop();
    }

    /// <summary>设备那一头：写走 <c>up</c>，读走 <c>down</c>。</summary>
    private sealed class Pipe(IMessageTransport up, IMessageTransport down) : IMessageTransport
    {
        public ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default) =>
            up.SendAsync(message, cancellationToken);

        public ValueTask<byte[]?> ReceiveAsync(int maxLength, CancellationToken cancellationToken = default) =>
            down.ReceiveAsync(maxLength, cancellationToken);

        public ValueTask DisposeAsync() => up.DisposeAsync();
    }

    /// <summary>中转干的活：设备写进插座的字节按隧道号送进隧道队列；宿主写出来的剥掉隧道号投给设备。</summary>
    private static async Task PumpAsync(IMessageTransport socket, TunnelDevice device, CancellationToken cancellationToken) =>
        await PumpAsync(socket, new DeliverTo(device), cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// 中转干的活：设备写进插座的字节送进隧道队列；宿主写出来的帧切掉隧道号投回设备的下行。
    /// 下行这条路每个字节都带号（宿主在上面加号，中转照约定切掉），所以按固定长度切，不做任何猜测。
    /// </summary>
    private static async Task PumpAsync(IMessageTransport from, IMessageTransport to, CancellationToken cancellationToken, bool tagged = false)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var frame = await from.ReceiveAsync(16 * 1024 * 1024, cancellationToken).ConfigureAwait(false);
                if (frame is null) return;
                var payload = frame;
                if (tagged && FrameHeader.TryReadTunnelTag(frame, out _, out var untagged)) payload = untagged;
                await to.SendAsync(payload, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or IOException or System.Threading.Channels.ChannelClosedException)
        {
        }
    }

    /// <summary>中转把设备发来的帧送进隧道队列。</summary>
    private sealed class DeliverTo(TunnelDevice device) : IMessageTransport
    {
        public ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default)
        {
            device.Deliver(message.ToArray());
            return ValueTask.CompletedTask;
        }

        public ValueTask<byte[]?> ReceiveAsync(int maxLength, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("只写。");

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"等不到：{what}");
            await Task.Delay(25, cancellationToken).ConfigureAwait(false);
        }
    }
}
