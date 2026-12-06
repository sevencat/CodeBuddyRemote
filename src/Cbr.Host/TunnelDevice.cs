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

    private readonly HostHub _hub;
    private readonly string _tunnel;
    private readonly string _from;
    private readonly Channel<byte[]> _incoming = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(8)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.Wait,
    });
    private readonly CancellationTokenSource _stop = new();
    private readonly List<(string ProjectId, string ConversationId)> _subscriptions = [];
    private readonly object _subscriptionsGate = new();
    private RemoteConnection? _connection;
    private int _finished;

    public TunnelDevice(HostHub hub, string tunnel, string from)
    {
        _hub = hub;
        _tunnel = tunnel;
        _from = from;
    }

    public bool Finished => Volatile.Read(ref _finished) != 0;

    /// <summary>设备发来的一帧。队列满就让读循环等，绝不丢帧——丢一帧加密记录流就全坏了。</summary>
    public void Post(byte[] frame)
    {
        if (Finished) return;
        // WriteAsync 同步完成时几乎零开销；没完成时才挂一个后续，把异常收掉。
        var pending = _incoming.Writer.WriteAsync(frame);
        if (!pending.IsCompletedSuccessfully) _ = pending.AsTask().ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref _finished, 1) != 0) return;
        _incoming.Writer.TryComplete();
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        _hub.Forget(this);
    }

    public async Task ServeAsync(CancellationToken hostCancellation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(hostCancellation, _stop.Token);
        var transport = new TunnelTransport(this);
        try
        {
            var channel = await SecureChannel.AcceptAsync(transport, _hub.Identity, _hub.Description, AcceptAll.Instance, linked.Token).ConfigureAwait(false);
            var connection = new RemoteConnection(channel);
            Register(connection);
            RemoteHello.Answer(connection, new HelloMessage
            {
                AppVersion = HostHub.AppVersion,
                Capabilities = [HostHub.SessionFeature],
                Transport = TransportNegotiation.CreateDefault(),
            });
            _connection = connection;
            connection.Start();

            Log.Info($"{_from} 已建立安全通道（{channel.PeerDescription.Name}）");
            await connection.Completion.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e) when (e is HandshakeException or IOException or RemoteException or ObjectDisposedException or InvalidOperationException)
        {
            Log.Error($"隧道 {Short(_tunnel)} 结束：{e.Message}");
        }
        finally
        {
            Log.Info($"{_from} 断开了（隧道 {Short(_tunnel)}）");
            Stop();
            if (_connection is { } connection) await connection.DisposeAsync().ConfigureAwait(false);
            await transport.DisposeAsync().ConfigureAwait(false);
            try { _stop.Dispose(); } catch (ObjectDisposedException) { }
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

    private bool IsWatching(string projectId, string conversationId)
    {
        lock (_subscriptionsGate)
        {
            return _subscriptions.Any(item =>
                string.Equals(item.ProjectId, projectId, StringComparison.Ordinal)
                && string.Equals(item.ConversationId, conversationId, StringComparison.Ordinal));
        }
    }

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

                lock (_subscriptionsGate)
                {
                    if (!_subscriptions.Contains((project.Id, request.ConversationId))) _subscriptions.Add((project.Id, request.ConversationId));
                }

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
                    foreach (var message in messages) result.Snapshot.Messages.Add(message?.DeepClone());
                }
                result.Snapshot.State = snapshot?["snapshot"]?["state"]?.DeepClone() as JsonObject;
                return result;
            });

        connection.Handle(SessionMethods.PromptSubmit, SessionJsonContext.Default.PromptRequest, RemoteJsonContext.Default.Nothing,
            async (request, token) =>
            {
                var project = Project(request.ProjectId);
                await WaitOnlineAsync(project, TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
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

    private HostHub.PublishedProject Project(string projectId) =>
        _hub.FindProject(projectId) ?? throw new RemoteException(RemoteProtocol.InvalidParams, $"没有这个项目：{projectId}");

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

    /// <summary>隧道的一端：设备发来的帧进队列，宿主要发的帧写回中转登记连接。</summary>
    private sealed class TunnelTransport(TunnelDevice device) : IMessageTransport
    {
        public ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default) =>
            new(device._hub.SendToRelayAsync(message.ToArray(), cancellationToken));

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

        public ValueTask DisposeAsync()
        {
            device.Stop();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>本地宿主不设防：能过安全通道密钥校验的设备就放行（接收端本来就连着同一台中转）。</summary>
internal sealed class AcceptAll : IAcceptPolicy
{
    public static AcceptAll Instance { get; } = new();

    public AcceptDecision Decide(PeerOffer offer) => AcceptDecision.Accept;
}
