using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Cbr.Desktop.Models;
using Cbr.Desktop.Timeline;
using Cbr.Protocol;
using Cbr.Relay;
using Cbr.Security;

namespace Cbr.Desktop.Data;

/// <summary>
/// 一个项目的实时连接：连上宿主、拉项目与会话列表、订阅打开的会话、断线自动重连。
/// </summary>
/// <remarks>
/// 一台计算机上可以同时挂几条隧道（每次 attach 走一条），所以这台设备同时看几个会话没有问题；
/// 多台设备同时看同一台计算机，也是各走各的隧道，谁也不顶掉谁。
/// 所有事件都从后台读循环触发，界面必须自己切回 UI 线程（<see cref="WorkspaceStore"/> 已经帮忙切了）。
/// </remarks>
public sealed class HostSession : IAsyncDisposable
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(20);

    private readonly DesktopSettings _settings;
    private readonly Uri _relay;
    private readonly DeviceIdentity _identity;
    private readonly IHostLinkFactory _linkFactory;

    private readonly CancellationTokenSource _stopping = new();
    private readonly SemaphoreSlim _connecting = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _wanted = new(StringComparer.Ordinal);

    private RemoteConnection? _connection;
    private Task? _loop;
    private int _disposed;

    public HostSession(DesktopSettings settings, DeviceIdentity identity)
        : this(settings, identity, HostConnectionFactory.Default)
    {
    }

    /// <summary>测试用：换掉连宿主的通道。</summary>
    internal HostSession(DesktopSettings settings, DeviceIdentity identity, IHostLinkFactory linkFactory)
    {
        _settings = settings;
        _identity = identity;
        _linkFactory = linkFactory;
        _relay = new Uri(settings.Relay);
        HostConnection.AssertValidRelay(_relay);
    }

    /// <summary>项目列表变了（首次连上、宿主发布或收起了项目）。</summary>
    public event Action<IReadOnlyList<ProjectModel>>? ProjectsChanged;

    /// <summary>某个项目的会话列表变了。</summary>
    public event Action<ProjectModel, IReadOnlyList<ConversationInfo>>? ConversationsChanged;

    /// <summary>某个项目的会话列表要重新拉（连上、宿主重报了项目）：界面负责切回 UI 线程再调 <see cref="LoadConversationsAsync"/>。</summary>
    public event Action<ProjectModel>? ConversationsRequested;

    /// <summary>订阅的会话来了一批消息。</summary>
    public event Action<SessionModel, ConversationDelta>? Delta;

    /// <summary>订阅的会话状态变了（生成中、待确认等）。</summary>
    public event Action<SessionModel, JsonObject?>? StateChanged;

    /// <summary>连接状态：连上、断开、重试中，以及一句人能看懂的原因。</summary>
    public event Action<bool, string>? StatusChanged;

    public bool Connected { get; private set; }

    public string StatusText { get; private set; } = "还没连接";

    /// <summary>已经拿到的项目，按宿主给的 Id 索引；订阅时从这里补 projectId。</summary>
    public IReadOnlyDictionary<string, ProjectModel> Projects => _projects;

    private readonly ConcurrentDictionary<string, ProjectModel> _projects = new(StringComparer.Ordinal);

    /// <summary>最近一次收到的会话列表，按项目分：用来在递交项目时就把新项目该有的会话填上。</summary>
    private readonly ConcurrentDictionary<string, List<ConversationInfo>> _conversations = new(StringComparer.Ordinal);

    /// <summary>打开会话后要订阅；连上之前先记下来，连上后一起补；重连后重新 attach 拿新快照。</summary>
    public void Watch(SessionModel session) => _wanted.TryAdd(session.ConversationId, 0);

    public void Unwatch(string conversationId) => _wanted.TryRemove(conversationId, out _);

    /// <summary>启动连接循环；返回的任务不会结束，直到 <see cref="DisposeAsync"/>。</summary>
    public void Start() => _loop ??= Task.Run(() => LoopAsync());

    public Task ProjectListAsync(CancellationToken cancellationToken = default) =>
        _connection is { } connection
            ? connection.RequestAsync(SessionMethods.ProjectList, Nothing.Value, RemoteJsonContext.Default.Nothing,
                SessionJsonContext.Default.ProjectListResult, cancellationToken)
            : throw new InvalidOperationException("还没连上宿主。");

    public async Task<IReadOnlyList<ConversationInfo>> ListConversationsAsync(ProjectModel project, CancellationToken cancellationToken = default)
    {
        var result = await RequestAsync(SessionMethods.ConversationList, new ProjectRequest { ProjectId = project.Id },
            SessionJsonContext.Default.ProjectRequest, SessionJsonContext.Default.ConversationListResult, cancellationToken).ConfigureAwait(false);
        return result.Conversations;
    }

    /// <summary>订阅一个会话并拿到历史快照；之后增量走 <see cref="Delta"/>。</summary>
    public async Task<ConversationAttachResult> AttachAsync(ProjectModel project, string conversationId, CancellationToken cancellationToken = default)
    {
        var attach = await RequestAsync(SessionMethods.ConversationAttach,
            new ConversationRequest { ProjectId = project.Id, ConversationId = conversationId },
            SessionJsonContext.Default.ConversationRequest, SessionJsonContext.Default.ConversationAttachResult, cancellationToken).ConfigureAwait(false);
        _wanted[conversationId] = 0;
        return attach;
    }

    /// <summary>往回翻一页历史：<paramref name="before"/> 是上一页给的游标，这一页只含更早的消息，不改变订阅。</summary>
    public Task<ConversationAttachResult> HistoryAsync(ProjectModel project, string conversationId, string? before, int? limit = null, CancellationToken cancellationToken = default) =>
        RequestAsync(SessionMethods.ConversationHistory,
            new ConversationRequest { ProjectId = project.Id, ConversationId = conversationId, Before = before, Limit = limit },
            SessionJsonContext.Default.ConversationRequest, SessionJsonContext.Default.ConversationAttachResult, cancellationToken);

    public async Task SubmitAsync(ProjectModel project, string conversationId, string prompt, CancellationToken cancellationToken = default) =>
        await RequestAsync(SessionMethods.PromptSubmit,
            new PromptRequest { ProjectId = project.Id, ConversationId = conversationId, Prompt = prompt },
            SessionJsonContext.Default.PromptRequest, RemoteJsonContext.Default.Nothing, cancellationToken).ConfigureAwait(false);

    public Task CancelAsync(ProjectModel project, string conversationId, CancellationToken cancellationToken = default) =>
        RequestAsync(SessionMethods.PromptCancel,
            new ConversationRequest { ProjectId = project.Id, ConversationId = conversationId },
            SessionJsonContext.Default.ConversationRequest, RemoteJsonContext.Default.Nothing, cancellationToken);

    private Task<TResult> RequestAsync<TParams, TResult>(string method, TParams parameters,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TParams> parametersType,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResult> resultType, CancellationToken cancellationToken)
    {
        var connection = _connection ?? throw new InvalidOperationException("还没连上宿主。");
        return connection.RequestAsync(method, parameters, parametersType, resultType, cancellationToken);
    }

    // ------------------------------------------------------------------ 连接循环

    private async Task LoopAsync()
    {
        var attempt = 0;
        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                await _connecting.WaitAsync(_stopping.Token).ConfigureAwait(false);
                try
                {
                    if (_connection is null) await OpenAsync(attempt++ > 0).ConfigureAwait(false);
                }
                finally
                {
                    _connecting.Release();
                }

                await WaitUntilBrokenAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
                return;
            }
            catch (HostLinkException e) when (!e.Retryable && e.Failure == HostLinkFailure.Fatal)
            {
                SetStatus(false, e.Message);
                return;
            }
            catch (Exception e) when (e is HostLinkException or IOException or RelayException or RemoteException
                                          or HandshakeException or HttpRequestException or TaskCanceledException
                                          or System.Net.WebSockets.WebSocketException or InvalidOperationException)
            {
                SetStatus(false, e is HostLinkException ? e.Message : $"{Describe(e)}，稍后重试");
            }
            finally
            {
                if (_connection is { } old)
                {
                    _connection = null;
                    try { await old.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
                }
            }

            try { await Task.Delay(RetryDelay, _stopping.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task OpenAsync(bool retrying)
    {
        if (retrying) SetStatus(false, "正在重连…");

        var connection = await _linkFactory.ConnectAsync(_settings, _relay, _identity, _stopping.Token).ConfigureAwait(false);

        // 先挂事件再发请求：中途来的推送（project/changed 等）才不会落在空处。
        hook(connection);
        _connection = connection;
        _settings.Save(DesktopSettings.PathOf());
        SetStatus(true, "已连接");

        // 列表拉取失败（IDE 正忙、被占用）只影响这一次填充，不该把刚连上的通道拆掉。
        try
        {
            await ResyncAsync(connection).ConfigureAwait(false);
        }
        catch (RemoteException e)
        {
            SetStatus(true, $"已连接（列表没拉全：{e.Message}）");
        }

        void hook(RemoteConnection inner)
        {
            inner.On(SessionMethods.ProjectChanged, SessionJsonContext.Default.ProjectListResult, list => _ = PublishProjectsAsync(list));
            inner.On(SessionMethods.ConversationChanged, SessionJsonContext.Default.ProjectConversationsResult, result =>
            {
                _conversations[result.ProjectId] = result.Conversations;

                // 只递对象，不动它：会话并进模型的活归界面线程（见 MergeConversations）。
                if (_projects.TryGetValue(result.ProjectId, out var project)) ConversationsChanged?.Invoke(project, result.Conversations);
            });
            inner.On(SessionMethods.ConversationMessages, SessionJsonContext.Default.ConversationDelta, delta =>
            {
                if (FindSession(delta.ProjectId, delta.ConversationId) is { } session) Delta?.Invoke(session, delta);
            });
            inner.On(SessionMethods.ConversationState, SessionJsonContext.Default.ConversationStateChanged, state =>
            {
                if (FindSession(state.ProjectId, state.ConversationId) is { } session) StateChanged?.Invoke(session, state.State);
            });
        }
    }

    /// <summary>握手后把项目、会话列表与之前打开过的会话补齐。</summary>
    private async Task ResyncAsync(RemoteConnection connection)
    {
        var list = await connection.RequestAsync(SessionMethods.ProjectList, Nothing.Value,
            RemoteJsonContext.Default.Nothing, SessionJsonContext.Default.ProjectListResult, _stopping.Token).ConfigureAwait(false);
        await PublishProjectsAsync(list).ConfigureAwait(false);

        // 订阅状态在宿主那一侧跟着隧道走，重连后要重新 attach 一次。
        foreach (var project in _projects.Values)
        {
            // 项目列表会换新的 SessionModel（界面按 Id 并回去），这里要按 Id 找界面正在用的那个。
            var open = project.Sessions.Where(session => _wanted.ContainsKey(session.ConversationId)).ToList();
            if (open.Count == 0) continue;
            try { await ReattachAsync(connection, project, open).ConfigureAwait(false); }
            catch (RemoteException) { }
        }
    }

    /// <summary>重连后把之前打开的会话重新订阅一遍。</summary>
    private async Task ReattachAsync(RemoteConnection connection, ProjectModel project, List<SessionModel> sessions)
    {
        foreach (var session in sessions)
        {
            try
            {
                var attach = await connection.RequestAsync(SessionMethods.ConversationAttach,
                    new ConversationRequest { ProjectId = project.Id, ConversationId = session.ConversationId },
                    SessionJsonContext.Default.ConversationRequest, SessionJsonContext.Default.ConversationAttachResult,
                    _stopping.Token).ConfigureAwait(false);
                ApplySnapshot(session, attach);
            }
            catch (RemoteException)
            {
                session.IsRunning = false;
                session.NotifyChanged();
            }
        }
    }

    /// <summary>收到项目列表：建好/更新项目对象，把会话里已经认得的先并进来，再交给界面。</summary>
    /// <remarks>
    /// 这里跑在后台读循环里，不能碰界面线程正在用的 <see cref="SessionModel"/>。
    /// 界面线程接手的对象可能是新建的，也可能就是它自己在用的那个：
    /// 所以只给新建的对象填会话，交给了界面之后一律由界面线程改（见 <see cref="MergeConversations"/>）。
    /// </remarks>
    private Task PublishProjectsAsync(ProjectListResult list)
    {
        var incoming = list.Projects.Where(info => info.Online || _projects.ContainsKey(info.Id)).ToList();
        var keep = incoming.Select(info => info.Id).ToHashSet(StringComparer.Ordinal);

        foreach (var id in _projects.Keys.Where(id => !keep.Contains(id)).ToList()) _projects.TryRemove(id, out _);

        var ordered = new List<ProjectModel>();
        foreach (var info in incoming)
        {
            var created = false;
            var project = _projects.GetOrAdd(info.Id, id =>
            {
                created = true;
                return new ProjectModel
                {
                    Id = id,
                    Name = info.Name,
                    HostDeviceId = info.HostDeviceId,
                    HostName = info.HostName,
                };
            });

            // 新建的对象还没人看见，可以放心填；老对象正在界面线程上用，只交出去让界面去改。
            if (created)
            {
                project.Name = string.IsNullOrWhiteSpace(info.Name) ? "工作区" : info.Name;
                project.Folder = info.Folder;
                project.HostName = info.HostName;
                project.HostDeviceId = info.HostDeviceId;
                project.Pid = info.Pid;
                project.Status = info.Online ? "已连接" : info.Status ?? "离线";
                project.Connected = info.Online;

                // 会话列表可能比项目先到：先填上，页签一加进来就有会话，不用等下一轮再补。
                if (_conversations.TryGetValue(info.Id, out var known) && known.Count > 0) MergeConversations(project, known);
            }

            ordered.Add(project);
        }

        ProjectsChanged?.Invoke(ordered);

        // 会话列表从后台线程进来，而界面正在用的 SessionModel 归 UI 线程所有，所以交给界面去拉：
        // 由它切回 UI 线程再请求、再往模型里写。
        foreach (var project in ordered.Where(project => project.Connected)) ConversationsRequested?.Invoke(project);
        return Task.CompletedTask;
    }

    /// <summary>本项目里所有会话合并进项目；属于 UI 线程，别在后台读循环里直接调。</summary>
    public async Task<IReadOnlyList<ConversationInfo>> LoadConversationsAsync(ProjectModel project, CancellationToken cancellationToken = default)
    {
        var result = await RequestAsync(SessionMethods.ConversationList, new ProjectRequest { ProjectId = project.Id },
            SessionJsonContext.Default.ProjectRequest, SessionJsonContext.Default.ConversationListResult, cancellationToken).ConfigureAwait(false);
        MergeConversations(project, result.Conversations);
        return result.Conversations;
    }

    /// <summary>把宿主的会话列表并进项目：已有的保留对象（界面上开着），缺的补上。</summary>
    /// <remarks>
    /// 这里可能跑在后台读循环里（项目刚建好、赶在交给界面之前填会话），所以不许摘会话、
    /// 也不许动界面可能正在用的会话对象：摘与改交给界面线程的 <see cref="WorkspaceStore.OnConversations"/>。
    /// </remarks>
    private void MergeConversations(ProjectModel project, List<ConversationInfo> conversations)
    {
        foreach (var info in conversations)
        {
            if (project.Sessions.Any(item => item.ConversationId == info.ConversationId)) continue;

            var session = new SessionModel { ConversationId = info.ConversationId, Project = project };
            session.Title = string.IsNullOrWhiteSpace(info.Title) ? "新会话" : info.Title;
            if (DateTimeOffset.TryParse(info.UpdatedAt, out var updated)) session.UpdatedAt = updated;
            project.Sessions.Add(session);
        }

        ConversationsChanged?.Invoke(project, conversations);
    }

    private void ApplySnapshot(SessionModel session, ConversationAttachResult attach)
    {
        TimelineMapper.Reset(session);
        foreach (var message in attach.Snapshot.Messages)
        {
            if (message is JsonObject item) TimelineMapper.Upsert(session, item);
        }

        ApplyState(session, attach.Snapshot.State);
        session.NotifyChanged();
    }

    private static void ApplyState(SessionModel session, JsonObject? state)
    {
        if (state is null) return;
        var running = state["hasInflight"] is JsonValue inflight && inflight.TryGetValue<bool>(out var flag) && flag;
        if (!running && state["activityState"] is JsonValue activity && activity.TryGetValue<string>(out var text))
            running = text is "running" or "thinking" or "streaming";
        session.IsRunning = running;
    }

    private SessionModel? FindSession(string projectId, string conversationId) =>
        _projects.TryGetValue(projectId, out var project)
            ? project.Sessions.FirstOrDefault(item => item.ConversationId == conversationId)
            : null;

    /// <summary>等到连接断开；期间用心跳发现半死的隧道。</summary>
    private async Task WaitUntilBrokenAsync()
    {
        var connection = _connection ?? throw new InvalidOperationException("连接已经不在。");
        while (true)
        {
            var done = await Task.WhenAny(connection.Completion, Task.Delay(HeartbeatInterval, _stopping.Token)).ConfigureAwait(false);
            if (done == connection.Completion)
            {
                var reason = connection.Completion.IsFaulted ? connection.Completion.Exception?.InnerException?.Message : null;
                throw new IOException(string.IsNullOrEmpty(reason) ? "连接被宿主关掉了" : $"连接断了：{reason}");
            }

            try { await connection.PingAsync(_stopping.Token).ConfigureAwait(false); }
            catch (TimeoutException) { throw new IOException("宿主没有回应心跳"); }
        }
    }

    private void SetStatus(bool connected, string text)
    {
        if (Connected == connected && StatusText == text) return;
        Connected = connected;
        StatusText = text;
        if (Environment.GetEnvironmentVariable("CBR_TRACE_STATUS") is { Length: > 0 })
            Console.Error.WriteLine($"[host {DateTime.Now:HH:mm:ss.fff}] connected={connected} {text}");
        StatusChanged?.Invoke(connected, text);
    }

    private static string Describe(Exception e) => e switch
    {
        TaskCanceledException => "连中转超时",
        HttpRequestException => $"连不上中转：{e.Message}",
        _ => e.Message,
    };

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stopping.Cancel();
        var connection = _connection;
        _connection = null;
        if (connection is not null) try { await connection.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        if (_loop is not null) try { await _loop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch (Exception) { }
        _connecting.Dispose();
        _stopping.Dispose();
    }
}
