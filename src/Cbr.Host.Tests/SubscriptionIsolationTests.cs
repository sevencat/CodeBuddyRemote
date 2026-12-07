using System.Text.Json.Nodes;
using Cbr.Host;
using Cbr.Protocol;
using Cbr.Security;
using Cbr.Transport;
using Xunit;

namespace Cbr.Host.Tests;

/// <summary>
/// 两个接收端订阅同一个会话，各自挂在这台计算机的不同隧道上：两边都要持续收到增量，谁断线也不影响另一边。
/// </summary>
/// <remarks>
/// 跑的是真实路线：假 IDE 走命名管道，宿主用 <see cref="HostHub"/> 连它；隧道号来自登记连接（这里由 <see cref="Link"/>
/// 模拟中转），帧经 <see cref="TunnelDevice.Deliver"/> 进隧道自己的队列；安全通道走真实握手，插座是进程内的管道。
/// </remarks>
public sealed class SubscriptionIsolationTests
{
    private const string ConversationId = "conv-1";

    [Fact(Timeout = 120_000)]
    public async Task TwoReceiversOnTheSameConversationBothKeepReceiving()
    {
        await using var lease = new Lease();

        var a = await lease.OpenAsync("tunnel-a", 0x0A0A0A01);
        var b = await lease.OpenAsync("tunnel-b", 0x0B0B0B02);

        var attachA = await a.AttachAsync();
        var attachB = await b.AttachAsync();

        Assert.NotEmpty(attachA.Snapshot.Messages);
        Assert.Equal(attachA.Snapshot.Messages.Count, attachB.Snapshot.Messages.Count);

        // 宿主推一条增量：两条隧道都该收到，而不是“最后连上来的那条”。
        lease.PushMessage(ConversationId, "m-3", "第三轮：两边都该收到");

        var deltaA = await a.NextAsync("A 的增量");
        var deltaB = await b.NextAsync("B 的增量");

        Assert.Equal(ConversationId, deltaA.ConversationId);
        Assert.Equal(ConversationId, deltaB.ConversationId);
        Assert.Contains(deltaA.Ops, op => Text(op) == "m-3");
        Assert.Contains(deltaB.Ops, op => Text(op) == "m-3");

        // 一台设备掉线：只清它自己的订阅，另一边照样收。
        lease.Stop("tunnel-b");
        lease.PushMessage(ConversationId, "m-4", "第四轮：只有 A 还在");

        var next = await a.NextAsync("B 掉线后 A 仍在收增量");
        Assert.Contains(next.Ops, op => Text(op) == "m-4");
        await Lease.WaitUntilAsync(() => b.Tunnel.Finished, "B 的隧道结束");
    }

    [Fact(Timeout = 120_000)]
    public async Task RequestWithoutSubscriptionIsRejected()
    {
        await using var lease = new Lease();
        var a = await lease.OpenAsync("tunnel-a", 0x0A0A0A01);

        // 没 attach 就翻历史：宿主明确拒绝，而不是默默地给一页。
        var error = await Assert.ThrowsAsync<RemoteException>(() => a.RequestAsync(SessionMethods.ConversationHistory,
            new ConversationRequest { ProjectId = lease.ProjectId, ConversationId = ConversationId, Before = "m-2" },
            SessionJsonContext.Default.ConversationRequest, SessionJsonContext.Default.ConversationAttachResult));

        Assert.Contains("订阅", error.Message);
    }

    [Fact(Timeout = 120_000)]
    public async Task NinthConversationIsPausedInsteadOfSilentlyDropped()
    {
        await using var lease = new Lease();
        var a = await lease.OpenAsync("tunnel-a", 0x0A0A0A01);

        // IDE 一条连接最多订 8 个会话：第 9 个订不上，设备要收到通知，不能悄悄停在旧内容上。
        for (var i = 1; i <= IdeConnection.MaxSubscriptions; i++)
        {
            var page = await a.AttachAsync($"conv-{i}");
            Assert.EndsWith("/conv-" + i, page.SubscriptionId);
        }

        await a.AttachAsync($"conv-{IdeConnection.MaxSubscriptions + 1}");
        var paused = await a.NextPausedAsync("第 9 个会话没订上时的通知");
        Assert.Equal(lease.ProjectId, paused.ProjectId);
    }

    private static string? Text(JsonObject op) =>
        op["message"]?["id"] is JsonValue value && value.TryGetValue<string>(out var id) ? id : null;

    /// <summary>
    /// 一台“计算机”的登记连接：一个宿主、一个假 IDE、几条隧道。所有隧道共用这条登记连接，
    /// 宿主写出来的帧按隧道号送回各自的设备（<see cref="Link"/> 做中转那一跳）。
    /// </summary>
    private sealed class Lease : IAsyncDisposable
    {
        private readonly string _directory;
        private readonly HostHub _hub;
        private readonly FakeIde _ide;
        private readonly List<Link> _links = [];
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _connection;

        public Lease()
        {
            _directory = Path.Combine(Path.GetTempPath(), "cbr-host-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);

            var settings = new HostSettings { DeviceName = "测试机" };
            settings.Save(Path.Combine(_directory, "settings.json"));
            _hub = new HostHub(settings, Path.Combine(_directory, "settings.json"), relay: null) { AutoDiscover = false };

            _ide = new FakeIde(_directory,
                FakeIde.Message("m-1", "第一轮"),
                FakeIde.Message("m-2", "第二轮"));
            _hub.AddInstance(_ide.Instance);
            _connection = ConnectAsync();
        }

        public string ProjectId { get; private set; } = "";

        /// <summary>等宿主连上假 IDE。</summary>
        private async Task ConnectAsync()
        {
            Fail.Mark("等宿主连上假 IDE");
            try
            {
                await WaitUntilAsync(() => _hub.ProjectInfos().Projects.Count > 0, "宿主连上假 IDE").ConfigureAwait(false);
                ProjectId = _hub.ProjectInfos().Projects[0].Id;
                await WaitUntilAsync(() => ProjectId.Length > 0, "项目 ID").ConfigureAwait(false);
                Fail.Mark("守卫：宿主已连上假 IDE");
            }
            catch (Exception e)
            {
                Fail.Mark($"守卫：{e.GetType().Name} {e.Message}");
            }
        }

        /// <summary>宿主推一条新消息（等于 IDE 推来一条 <c>conversation/messages</c>）。</summary>
        public void PushMessage(string conversationId, string messageId, string text)
        {
            _ide.Push("conversation/messages", new JsonObject
            {
                ["conversationId"] = conversationId,
                ["ops"] = new JsonArray(new JsonObject
                {
                    ["type"] = "upsert",
                    ["message"] = FakeIde.Message(messageId, text),
                }),
            });
        }

        public void Stop(string tunnel) =>
            _links.FirstOrDefault(link => link.Tunnel == tunnel)?.Stop();

        /// <summary>开一条隧道：宿主这边是 <see cref="TunnelDevice"/>，设备那边是真正的 <see cref="RemoteConnection"/>。</summary>
        public async Task<Device> OpenAsync(string tunnelId, uint channel)
        {
            var device = new TunnelDevice(_hub, tunnelId, tunnelId, channel) { HeartbeatEvery = TimeSpan.FromSeconds(30) };
            // 正式运行时由中转的 connect 消息登记；测试里没有那条消息，自己登记上（推送要按它找设备）。
            _hub.Track(device);
            // 设备 → 宿主：设备写 upDevice，中转线程读 upHost 再 Deliver 进隧道。
            var (upDevice, upHost) = InMemoryTransport.CreatePair();
            // 宿主 → 设备：宿主写 linkHost，中转线程读 linkRelay，剥掉隧道号再写 downHost，设备读 downDevice。
            var (linkHost, linkRelay) = InMemoryTransport.CreatePair();
            var (downHost, downDevice) = InMemoryTransport.CreatePair();
            var link = new Link(device);
            _links.Add(link);

            _ = PumpAsync(upHost, device, _stop.Token);
            // 宿主读的永远是自己那条隧道队列（D）；写出来的帧带隧道号送回插座，由下面那一路转回设备。
            _ = device.ServeAsync(device.Incoming, frame => linkHost.SendAsync(frame), _stop.Token);
            _ = HostToDeviceAsync(linkRelay, downHost, _stop.Token);

            // 设备这一头就在测试线程上握手：和真客户端一样同步发起（放到别的线程上去跑一定会卡，见 AGENTS.md 的测试经验）。
            var connection = await ConnectDeviceAsync(new Pipe(upDevice, downDevice)).ConfigureAwait(false);
            return new Device(device, connection, ProjectId);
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

        /// <summary>设备这一头：走安全通道，再照真接收端的样子发 hello（宿主先等 hello 再登记会话方法）。</summary>
        private async Task<RemoteConnection> ConnectDeviceAsync(IMessageTransport socket)
        {
            var channel = await SecureChannel.ConnectAsync(socket, DeviceIdentity.Create(),
                new DeviceDescription("测试接收端", DeviceKind.Desktop), PeerExpectation.AnyForPairing,
                cancellationToken: _stop.Token).ConfigureAwait(false);
            // 和真接收端一样：先 Start 再接，应答才有人在收。
            var connection = new RemoteConnection(channel);
            connection.Start();
            await RemoteHello.SendAsync(connection, new HelloMessage
            {
                AppVersion = "0.0.0-test",
                Capabilities = [HostHub.SessionFeature],
                Transport = TransportNegotiation.CreateDefault(),
            }, _stop.Token).ConfigureAwait(false);
            return connection;
        }

    /// <summary>中转干的活：设备写进插座的字节，按隧道号送进隧道队列。</summary>
    private static async Task PumpAsync(IMessageTransport socket, TunnelDevice device, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var frame = await socket.ReceiveAsync(16 * 1024 * 1024, cancellationToken).ConfigureAwait(false);
                if (frame is null) return;
                device.Deliver(frame);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or IOException or System.Threading.Channels.ChannelClosedException)
        {
        }
    }

    /// <summary>中转干的另一半：切掉宿主的隧道号，把帧送给这条隧道对应的设备（这条路上每个字节都带号）。</summary>
    private static async Task HostToDeviceAsync(IMessageTransport from, IMessageTransport to, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var frame = await from.ReceiveAsync(16 * 1024 * 1024, cancellationToken).ConfigureAwait(false);
                if (frame is null) return;
                _ = FrameHeader.TryReadTunnelTag(frame, out _, out var payload);
                await to.SendAsync(payload, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or IOException or System.Threading.Channels.ChannelClosedException)
        {
        }
    }

        public static async Task WaitUntilAsync(Func<bool> condition, string what, TimeSpan? timeout = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(20));
            while (!condition())
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException($"等不到：{what}");
                await Task.Delay(25).ConfigureAwait(false);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            foreach (var link in _links) link.Device.Stop();
            await _ide.DisposeAsync().ConfigureAwait(false);
            await _hub.DisposeAsync().ConfigureAwait(false);
            try { await _connection.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
            catch (Exception e) when (e is TimeoutException or OperationCanceledException or InvalidOperationException or IOException) { }
            _stop.Dispose();
            try { Directory.Delete(_directory, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>测试里的“中转那一跳”：只给测试一个停掉某条隧道的把手。</summary>
    private sealed class Link
    {
        public Link(TunnelDevice device) => Device = device;

        public TunnelDevice Device { get; }

        public string Tunnel => Device.Tunnel;

        public void Stop() => Device.Stop();
    }

    /// <summary>接收端那一头：握手完成、hello 也答过的连接，以及它收到的事件。</summary>
    private sealed class Device : IAsyncDisposable
    {
        private readonly System.Threading.Channels.Channel<ConversationDelta> _notifications =
            System.Threading.Channels.Channel.CreateUnbounded<ConversationDelta>();
        private readonly System.Threading.Channels.Channel<ProjectRequest> _paused =
            System.Threading.Channels.Channel.CreateUnbounded<ProjectRequest>();
        private readonly RemoteConnection _connection;

        public Device(TunnelDevice device, RemoteConnection connection, string projectId)
        {
            Tunnel = device;
            ProjectId = projectId;
            _connection = connection;
            _connection.On(SessionMethods.ConversationMessages, SessionJsonContext.Default.ConversationDelta,
                delta => _notifications.Writer.TryWrite(delta));
            _connection.On(SessionMethods.ConversationPaused, SessionJsonContext.Default.ProjectRequest,
                request => _paused.Writer.TryWrite(request));
        }

        /// <summary>宿主给这个 IDE 窗口发的项目号。</summary>
        public string ProjectId { get; }

        /// <summary>宿主这边那一段。</summary>
        public TunnelDevice Tunnel { get; }

        public Task<ConversationAttachResult> AttachAsync(string? conversationId = null) =>
            RequestAsync(SessionMethods.ConversationAttach,
                new ConversationRequest { ProjectId = ProjectId, ConversationId = conversationId ?? ConversationId },
                SessionJsonContext.Default.ConversationRequest, SessionJsonContext.Default.ConversationAttachResult);

        /// <summary>下一条增量；等不到就是超时。</summary>
        public async Task<ConversationDelta> NextAsync(string what)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try
            {
                return await _notifications.Reader.ReadAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"等不到：{what}");
            }
        }

        /// <summary>下一条“名额紧了，重新 attach”的通知；等不到就是超时。</summary>
        public async Task<ProjectRequest> NextPausedAsync(string what)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try
            {
                return await _paused.Reader.ReadAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"等不到：{what}");
            }
        }

        public Task<TResult> RequestAsync<TParams, TResult>(string method, TParams parameters,
            System.Text.Json.Serialization.Metadata.JsonTypeInfo<TParams> parametersType,
            System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResult> resultType)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            return _connection.RequestAsync(method, parameters, parametersType, resultType, limit.Token);
        }

        public ValueTask DisposeAsync() => _connection.DisposeAsync();
    }
}
