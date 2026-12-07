using System.Net.WebSockets;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using Cbr.Protocol;
using Cbr.Security;
using Cbr.Transport;

namespace Cbr.Host;

/// <summary>
/// 一条隧道（一个接收端连上来）在这台计算机上的一端：握手、登记业务方法、把事件推给对面。
/// </summary>
/// <remarks>
/// 隧道里的字节是中转看不到的端到端密文（<see cref="SecureChannel"/>），业务是 <see cref="RemoteConnection"/>
/// 上的 JSON-RPC。这里只做转译：接收端的 <c>conversation/attach</c> 交给对应 IDE 的 <see cref="IdeConnection"/>，
/// IDE 推来的 <c>conversation/messages</c> 原样包成隧道事件发回去。
/// </remarks>
internal sealed class TunnelDevice
{
    private const int ConversationListLimit = 50;

    /// <summary>多久发一次心跳。</summary>
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(10);

    /// <summary>多久一点动静都没有就当设备离线（要大于两次心跳的间隔，别误伤网络慢的）。</summary>
    internal static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(45);

    private readonly HostHub _hub;
    private readonly string _tunnel;
    private readonly string _from;
    private readonly Channel<byte[]> _incoming = System.Threading.Channels.Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
    {
        SingleReader = true,
    });
    private readonly CancellationTokenSource _stop = new();
    private RemoteConnection? _connection;
    private int _finished;
    private int _channel;
    private long _lastHeard;

    /// <summary>安全通道建好了（握手、登记业务方法都做完了）：同进程测试等这个信号再发请求。</summary>
    internal event EventHandler? Signals;

    /// <summary>测试里把心跳调短：正式运行时是 10 秒一次、45 秒没动静算离线。</summary>
    internal TimeSpan HeartbeatEvery { get; set; } = HeartbeatInterval;

    /// <summary>测试用的轨迹出口：正式运行时没人设。</summary>
    internal Action<string>? Marks { get; set; }

    /// <summary>多久没动静算离线；空就是 <see cref="IdleTimeout"/>。</summary>
    internal TimeSpan? IdleAfter { get; set; }

    /// <summary>测试用的观测点：每发一次心跳记一下（正式运行时没人设）。</summary>
    internal Action? HeartbeatSent { get; set; }

    public TunnelDevice(HostHub hub, string tunnel, string from, uint channel)
    {
        _hub = hub;
        _tunnel = tunnel;
        _from = from;
        _channel = (int)channel;
    }

    public bool Finished => Volatile.Read(ref _finished) != 0;

    /// <summary>中转给的隧道号：同一台计算机上的几条隧道靠它区分。</summary>
    public string Tunnel => _tunnel;

    /// <summary>这条隧道在宿主登记连接上的小号：中转在建隧道时分配，随 <c>connect</c> 告诉宿主，之后帧头的 Channel 就是它。</summary>
    public uint Channel => (uint)Volatile.Read(ref _channel);

    internal static string KeyOf(uint channel) => channel.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// 设备发来的一帧（读循环按隧道号送进来）。队列不设上限：丢一帧加密记录流就全坏了，
    /// 读循环宁可读得慢一点（中转那头因此背压到设备），也不能在这里丢。
    /// </summary>
    internal void Deliver(byte[] frame)
    {
        if (Finished) return;
        _incoming.Writer.TryWrite(frame);
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref _finished, 1) != 0) return;
        _incoming.Writer.TryComplete();
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        _hub.Forget(this);
    }

    public async Task ServeAsync(CancellationToken hostCancellation) => await ServeAsync(new IncomingFeed(this), null, hostCancellation).ConfigureAwait(false);

    /// <summary>设备发来的帧从 <paramref name="feed"/> 读；宿主发出去的帧照样追加隧道号再交给 <paramref name="sink"/>
    /// （空就是写回中转登记连接）。测试里两者都换成进程内的管道。</summary>
    internal async Task ServeAsync(IMessageTransport feed, Func<byte[], ValueTask>? sink, CancellationToken hostCancellation) =>
        await ServeAsync(feed, sink, hostCancellation, null).ConfigureAwait(false);

    /// <summary>
    /// 设备发来的帧从 <paramref name="feed"/> 读；宿主发出去的帧照样追加隧道号再交给 <paramref name="sink"/>。
    /// 读写本来就是两条路：读的是这台设备的队列，写的是与中转到的那条登记连接。握手也一样——
    /// 拿一条只带读的插座，握手会发不出 M2，所以两半分开交过去。
    /// </summary>
    internal async Task ServeAsync(IMessageTransport feed, Func<byte[], ValueTask>? sink, CancellationToken hostCancellation, Action? started)
    {
        var transport = new TunnelTransport(this, sink);
        await ServeCoreAsync(feed, transport, hostCancellation, started).ConfigureAwait(false);
    }

    private async Task ServeCoreAsync(IMessageTransport receive, IMessageTransport send, CancellationToken hostCancellation, Action? started)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(hostCancellation, _stop.Token);
        Task? watchdog = null;
        Task<SecureChannel>? reading = null;
        try
        {
            // 握手那几步同步发起，放到线程池上跑：调用方（中转的读循环、测试线程）不能被它占住。
            var accepting = SecureChannel.AcceptAsync(receive, send, _hub.Identity, _hub.Description, AcceptAll.Instance, linked.Token);
            reading = Task.Run(() => accepting);
            var channel = await reading.ConfigureAwait(false);
            reading = null;
            Marks?.Invoke("宿主：握手完成");
            var connection = new RemoteConnection(channel);
            // 几条隧道共用一条登记连接：一条在等发送锁时，别让它替别的隧道把帧发出去（见 RemoteConnection）。
            connection.WakeSendersAsynchronously = true;
            // 対面每来一帧就记一次：半死的隧道收不到任何东西，靠它判定。
            connection.DataReceived = (_, _) => Touch();
            connection.On(RemoteProtocol.Hello, RemoteJsonContext.Default.HelloMessage, _ => Touch());
            Register(connection);
            RemoteHello.Answer(connection, new HelloMessage
            {
                AppVersion = HostHub.AppVersion,
                Capabilities = [HostHub.SessionFeature],
                Transport = TransportNegotiation.CreateDefault(),
            });
            _connection = connection;
            Touch();
            connection.Start();
            // 先开看门狗再报“连上了”：测试在这之后才开始一声不吭地等超时，中间不能留出“还没人计时”的空档。
            watchdog = WatchHeartbeatAsync(connection, IdleAfter ?? IdleTimeout, HeartbeatEvery, linked.Token);

            // 让同进程里的测试知道连接起来了；正式运行时没人订阅。
            Signals?.Invoke(this, EventArgs.Empty);
            await connection.Completion.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 宿主整体停下，或者这条隧道被判离线（见 WatchHeartbeatAsync）。
        }
        catch (Exception e) when (e is HandshakeException or IOException or RemoteException or ObjectDisposedException or InvalidOperationException)
        {
            Marks?.Invoke($"宿主：{e.GetType().Name} {e.Message}");
            Log.Error($"隧道 {Short(_tunnel)} 结束：{e.Message}");
        }
        catch (Exception e)
        {
            Marks?.Invoke($"宿主：{e.GetType().Name} {e.Message}");
            Log.Error($"隧道 {Short(_tunnel)} 结束：{e.Message}");
        }
        finally
        {
            Marks?.Invoke("宿主：隧道结束");
            Log.Info($"{_from} 断开了（隧道 {Short(_tunnel)}）");
            // 先摘掉它自己的订阅：腾出来的名额好补给别人。
            _hub.ForgetWatchers(this);
            Stop();
            try { linked.Cancel(); } catch (ObjectDisposedException) { }
            if (_connection is { } connection) await connection.DisposeAsync().ConfigureAwait(false);
            await receive.DisposeAsync().ConfigureAwait(false);
            await send.DisposeAsync().ConfigureAwait(false);
            // 握手那一半还挂在管道上（对端一直不写也不关）时，只有取消能叫醒它。
            if (reading is not null) try { await reading.ConfigureAwait(false); } catch (Exception) { }
            if (watchdog is not null) try { await watchdog.ConfigureAwait(false); } catch (Exception) { }
            try { _stop.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    // ------------------------------------------------------------------ 心跳

    /// <summary>这台设备最近一次有动静的时刻（收到帧、应答心跳都算）。</summary>
    private long LastHeard => Interlocked.Read(ref _lastHeard);

    private void Touch() => Interlocked.Exchange(ref _lastHeard, Environment.TickCount64);

    /// <summary>
    /// 隧道半死的兜底：闲着就发心跳，超过 <paramref name="idle"/> 一点动静都没有就当作设备已经离线，
    /// 直接断掉这条隧道——不再往它投帧，也不让它继续挂着冒充订阅者。
    /// </summary>
    /// <param name="idle">多久没动静算离线；测试里缩短，免得每跑一次等一分钟。</param>
    /// <param name="interval">两次心跳之间隔多久。</param>
    internal async Task WatchHeartbeatAsync(RemoteConnection connection, TimeSpan idle, TimeSpan interval, CancellationToken cancellationToken)
    {
        var lastPing = Environment.TickCount64;
        try
        {
            while (true)
            {
                await Task.Delay(interval, cancellationToken).ConfigureAwait(false);

                if (Environment.TickCount64 - LastHeard > (long)idle.TotalMilliseconds)
                {
                    Log.Info($"{_from} 已经 {idle.TotalSeconds:0.#} 秒没有动静，按离线处理（隧道 {Short(_tunnel)}）");
                    Stop();
                    return;
                }

                if (Environment.TickCount64 - lastPing < (long)interval.TotalMilliseconds) continue;
                lastPing = Environment.TickCount64;
                HeartbeatSent?.Invoke();
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                limit.CancelAfter(interval);
                try { await connection.PingAsync(limit.Token).ConfigureAwait(false); }
                catch (Exception e) when (e is TimeoutException or OperationCanceledException or IOException) { }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    // ------------------------------------------------------------------ 事件

    /// <summary>推给对面一条事件。按项目/会话过滤：界面只看得到的那些。</summary>
    public void Notify<T>(string method, T payload, JsonTypeInfo<T> type, string? projectId, string? conversationId) where T : class
    {
        if (Finished) return;
        if (projectId is not null && conversationId is not null && !IsWatching(projectId, conversationId)) return;

        _ = Task.Run(async () =>
        {
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                limit.CancelAfter(TimeSpan.FromSeconds(15));
                if (_connection is { } connection) await connection.NotifyAsync(method, payload, type, limit.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or RemoteException or InvalidOperationException)
            {
                // 对面没了：读循环随后会看到连接结束。
                Log.Info($"事件 {method} 发不出去：{e.Message}");
            }
        });
    }

    /// <summary>
    /// 这个项目的订阅名额紧了：这台设备正看的会话里有的排到了队上，IDE 不再推它们的增量。
    /// 通知它一次，界面据此重新 attach——宁可让界面重拉一遍，也别让它悄悄停在旧内容上。
    /// </summary>
    internal void Paused(string projectId)
    {
        if (Finished) return;
        Notify(SessionMethods.ConversationPaused, new ProjectRequest { ProjectId = projectId },
            SessionJsonContext.Default.ProjectRequest, projectId, null);
    }

    /// <summary>这条隧道是不是在看这个会话：登记在宿主那份里，所以一台设备掉线只影响它自己。</summary>
    private bool IsWatching(string projectId, string conversationId) => _hub.IsWatching(this, projectId, conversationId);

    // ------------------------------------------------------------------ 业务方法

    private void Register(RemoteConnection connection)
    {
        connection.Handle(SessionMethods.ProjectList, SessionJsonContext.Default.ProjectListResult,
            _ => Task.FromResult(_hub.ProjectInfos()));

        connection.Handle(SessionMethods.ConversationList, SessionJsonContext.Default.ProjectRequest,
            SessionJsonContext.Default.ConversationListResult,
            async (request, token) =>
            {
                var project = Project(request.ProjectId);
                await WaitOnlineAsync(project, TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
                var list = await project.Connection.ListConversationsAsync(ConversationListLimit, token).ConfigureAwait(false);
                project.Conversations = [.. list.Select(item => new ConversationInfo
                {
                    ConversationId = item.Id,
                    Title = string.IsNullOrWhiteSpace(item.Title) ? "新会话" : item.Title,
                    UpdatedAt = item.UpdatedAt,
                })];
                return new ConversationListResult { Conversations = [.. project.Conversations] };
            });

        connection.Handle(SessionMethods.ConversationAttach, SessionJsonContext.Default.ConversationRequest,
            SessionJsonContext.Default.ConversationAttachResult,
            async (request, token) =>
            {
                var project = Project(request.ProjectId);
                await WaitOnlineAsync(project, TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
                var snapshot = await project.Connection.AttachAsync(request.ConversationId, token).ConfigureAwait(false);

                _hub.Watch(this, project.Id, request.ConversationId);
                return Page(project, request, snapshot);
            });

        // 往回翻历史不重新订阅：订阅是 attach 的事，这里只把更早的一页切出来。
        connection.Handle(SessionMethods.ConversationHistory, SessionJsonContext.Default.ConversationRequest,
            SessionJsonContext.Default.ConversationAttachResult,
            async (request, token) =>
            {
                var project = Project(request.ProjectId);
                await WaitOnlineAsync(project, TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
                if (!_hub.IsWatching(this, project.Id, request.ConversationId))
                {
                    throw new RemoteException(RemoteProtocol.InvalidParams, $"会话 {request.ConversationId} 还没有订阅，先 attach。");
                }
                var snapshot = await project.Connection.AttachAsync(request.ConversationId, token).ConfigureAwait(false);
                return Page(project, request, snapshot);
            });

        // 不看了：名额让给别人。
        connection.Handle(SessionMethods.ConversationDetach, SessionJsonContext.Default.ConversationRequest, RemoteJsonContext.Default.Nothing,
            (request, _) =>
            {
                _hub.Unwatch(this, request.ProjectId, request.ConversationId);
                return Task.FromResult(Nothing.Value);
            });

        connection.Handle(SessionMethods.PromptSubmit, SessionJsonContext.Default.PromptRequest, RemoteJsonContext.Default.Nothing,
            async (request, token) =>
            {
                var project = Project(request.ProjectId);
                await WaitOnlineAsync(project, TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
                // 发命令前确保 IDE 订阅着（界面可能没打开这个会话）。
                if (!project.Connection.IsSubscribed(request.ConversationId)) await project.Connection.AttachAsync(request.ConversationId, token).ConfigureAwait(false);
                await project.Connection.PromptAsync(request.ConversationId, request.Prompt, token).ConfigureAwait(false);
                return Nothing.Value;
            });

        connection.Handle(SessionMethods.PromptCancel, SessionJsonContext.Default.ConversationRequest, RemoteJsonContext.Default.Nothing,
            async (request, token) =>
            {
                var project = Project(request.ProjectId);
                await WaitOnlineAsync(project, TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
                await project.Connection.CancelAsync(request.ConversationId, token).ConfigureAwait(false);
                return Nothing.Value;
            });
    }

    /// <summary>给测试用：这条隧道的设备端插座——读的是设备发来的帧（<see cref="Deliver"/>），写出去的帧交给中转。</summary>
    internal IMessageTransport Incoming => new IncomingFeed(this);

    private HostHub.PublishedProject Project(string projectId) =>
        _hub.FindProject(projectId) ?? throw new RemoteException(RemoteProtocol.InvalidParams, $"没有这个项目：{projectId}");

    /// <summary>把 IDE 的整份快照切成请求要的那一页。第一页（没给游标）顺带带上状态与标题。</summary>
    /// <param name="snapshot">IDE 给的整份快照；空表示这次拿不到（在排队），只回一个带游标的空页。</param>
    private static ConversationAttachResult Page(HostHub.PublishedProject project, ConversationRequest request, JsonObject? snapshot)
    {
        var result = new ConversationAttachResult
        {
            SubscriptionId = project.Id + "/" + request.ConversationId,
            Snapshot = new ConversationSnapshot
            {
                Title = project.Conversations.FirstOrDefault(item => item.ConversationId == request.ConversationId)?.Title,
            },
        };

        if (snapshot?["snapshot"]?["messages"] is JsonArray messages)
        {
            ConversationPage.Fill(result, messages, request.Before, request.Limit);
        }
        else
        {
            // 在排队：这一页是空的，但“还有更早的”要说是，不然接收端会以为会话就这么空。
            result.Snapshot.HasMore = string.IsNullOrEmpty(request.Before);
            result.Snapshot.Before = request.Before;
        }

        result.Snapshot.State = snapshot?["snapshot"]?["state"]?.DeepClone() as JsonObject;
        return result;
    }

    private static async Task WaitOnlineAsync(HostHub.PublishedProject project, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!project.Connection.IsConnected)
        {
            if (DateTime.UtcNow > deadline) throw new RemoteException(RemoteProtocol.InternalError, $"IDE 窗口还没连上（pid={project.Instance.Pid}）。");
            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string Short(string id) => id.Length <= 8 ? id : id[..8];

    /// <summary>设备发来的这一半：读隧道自己的队列（读循环按隧道号把帧 <see cref="Deliver"/> 进来）。只读。</summary>
    private sealed class IncomingFeed(TunnelDevice device) : IMessageTransport
    {
        public ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("设备发来的那一半只读。");

        public async ValueTask<byte[]?> ReceiveAsync(int maxLength, CancellationToken cancellationToken = default)
        {
            byte[] frame;
            try
            {
                frame = await device._incoming.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                return null;
            }
            return frame.Length > maxLength ? throw new IOException($"帧 {frame.Length} 字节，超过上限 {maxLength}。") : frame;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>宿主要发的那一半：帧尾追加隧道号，写回中转登记连接。只写。</summary>
    private sealed class TunnelTransport(TunnelDevice device, Func<byte[], ValueTask>? sink) : IMessageTransport
    {
        public async ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default)
        {
            var tagged = FrameHeader.WithTunnelTag(message.Span, device.Channel);
            if (sink is null) await device._hub.SendToRelayAsync(tagged, cancellationToken).ConfigureAwait(false);
            else await sink(tagged).ConfigureAwait(false);
        }

        public ValueTask<byte[]?> ReceiveAsync(int maxLength, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("宿主要发的那一半只写。");

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>本地宿主不设防：能过安全通道密钥校验的设备就放行（接收端本来就连着同一台中转）。</summary>
internal sealed class AcceptAll : IAcceptPolicy
{
    public static AcceptAll Instance { get; } = new();

    public AcceptDecision Decide(PeerOffer offer) => AcceptDecision.Accept;
}
