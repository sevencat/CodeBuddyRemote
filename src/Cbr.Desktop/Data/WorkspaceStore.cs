using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Cbr.Desktop.Models;
using Cbr.Desktop.Timeline;
using Cbr.Protocol;

namespace Cbr.Desktop.Data;

/// <summary>界面上有多少个项目、每个项目里有多少会话；数据来自宿主，连不上时退回样例。</summary>
/// <remarks>
/// 连接层（<see cref="HostSession"/>）在后台线程上推事件，这里统一切回 UI 线程再改集合与模型，
/// 界面不用再关心线程。
/// </remarks>
public sealed class WorkspaceStore : IAsyncDisposable
{
    private readonly DesktopSettings _settings;

    private HostSession? _session;

    /// <summary>正在 attach 的会话：这期间推来的增量先攒着（见 <see cref="AttachAsync"/>）。</summary>
    private readonly Dictionary<string, List<ConversationDelta>> _attaching = new(StringComparer.Ordinal);

    /// <summary>每个会话往回翻的游标：还有多早的历史、下一段从哪条消息往前要。</summary>
    private readonly Dictionary<string, (bool HasMore, string? Before)> _history = new(StringComparer.Ordinal);

    /// <summary>正在要更早一页的会话：翻页期间只发一次请求，免得滚动时连要十页。</summary>
    private readonly HashSet<string> _loadingOlder = new(StringComparer.Ordinal);

    /// <summary>运行期改设置的入口（探针里把「接收端」换成「主窗口」这台设备名，验证多窗口共用同一身份）。</summary>
    internal DesktopSettings Settings => _settings;

    private DeviceIdentityHandle? _identity;
    private bool _sampleFilled;

    public WorkspaceStore(DesktopSettings settings) => _settings = settings;

    /// <summary>测试用：换掉连宿主的通道（传假宿主就整条链路都在进程内）。</summary>
    internal WorkspaceStore(DesktopSettings settings, IHostLinkFactory linkFactory)
    {
        _settings = settings;
        _linkFactory = linkFactory;
    }

    private readonly IHostLinkFactory? _linkFactory;

    public ObservableCollection<ProjectModel> Projects { get; } = [];

    /// <summary>连接状态一句话，显示在标题条上。</summary>
    public string StatusText { get; private set; } = "还没连接";

    /// <summary>增加了项目（外层页签要跟着加一页）。</summary>
    public event EventHandler<ProjectModel>? ProjectAdded;

    public event EventHandler<ProjectModel>? ProjectRemoved;

    /// <summary>
    /// 项目的会话列表变了（界面据此给项目页补会话页签）。
    /// </summary>
    /// <remarks>
    /// 页签头（名字、状态点）不靠它：<see cref="ProjectModel"/> 自己属性一变就发 <c>Changed</c>，
    /// 页签订阅着那个，事件漏接也不会停在旧样子上。
    /// </remarks>
    public event EventHandler<ProjectModel>? ProjectUpdated;

    /// <summary>连接状态变了。</summary>
    public event EventHandler<string>? StatusChanged;

    /// <summary>连上宿主：生成身份、登录中转、开始拉项目。失败时会退回样例数据。</summary>
    public async Task ConnectAsync()
    {
        var identity = _settings.OpenIdentity();
        _identity = new DeviceIdentityHandle(identity);
        _settings.Save(DesktopSettings.PathOf());

        var session = _linkFactory is null ? new HostSession(_settings, identity) : new HostSession(_settings, identity, _linkFactory);

        // 会话列表比项目列表先到也没关系：先记着，等对应的项目真加进来时补上一次。
        var early = new Dictionary<string, IReadOnlyList<ConversationInfo>>(StringComparer.Ordinal);
        session.ProjectsChanged += list => Dispatcher.UIThread.Post(() => OnProjects(list, early));
        session.ConversationsRequested += project => Dispatcher.UIThread.Post(() => _ = LoadConversationsAsync(project));
        session.ConversationsChanged += (project, conversations) => Dispatcher.UIThread.Post(() =>
        {
            // 项目还没到：先记下，等它加进来时一并并进去（不然这一轮会话就丢了，页签要空着等下一次）。
            if (!Projects.Any(item => item.Id == project.Id))
            {
                early[project.Id] = conversations;
                return;
            }

            // HostSession 已经把会话并进模型了，这里只负责让页签跟上：OnConversations 收尾时有 RefreshProject。
            OnConversations(project, conversations);
        });
        session.Delta += (model, delta) => Dispatcher.UIThread.Post(() =>
        {
            if (_attaching.TryGetValue(model.ConversationId, out var queue))
            {
                queue.Add(delta);
                return;
            }

            ApplyDelta(model, delta);
            RefreshProject(model.Project);
        });
        session.StateChanged += (model, state) => Dispatcher.UIThread.Post(() =>
        {
            ApplyState(model, state);
            RefreshProject(model.Project);
        });
        session.StatusChanged += (connected, text) =>
        {
            if (Environment.GetEnvironmentVariable("CBR_TRACE_STATUS") is { Length: > 0 })
                Console.Error.WriteLine($"[status {DateTime.Now:HH:mm:ss.fff}] connected={connected} {text}");
            Dispatcher.UIThread.Post(() => SetStatus(text));
        };

        _session = session;
        session.Start();

        // 等第一次结果：连上了就不填样例；第一次就报死（没密钥、配置错）时才填，免得窗口空着。
        await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        Dispatcher.UIThread.Post(() =>
        {
            if (!_sampleFilled && Projects.Count == 0 && !session.Connected) FillSample(session.StatusText);
        });
    }

    /// <summary>打开一个会话：订阅它，并把快照灌进时间线。</summary>
    public async Task AttachAsync(SessionModel session)
    {
        if (_session is not { Connected: true } host) return;

        // attach 是往返一趟，期间推来的增量先按会话攒着，快照落地时再叠到后面，否则会被 Reset 冲掉。
        var queue = new List<ConversationDelta>();
        _attaching[session.ConversationId] = queue;
        try
        {
            var attach = await host.AttachAsync(session.Project, session.ConversationId).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                ApplyAttach(session, attach);

                // 快照落地后补上 attach 期间推来的增量（它们比快照新）。
                _attaching.Remove(session.ConversationId);
                foreach (var pending in queue) ApplyDelta(session, pending);
                RefreshProject(session.Project);
            });
        }
        catch (Exception e) when (e is RemoteException or IOException or InvalidOperationException or HostLinkException)
        {
            Dispatcher.UIThread.Post(() =>
            {
                _attaching.Remove(session.ConversationId);
                foreach (var pending in queue) ApplyDelta(session, pending);
                SetStatus($"会话没打开：{e.Message}");
            });
        }
    }

    /// <summary>这个会话还能不能往回翻（窗口滚到顶时据此决定要不要真去要）。</summary>
    public bool CanLoadOlder(SessionModel session) =>
        _session is { Connected: true }
        && _history.TryGetValue(session.ConversationId, out var page)
        && page.HasMore
        && page.Before is not null;

    /// <summary>
    /// 往回翻一页历史：把更早的一页插到时间线最前面。成功返回 null，否则是给人看的原因。
    /// </summary>
    /// <remarks>
    /// 只碰时间线，不动标题和状态——那些是当前这一刻的，翻历史不该把它们改回旧的。
    /// 已经在翻就不重复发：窗口滚到顶会连着触发好几次。
    /// </remarks>
    public async Task<string?> LoadOlderAsync(SessionModel session)
    {
        if (_session is not { Connected: true } host) return null;
        if (!_history.TryGetValue(session.ConversationId, out var page) || !page.HasMore || page.Before is not { } before) return null;
        if (!_loadingOlder.Add(session.ConversationId)) return null;

        try
        {
            var result = await host.HistoryAsync(session.Project, session.ConversationId, before).ConfigureAwait(false);
            var messages = result.Snapshot.Messages.OfType<JsonObject>().ToList();
            Dispatcher.UIThread.Post(() =>
            {
                var older = new List<TimelineItem>();
                using (session.Defer())
                {
                    foreach (var message in messages)
                    {
                        if (TimelineMapper.Upsert(session, message) is { } item) older.Add(item);
                    }
                }

                MoveToFront(session, older);
                Remember(session, result.Snapshot);
                session.NotifyChanged();
                RefreshProject(session.Project);
            });
            return null;
        }
        catch (Exception e) when (e is RemoteException or IOException or InvalidOperationException or HostLinkException)
        {
            // 宿主说没订阅了（重连过）就别再要了，等下一次 attach 重新给游标。
            if (e is RemoteException) _history.Remove(session.ConversationId);
            return $"更早的消息没拉下来：{e.Message}";
        }
        finally
        {
            _loadingOlder.Remove(session.ConversationId);
        }
    }

    /// <summary>新落地的消息按宿主给的顺序挪到最前面：增量可能已经把它们中的几条加在了尾部。</summary>
    private static void MoveToFront(SessionModel session, List<TimelineItem> items)
    {
        if (items.Count == 0) return;
        var rank = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < items.Count; index++) rank.TryAdd(items[index].Id, index);

        var head = session.Items.Where(item => rank.ContainsKey(item.Id))
            .OrderBy(item => rank[item.Id])
            .ToList();
        var tail = session.Items.Where(item => !rank.ContainsKey(item.Id)).ToList();
        session.Items.Clear();
        session.Items.AddRange(head);
        session.Items.AddRange(tail);
    }

    private void Remember(SessionModel session, ConversationSnapshot snapshot) =>
        _history[session.ConversationId] = (snapshot.HasMore, snapshot.Before);

    /// <summary>快照落到时间线上：整体重放，标题、状态跟着宿主。</summary>
    private void ApplyAttach(SessionModel session, ConversationAttachResult attach)
    {
        // 快照几十条，先压住逐条通知，整体落地后发一次，界面只重画一遍。
        using (session.Defer())
        {
            TimelineMapper.Reset(session);
            foreach (var message in attach.Snapshot.Messages)
            {
                if (message is JsonObject item) TimelineMapper.Upsert(session, item);
            }

            if (!string.IsNullOrWhiteSpace(attach.Snapshot.Title)) session.Title = attach.Snapshot.Title!;
            ApplyState(session, attach.Snapshot.State);
        }

        // 快照只带最新一页：记下还有没有更早的、下一段从哪条往前要。
        Remember(session, attach.Snapshot);
        session.NotifyChanged();
    }

    public void Detach(SessionModel session) => _session?.Unwatch(session.ConversationId);

    /// <summary>
    /// 把一句话发给会话。成功就返回 null；失败把原因交回界面（输入框留着原文，用户不必重打）。
    /// </summary>
    /// <remarks>
    /// 生成中标记不在这里猜：宿主随后会推 <c>conversation/state</c>，停止按钮跟着它走。
    /// </remarks>
    public async Task<string?> SubmitAsync(SessionModel session, string prompt)
    {
        if (_session is not { Connected: true } host) return "还没连上宿主。";
        try
        {
            await host.SubmitAsync(session.Project, session.ConversationId, prompt).ConfigureAwait(false);
            return null;
        }
        // 界面等的就是一句人话：哪种异常都不要漏，漏了界面就一直卡在「发送中」。
        catch (Exception e)
        {
            return e.Message;
        }
    }

    /// <summary>让宿主停止这个会话正在生成的回答。成功就返回 null。</summary>
    public async Task<string?> CancelAsync(SessionModel session)
    {
        if (_session is not { Connected: true } host) return "还没连上宿主。";
        try
        {
            await host.CancelAsync(session.Project, session.ConversationId).ConfigureAwait(false);
            return null;
        }
        catch (Exception e)
        {
            return e.Message;
        }
    }

    /// <param name="early">比项目列表先到的会话列表；项目一加进来就把攒着的补上。</param>
    private void OnProjects(IReadOnlyList<ProjectModel> list, Dictionary<string, IReadOnlyList<ConversationInfo>> early)
    {
        // 真数据来了：样例数据整体让位。
        if (list.Count > 0 && _sampleFilled)
        {
            _sampleFilled = false;
            foreach (var sample in Projects.ToList())
            {
                Projects.Remove(sample);
                ProjectRemoved?.Invoke(this, sample);
            }
        }

        var keep = list.ToHashSet();
        foreach (var gone in Projects.Where(project => !keep.Contains(project)).ToList())
        {
            Projects.Remove(gone);
            ProjectRemoved?.Invoke(this, gone);
        }

        for (var index = 0; index < list.Count; index++)
        {
            var project = list[index];
            var existing = Projects.FirstOrDefault(item => item.Id == project.Id);
            if (existing is null)
            {
                // 宿主递交时已经把会话并进对象了：页签一加进来就有会话列表，
                // 不用等下一轮会话列表把页签补上（补页签那一步重新激活，不做 attach）。
                Projects.Insert(Math.Min(index, Projects.Count), project);

                // 这一轮会话列表本来比项目先到：当初没处放，现在补上，页签才不会是空的。
                //（OnConversations 收尾会 RefreshProject，页签该补的会话都会补上。）
                if (!early.Remove(project.Id, out var arrived)) ProjectAdded?.Invoke(this, project);
                else OnConversations(project, arrived);
            }
            else
            {
                // 同一个项目：把新状态抄进界面正在用的对象上，页签与它指向的会话都还留着。
                existing.Name = project.Name;
                existing.Folder = project.Folder;
                existing.HostName = project.HostName;
                existing.Pid = project.Pid;
                existing.Status = project.Status;
                existing.Connected = project.Connected;

                // 属性是变了才通知的；全都没变就没人刷新，页签也不用重画。
                ProjectUpdated?.Invoke(this, existing);
            }
        }
    }

    private async Task LoadConversationsAsync(ProjectModel project)
    {
        if (_session is not { Connected: true } host) return;
        try { await host.LoadConversationsAsync(project).ConfigureAwait(true); }
        catch (Exception e) when (e is RemoteException or IOException or InvalidOperationException) { }
    }

    private void OnConversations(ProjectModel project, IReadOnlyList<ConversationInfo> conversations)
    {
        var current = Projects.FirstOrDefault(item => item.Id == project.Id);
        if (current is null) return;

        // 宿主说没了就摘掉（界面线程上改，别的地方不许动这个列表）。
        var keep = conversations.Select(item => item.ConversationId).ToHashSet(StringComparer.Ordinal);
        current.Sessions.RemoveAll(session => !keep.Contains(session.ConversationId));

        // 会话本身已经由 HostSession 并进模型（同一个对象、同一个会话对象），这里不能再拿宿主的列表重来一遍：
        // 那样会把已开着的会话对象换掉，时间线跟着丢。只按对象的说法比一比，有人真的变了才刷新。
        // 标题与时间变了也要说话：会话页签的标题跟着变。
        foreach (var session in current.Sessions)
        {
            var info = conversations.FirstOrDefault(item => item.ConversationId == session.ConversationId);
            if (info is null) continue;

            var changed = false;
            var title = string.IsNullOrWhiteSpace(info.Title) ? "新会话" : info.Title;
            if (session.Title != title)
            {
                session.Title = title;
                changed = true;
            }

            if (DateTimeOffset.TryParse(info.UpdatedAt, out var updated) && session.UpdatedAt != updated)
            {
                session.UpdatedAt = updated;
                changed = true;
            }

            if (!changed) continue;
            using (session.Defer()) session.NotifyChanged();
        }

        RefreshProject(current);
    }

    /// <summary>一段增量落到会话上（真收发的 <c>conversation/messages</c> 也走这里）；探针直接调。</summary>
    internal static void ApplyDelta(SessionModel session, ConversationDelta delta)
    {
        using (session.Defer())
        {
            if (delta.Reset) TimelineMapper.Reset(session);

            foreach (var op in delta.Ops)
            {
                var type = op["type"] is JsonValue typeValue && typeValue.TryGetValue<string>(out var text) ? text : "upsert";
                if (type == "remove")
                {
                    var id = op["id"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(id)) TimelineMapper.Remove(session, id);
                    continue;
                }

                if (op["message"] is JsonObject message) TimelineMapper.Upsert(session, message);
            }

            if (delta.State is not null) ApplyState(session, delta.State);
        }

        session.NotifyChanged();
    }

    private static void ApplyState(SessionModel session, JsonObject? state)
    {
        if (state is null) return;
        var running = state["hasInflight"] is JsonValue inflight && inflight.TryGetValue<bool>(out var flag) && flag;
        if (!running && state["activityState"] is JsonValue activity && activity.TryGetValue<string>(out var text))
            running = text is "running" or "thinking" or "streaming";

        // 停止按钮与页签状态点看这个字段：变了就得让页说话，不然按钮停在旧状态上。
        if (session.IsRunning == running) return;
        session.IsRunning = running;
        session.NotifyChanged();
    }

    private void RefreshProject(ProjectModel project)
    {
        if (!Projects.Contains(project)) return;
        ProjectUpdated?.Invoke(this, project);
    }

    private void SetStatus(string text)
    {
        if (StatusText == text) return;
        StatusText = text;
        StatusChanged?.Invoke(this, text);
    }

    private void FillSample(string reason)
    {
        _sampleFilled = true;
        SampleData.Fill(this, reason);
        SetStatus($"没有连上宿主：{reason}（界面里是样例数据）");
    }

    public async ValueTask DisposeAsync()
    {
        if (_session is not null) await _session.DisposeAsync().ConfigureAwait(false);
        _identity?.Dispose();
    }

    /// <summary>身份要一直活着：连接层每次重连都用同一把私钥签名。</summary>
    private sealed class DeviceIdentityHandle(Cbr.Security.DeviceIdentity identity) : IDisposable
    {
        public void Dispose() => identity.Dispose();
    }
}
