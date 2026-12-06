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

    private readonly HostSettings _settings;
    private readonly string _settingsPath;
    private readonly DeviceIdentity _identity;
    private readonly DeviceDescription _description;
    private readonly List<PublishedProject> _projects = [];
    private readonly List<TunnelDevice> _devices = [];
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();

    private ClientWebSocket? _hostSocket;
    private int _discoveryRunning;

    public HostHub(HostSettings settings, string settingsPath)
    {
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

        await RelayLoopAsync(linked.Token).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ 实例发现

    private async Task DiscoverLoopAsync(CancellationToken cancellationToken)
    {
        if (!_settings.AutoDiscover) return;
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
    private void OnIdeEvent(PublishedProject project, string method, JsonObject parameters)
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
        var relay = new Uri(_settings.Relay);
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
    /// 在登记连接上收消息：文本是控制消息，二进制是隧道里设备发来的帧。
    /// 帧本身没有编号，同一时刻只可能有一条隧道，所以直接交给它。
    /// </summary>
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
                        var device = new TunnelDevice(this, tunnel, from);
                        lock (_gate) _devices.Add(device);
                        _ = device.ServeAsync(cancellationToken);
                        break;

                    case "features":
                        Log.Info("中转更新了功能表");
                        break;
                }
            }
            else
            {
                TunnelDevice? device;
                lock (_gate) device = _devices.LastOrDefault(candidate => !candidate.Finished);
                device?.Post(bytes);
            }
        }

        List<TunnelDevice> devices;
        lock (_gate) devices = [.. _devices];
        foreach (var device in devices) device.Stop();
    }

    internal void Forget(TunnelDevice device)
    {
        lock (_gate) _devices.Remove(device);
    }

    /// <summary>隧道的二进制帧写回中转登记连接。中转按顺序原样送给设备。</summary>
    internal async Task SendToRelayAsync(byte[] frame, CancellationToken cancellationToken)
    {
        var socket = _hostSocket ?? throw new IOException("还没有登记到中转。");        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await socket.SendAsync(frame, WebSocketMessageType.Binary, true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
            throw new IOException("中转连接已断开。", e);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    /// <summary>把一条事件发给每条隧道（可再按项目/会话过滤）。</summary>
    private void PublishEvent<T>(string method, T payload, JsonTypeInfo<T> type, string? projectId = null, string? conversationId = null) where T : class
    {
        List<TunnelDevice> devices;
        lock (_gate) devices = [.. _devices];
        foreach (var device in devices) device.Notify(method, payload, type, projectId, conversationId);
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
