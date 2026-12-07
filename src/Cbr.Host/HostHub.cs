using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Cbr.Protocol;
using Cbr.Relay;
using Cbr.Security;

namespace Cbr.Host;

/// <summary>
/// 转发客户端的核心：扫 IDE 实例 → 连命名管道 → 登录中转 → 登记 → 每来一条隧道就在里面转发 JSON-RPC。
/// </summary>
/// <remarks>
/// 一条登记连接同时跑两类消息：**文本**是中转的控制消息（<c>registered</c>、<c>connect</c>、<c>features</c>），
/// **二进制**是隧道里某个设备发来的帧。中转从不解密，所以这里不信任它：每条 <c>connect</c> 都核对自己当初
/// 登记时的随机数，确认这条隧道确实是有人要连这台计算机。
/// </remarks>
public sealed class HostHub : IAsyncDisposable
{
    internal const string SessionFeature = "sessions/1";
    internal const string AppVersion = "1.0";
    private const int ConversationListLimit = 50;

    /// <summary>往中转登记连接上写帧时要等多久（几台设备同时收同一会话时才会真等）。</summary>
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(15);

    private readonly HostSettings _settings;
    private readonly string _settingsPath;
    /// <summary>要登记的中转；空就是不连中转（同进程测试）。</summary>
    private readonly Uri? _relay;
    private readonly DeviceIdentity _identity;
    private readonly DeviceDescription _description;
    private readonly List<PublishedProject> _projects = [];
    /// <summary>这条登记连接上挂着的隧道，按隧道 id 索引：二进制帧就是按它分给各条隧道的。</summary>
    private readonly Dictionary<string, TunnelDevice> _devices = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();

    private ClientWebSocket? _hostSocket;
    private int _discoveryRunning;

    /// <param name="relay">
    /// 要登记的中转地址；显式传 null 表示不连中转（同进程测试直接用 <see cref="Track"/> 挂隧道）。
    /// 不传就是设置里那个。
    /// </param>
    public HostHub(HostSettings settings, string settingsPath, Uri? relay)
    {
        _relay = relay;
        _settings = settings;
        _settingsPath = settingsPath;

        if (string.IsNullOrEmpty(settings.Identity))
        {
            _identity = DeviceIdentity.Create();
            settings.Identity = Convert.ToBase64String(_identity.Export());
            settings.Save(settingsPath);
        }
        else
        {
            _identity = DeviceIdentity.Import(Convert.FromBase64String(settings.Identity));
        }

        _description = new DeviceDescription(settings.DeviceName, DeviceKind.Desktop);
    }

    public string DeviceId => _identity.Id;

    /// <summary>这台计算机在安全通道里报的身份。</summary>
    internal DeviceIdentity Identity => _identity;

    internal DeviceDescription Description => _description;

    /// <summary>定时扫描本机 IDE。同进程测试里挂的是假 IDE，扫到的都是真窗口，关掉免得反复“窗口没了”。</summary>
    internal bool AutoDiscover { get; set; } = true;

    /// <summary>
    /// 挂上一个 IDE 窗口，不经过扫描（同进程测试里用假 IDE）。
    /// 之后 <see cref="FindProject"/>、<see cref="ProjectInfos"/> 都能看到它，隧道里的方法回调也走它。
    /// </summary>
    /// <returns>发布出去的项目。</returns>
    internal PublishedProject AddInstance(IdeInstance instance)
    {
        var key = KeyOf(instance);
        var existing = FindByKey(key);
        if (existing is not null) return existing;
        Attach(instance, key);
        return FindByKey(key) ?? throw new InvalidOperationException("项目没有发布出去。");
    }

    /// <summary>读循环里扫到项目，隧道里的方法回调要用。</summary>
    internal PublishedProject? FindProject(string projectId)
    {
        lock (_gate) return _projects.FirstOrDefault(project => string.Equals(project.Id, projectId, StringComparison.Ordinal));
    }

    internal ProjectListResult ProjectInfos()
    {
        lock (_gate) return new ProjectListResult { Projects = [.. _projects.Select(StatusOf)] };
    }

    /// <summary>跑起来：先发布现有的 IDE 窗口，然后一直维持中转登记直到取消。</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        Log.Info($"本机设备 {DeviceId}（{_description.Name}）");

        Discover();
        _ = Task.Run(() => DiscoverLoopAsync(linked.Token), linked.Token);

        if (_relay is null) return;
        await RelayLoopAsync(linked.Token).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ 实例发现

    private async Task DiscoverLoopAsync(CancellationToken cancellationToken)
    {
        if (!_settings.AutoDiscover || !AutoDiscover) return;
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
                Discover();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>扫一遍本机 IDE，把还没发布的工作区挂上去；已经没了的工作区标成离线。</summary>
    private void Discover()
    {
        // 主循环与定时器都可能进来，扫描本身很快，串行化免得同一个窗口挂两条连接。
        if (Interlocked.Exchange(ref _discoveryRunning, 1) != 0) return;
        try
        {
            IReadOnlyList<IdeInstance> alive;
            try
            {
                alive = IdeInstanceScanner.ScanAlive();
            }
            catch (Exception e)
            {
                // 扫描只是发现新窗口；出什么岔子都不该把整个宿主带走（之前一次「拒绝访问」就让宿主退出了）。
                Log.Info($"扫描 IDE 实例失败：{e.Message}");
                return;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var instance in alive)
            {
                var key = KeyOf(instance);
                seen.Add(key);
                if (FindByKey(key) is not null) continue;
                Attach(instance, key);
            }

            foreach (var project in _projects.ToList())
            {
                if (seen.Contains(project.Key)) continue;
                Log.Info($"IDE 窗口没了：{project.Name}（pid={project.Instance.Pid}）");
                Remove(project, "IDE 已关闭");
            }
        }
        finally
        {
            Interlocked.Exchange(ref _discoveryRunning, 0);
        }
    }

    private static string KeyOf(IdeInstance instance) =>
        string.IsNullOrWhiteSpace(instance.Cwd) ? $"pid:{instance.Pid}" : instance.Cwd.TrimEnd('\\', '/').ToLowerInvariant();

    // ------------------------------------------------------------------ 项目 = IDE 实例

    private void Attach(IdeInstance instance, string key)
    {
        var project = new PublishedProject(key, instance, ProjectIdOf(key), _description.Name);
        project.Connection.OnEvent += (method, parameters) => OnIdeEvent(project, method, parameters);
        project.Connection.ConnectedChanged += (online, reason) => OnIdeConnectionChanged(project, online, reason);
        project.Connection.ConversationsChanged += () => _ = RefreshConversationsAsync(project);

        lock (_gate) _projects.Add(project);
        Log.Info($"发布项目 {project.Name}（pid={instance.Pid}，{instance.Cwd}）");
        project.Connection.Start();
        PublishProjects();
    }

    private void Remove(PublishedProject project, string reason)
    {
        lock (_gate) _projects.Remove(project);
        project.Removed = true;
        _ = project.Connection.DisposeAsync();
        Log.Info($"停止发布 {project.Name}：{reason}");
        PublishProjects();
    }

    private void OnIdeConnectionChanged(PublishedProject project, bool online, string? reason)
    {
        if (project.Removed) return;
        project.Online = online;
        project.Status = online ? null : reason ?? "未连接";
        Log.Info($"项目 {project.Name}：{(online ? "已连上" : "离线 " + project.Status)}");
        PublishProjects();
        if (online) _ = RefreshConversationsAsync(project);
    }

    /// <summary>会话列表变了：先记下来，再推给正在看这个项目的设备。</summary>
    private async Task RefreshConversationsAsync(PublishedProject project)
    {
        try
        {
            var list = await project.Connection.ListConversationsAsync(ConversationListLimit, _stop.Token).ConfigureAwait(false);
            project.Conversations = [.. list.Select(item => new ConversationInfo
            {
                ConversationId = item.Id,
                Title = string.IsNullOrWhiteSpace(item.Title) ? "新会话" : item.Title,
                UpdatedAt = item.UpdatedAt,
            })];
            var result = new ProjectConversationsResult { ProjectId = project.Id, Conversations = [.. project.Conversations] };
            PublishEvent(SessionMethods.ConversationChanged, result, SessionJsonContext.Default.ProjectConversationsResult);
        }
        catch (Exception e) when (e is IOException or TimeoutException or IdeException or InvalidOperationException)
        {
            Log.Info($"项目 {project.Name} 的会话列表拉取失败：{e.Message}");
        }
    }

    /// <summary>IDE 推来的增量：原样转给订阅了这条会话的设备。</summary>
    /// <summary>IDE 推来一条事件：原样包成接收端看得懂的形状发给订阅了它的每条隧道。</summary>
    internal void OnIdeEvent(PublishedProject project, string method, JsonObject parameters)
    {
        var conversationId = Text(parameters["conversationId"]);
        if (string.IsNullOrEmpty(conversationId)) return;

        if (method == "conversation/messages")
        {
            var delta = new ConversationDelta
            {
                ProjectId = project.Id,
                ConversationId = conversationId,
                Reset = parameters["reset"] is JsonValue reset && reset.TryGetValue<bool>(out var flag) && flag,
                State = parameters["state"]?.DeepClone() as JsonObject,
            };
            if (parameters["ops"] is JsonArray ops)
            {
                foreach (var op in ops) if (op is JsonObject item) delta.Ops.Add((JsonObject)item.DeepClone());
            }
            PublishEvent(SessionMethods.ConversationMessages, delta, SessionJsonContext.Default.ConversationDelta, project.Id, conversationId);
        }
        else if (method == "conversation/state")
        {
            var state = new ConversationStateChanged
            {
                ProjectId = project.Id,
                ConversationId = conversationId,
                State = parameters["state"]?.DeepClone() as JsonObject,
            };
            PublishEvent(SessionMethods.ConversationState, state, SessionJsonContext.Default.ConversationStateChanged, project.Id, conversationId);
        }
    }

    private string ProjectIdOf(string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(DeviceId + "\n" + key));
        return Convert.ToHexStringLower(hash.AsSpan(0, 8));
    }

    private PublishedProject? FindByKey(string key)
    {
        lock (_gate) return _projects.FirstOrDefault(project => string.Equals(project.Key, key, StringComparison.OrdinalIgnoreCase));
    }

    private ProjectInfo StatusOf(PublishedProject project) => new()
    {
        Id = project.Id,
        Name = project.Name,
        Folder = project.Instance.Cwd,
        HostDeviceId = DeviceId,
        HostName = _description.Name,
        Pid = project.Instance.Pid,
        Online = project.Online,
        Status = project.Status,
    };

    private void PublishProjects()
    {
        PublishEvent(SessionMethods.ProjectChanged, ProjectInfos(), SessionJsonContext.Default.ProjectListResult);
    }

    /// <summary>等这个项目的 IDE 连上；最多等 <paramref name="timeout"/>。</summary>
    private static async Task WaitOnlineAsync(PublishedProject project, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!project.Connection.IsConnected)
        {
            if (DateTime.UtcNow > deadline) throw new RemoteException(RemoteProtocol.InternalError, $"IDE 窗口还没连上（pid={project.Instance.Pid}）。");
            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ 中转

    private async Task RelayLoopAsync(CancellationToken cancellationToken)
    {
        var relay = _relay!;
        string? accessKey = _settings.AccessKey;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!await EnsureCredentialsAsync(relay, accessKey, cancellationToken).ConfigureAwait(false))
                {
                    Log.Error("没有访问密钥，5 秒后重试。设 CBR_ACCESS_KEY 环境变量或写进配置文件。");
                    await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                using var client = new RelayClient(_identity, relay, _accessToken);
                var (socket, nonce) = await client.OpenHostAsync([SessionFeature], cancellationToken).ConfigureAwait(false);
                _hostSocket = socket;
                Log.Info($"已在中转登记：{relay}，中转看到的设备号 {DeviceId}");

                await ServeHostSocketAsync(socket, nonce, cancellationToken).ConfigureAwait(false);
                Log.Info("中转连接断开，5 秒后重连");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e) when (e is RelayException or HttpRequestException or WebSocketException or IOException or TaskCanceledException or ObjectDisposedException or UriFormatException)
            {
                Log.Error($"中转连接失败：{e.Message}");
            }
            finally
            {
                try { _hostSocket?.Abort(); } catch (ObjectDisposedException) { }
                _hostSocket = null;
                lock (_gate) _devices.Clear();
            }

            try { await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    private string? _accessToken;

    /// <summary>先看有没有刷新令牌；都没有就要访问密钥。</summary>
    private async Task<bool> EnsureCredentialsAsync(Uri relay, string? accessKey, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(_settings.RefreshToken))
        {
            using var refresher = new RelayClient(_identity, relay);
            var refreshed = await refresher.RefreshAsync(_settings.RefreshToken, cancellationToken).ConfigureAwait(false);
            if (refreshed is not null)
            {
                _settings.RefreshToken = refreshed.RefreshToken;
                _settings.Save(_settingsPath);
                _accessToken = refreshed.AccessToken;
                return true;
            }
            Log.Info("刷新令牌失效，要重新登录中转");
            _settings.RefreshToken = null;
            _settings.Save(_settingsPath);
        }

        if (string.IsNullOrWhiteSpace(accessKey))
        {
            Console.Write("中转访问密钥：");
            accessKey = Console.ReadLine()?.Trim();
            if (string.IsNullOrWhiteSpace(accessKey)) return false;
            _settings.AccessKey = accessKey;
        }

        using var login = new RelayClient(_identity, relay);
        var credentials = await login.LoginWithAccessKeyAsync(accessKey!, _description.Name, "desktop", cancellationToken).ConfigureAwait(false);
        _settings.RefreshToken = credentials.RefreshToken;
        _settings.Save(_settingsPath);
        _accessToken = credentials.AccessToken;
        Log.Info($"已登录中转，设备 {credentials.DeviceId}");
        return true;
    }

    /// <summary>
    /// 在登记连接上收消息：文本是控制消息，二进制是某条隧道里设备发来的帧。
    /// </summary>
    /// <remarks>
    /// 一条登记连接上可以同时挂着几台设备的隧道：中转在每条帧末尾追加一个隧道号（见 <see cref="FrameHeader.TunnelTagLength"/>），
    /// 这里按号把帧分给各自的读循环。几台设备同时看同一个会话，谁也不抢谁的帧。
    /// </remarks>
    private async Task ServeHostSocketAsync(ClientWebSocket socket, string nonce, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var message = await ReceiveAsync(socket, cancellationToken).ConfigureAwait(false);
            if (message is null) break;

            var (bytes, type) = message.Value;

            if (type == WebSocketMessageType.Text)
            {
                JsonObject? control;
                try { control = JsonNode.Parse(bytes) as JsonObject; }
                catch (System.Text.Json.JsonException) { continue; }
                if (control is null) continue;

                switch (Text(control["type"]))
                {
                    case "connect":
                        var tunnel = Text(control["tunnel"]);
                        var hostNonce = Text(control["hostNonce"]);
                        var from = Text(control["from"]) ?? "设备";
                        if (string.IsNullOrEmpty(tunnel)) continue;
                        if (!string.Equals(hostNonce, nonce, StringComparison.Ordinal))
                        {
                            Log.Error($"忽略了一条随机数不对的 connect（{Short(tunnel)}）");
                            continue;
                        }
                        Log.Info($"{from} 要连上来（隧道 {Short(tunnel)}）");
                        var channel = control["channel"] is JsonValue channelValue && channelValue.TryGetValue<uint>(out var number) ? number : 0u;
                        var device = new TunnelDevice(this, tunnel, from, channel);
                        lock (_gate)
                        {
                            // 同一台设备重连时隧道号不会撞；撞上了就让旧的让位，别悄悄投错。
                            if (_devices.Remove(tunnel, out var replaced)) replaced.Stop();
                            _devices[tunnel] = device;
                        }
                        _ = device.ServeAsync(cancellationToken);
                        break;

                    case "features":
                        Log.Info("中转更新了功能表");
                        break;

                    default:
                        // 其他控制消息（比如中转出来的心跳回应）不是隧道的：这里只登记，不收发。
                        break;
                }
            }
            else
            {
                // 号只给中转路由用：切掉再交给隧道，读循环看到的仍是设备发出的原样记录。
                if (FrameHeader.TryReadTunnelTag(bytes, out var channel, out var payload) && FindDevice(channel) is { } target)
                {
                    target.Deliver(payload);
                }
            }
        }

        List<TunnelDevice> devices;
        lock (_gate) devices = [.. _devices.Values];
        foreach (var device in devices) device.Stop();
    }

    /// <summary>按隧道号找隧道。</summary>
    private TunnelDevice? FindDevice(uint channel)
    {
        lock (_gate) return _devices.GetValueOrDefault(TunnelDevice.KeyOf(channel));
    }

    /// <summary>同进程测试用：直接在宿主这里登记/摘掉一条隧道（不经过中转的 <c>connect</c>）。</summary>
    internal void Track(TunnelDevice device)
    {
        lock (_gate) _devices[device.Tunnel] = device;
    }

    internal void Forget(TunnelDevice device)
    {
        lock (_gate)
        {
            if (_devices.TryGetValue(device.Tunnel, out var current) && ReferenceEquals(current, device)) _devices.Remove(device.Tunnel);
        }
    }

    /// <summary>
    /// 隧道的二进制帧写回中转登记连接。中转按顺序原样送给设备。
    /// 写入期间不阻塞发起的线程（可能是某条隧道的读循环）：连接已经被别的隧道占着时就排队等。
    /// </summary>
    internal ValueTask SendToRelayAsync(byte[] frame, CancellationToken cancellationToken) =>
        // 已经有同一任务里的等待者排在那里时，异步唤醒会把调用线程带出来，几条隧道互相等也死不了。
        EnqueueSendAsync(frame, cancellationToken);

    private async ValueTask EnqueueSendAsync(byte[] frame, CancellationToken cancellationToken)
    {
        var socket = _hostSocket ?? throw new IOException("还没有登记到中转。");
        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(SendTimeout);
            await socket.SendAsync(frame, WebSocketMessageType.Binary, true, limit.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            throw new IOException("中转连接已断开。", e);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    /// <summary>把一条事件发给每条隧道（可再按项目/会话过滤；只看这个会话的隧道才收）。</summary>
    private void PublishEvent<T>(string method, T payload, JsonTypeInfo<T> type, string? projectId = null, string? conversationId = null) where T : class
    {
        List<TunnelDevice> devices;
        lock (_gate) devices = [.. _devices.Values];
        foreach (var device in devices) device.Notify(method, payload, type, projectId, conversationId);
    }

    // ------------------------------------------------------------------ 订阅登记

    /// <summary>
    /// 订阅登记：会话 → 正在看它的设备。一台设备掉线只摘掉它自己，别的设备照收。
    /// </summary>
    private readonly Dictionary<(string ProjectId, string ConversationId), List<TunnelDevice>> _watchers = [];
    private readonly object _watchGate = new();

    /// <summary>
    /// 按“看的人多”挑要真正订阅的是哪几个：登记的都收增量，IDE 那条连接最多只订
    /// <see cref="IdeConnection.MaxSubscriptions"/> 个。人数相同时先来的先订，剩下的排队。
    /// </summary>
    private void TrimToLimit(string projectId)
    {
        List<TunnelDevice> paused = [];
        lock (_watchGate)
        {
            var ranked = _watchers
                .Where(pair => pair.Key.ProjectId == projectId && Active(pair.Value) > 0)
                .OrderByDescending(pair => Active(pair.Value))
                .ToList();
            var chosen = ranked.Take(IdeConnection.MaxSubscriptions).Select(pair => pair.Key).ToHashSet();

            if (FindProject(projectId) is { } project) project.Connection.Want([.. chosen.Select(key => key.ConversationId)]);

            // 还在登记、但这次没订上的：告诉它们一声，界面会重新 attach，免得停在旧内容上。
            paused.AddRange(ranked.Where(pair => !chosen.Contains(pair.Key)).SelectMany(pair => pair.Value).Where(device => !device.Finished));
        }
        foreach (var device in paused.Distinct()) device.Paused(projectId);
    }

    /// <summary>这台设备要开始看这个会话（<c>conversation/attach</c> 之后）。</summary>
    internal void Watch(TunnelDevice device, string projectId, string conversationId)
    {
        lock (_watchGate)
        {
            if (!_watchers.TryGetValue((projectId, conversationId), out var devices)) _watchers[(projectId, conversationId)] = devices = [];
            devices.RemoveAll(item => ReferenceEquals(item, device));
            devices.Add(device);
        }
        TrimToLimit(projectId);
    }

    /// <summary>这台设备不再看这个会话。</summary>
    internal void Unwatch(TunnelDevice device, string projectId, string conversationId)
    {
        lock (_watchGate)
        {
            if (!_watchers.TryGetValue((projectId, conversationId), out var devices)) return;
            devices.RemoveAll(item => ReferenceEquals(item, device));
            if (Active(devices) == 0) _watchers.Remove((projectId, conversationId));
        }
        TrimToLimit(projectId);
    }

    /// <summary>一台设备掉线：只摘掉它自己的那一份，别人不受影响；腾出来的名额补给别人。</summary>
    internal void ForgetWatchers(TunnelDevice device)
    {
        List<string> touched;
        lock (_watchGate)
        {
            touched = [.. _watchers
                .Where(pair => pair.Value.RemoveAll(item => ReferenceEquals(item, device) || item.Finished) > 0)
                .Select(pair => pair.Key.ProjectId)
                .Distinct(StringComparer.Ordinal)];
            foreach (var key in _watchers.Where(pair => Active(pair.Value) == 0).Select(pair => pair.Key).ToList()) _watchers.Remove(key);
        }
        foreach (var projectId in touched) TrimToLimit(projectId);
    }

    /// <summary>还没走的设备数。</summary>
    private static int Active(List<TunnelDevice> devices) => devices.Count(item => !item.Finished);

    /// <summary>这台设备是不是在看这个会话（推事件前的过滤）。</summary>
    internal bool IsWatching(TunnelDevice device, string projectId, string conversationId)
    {
        lock (_watchGate)
        {
            return _watchers.TryGetValue((projectId, conversationId), out var devices) && devices.Contains(device);
        }
    }

    private static async Task<(byte[] Bytes, WebSocketMessageType Type)?> ReceiveAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[32 * 1024];
        var length = 0;
        while (true)
        {
            ValueWebSocketReceiveResult result;
            try
            {
                result = await socket.ReceiveAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException)
            {
                return null;
            }
            if (result.MessageType == WebSocketMessageType.Close) return null;
            length += result.Count;
            if (result.EndOfMessage) return (buffer.AsSpan(0, length).ToArray(), result.MessageType);
            if (length == buffer.Length) Array.Resize(ref buffer, buffer.Length * 2);
        }
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string Short(string id) => id.Length <= 8 ? id : id[..8];

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try { _hostSocket?.Abort(); } catch (ObjectDisposedException) { }
        List<PublishedProject> projects;
        lock (_gate) projects = [.. _projects];
        foreach (var project in projects) await project.Connection.DisposeAsync().ConfigureAwait(false);
        _identity.Dispose();
        _stop.Dispose();
    }

    /// <summary>发布出去的一个项目：一个 IDE 窗口的工作区。</summary>
    internal sealed class PublishedProject(string key, IdeInstance instance, string id, string hostName)
    {
        public string Key { get; } = key;
        public IdeInstance Instance { get; } = instance;
        public string Id { get; } = id;
        public string Name { get; } = instance.WorkspaceName;
        public bool Online { get; set; }
        public string? Status { get; set; } = "正在连接 IDE";
        public bool Removed { get; set; }
        public List<ConversationInfo> Conversations { get; set; } = [];
        public IdeConnection Connection { get; } = new(instance, hostName);
    }
}
