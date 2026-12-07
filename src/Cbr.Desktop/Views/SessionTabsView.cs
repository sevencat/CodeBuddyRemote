using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Cbr.Desktop.Models;
using TKCode.Arc;

namespace Cbr.Desktop.Views;

/// <summary>
/// 项目页里的会话页签：用 Arc 的 Dock 标签条，每个会话一个 <see cref="DockPane"/>。
/// </summary>
/// <remarks>
/// 内层用 Dock 而不是原生 TabControl：标签条外观与 CodeBuddy 这类 IDE 一致，会话可拖曳重排，关闭后还能重开。
/// 浮动已禁用：会话离开主窗口没有意义。
/// </remarks>
public sealed class SessionTabsView : UserControl
{
    private readonly DockLayout _layout = new()
    {
        FloatingMode = DockFloatingMode.Disabled,
        Workspace = new DockWorkspace { Root = new DockDocumentArea() },
    };

    private readonly Dictionary<string, DockPane> _panes = new(StringComparer.Ordinal);

    private ProjectModel? _project;

    public SessionTabsView()
    {
        _layout.EmptyDocumentContent = new TextBlock
        {
            Text = "这个项目还没有会话。",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.5,
            FontSize = 13,
        };

        _layout.PaneClosed += OnPaneClosed;
        _layout.ActivePaneChanged += OnActivePaneChanged;
        Content = _layout;
    }

    /// <summary>当前选中的会话（外层页签切回来时用来恢复）。</summary>
    public SessionModel? Active { get; private set; }

    /// <summary>打开了一个会话：外层据此订阅它。</summary>
    public event EventHandler<SessionModel>? SessionOpened;

    /// <summary>页签切到了另一个会话：外层据此订阅它（没订阅过的会话收不到增量，页签会一直是空的）。</summary>
    public event EventHandler<SessionModel>? SessionActivated;

    /// <summary>用户要往某个会话发一句话：返回 null 表示发出去，否则是给人看的失败原因（输入框据此决定留不留原文）。</summary>
    public Func<SessionModel, string, Task<string?>>? SendRequested { get; set; }

    /// <summary>用户要停下某个会话正在生成的回答。</summary>
    public Func<SessionModel, Task<string?>>? CancelRequested { get; set; }

    /// <summary>某个会话的窗口滚到顶：要一页更早的消息。</summary>
    public Func<SessionModel, Task<string?>>? OlderRequested { get; set; }

    public void Show(ProjectModel project)
    {
        if (ReferenceEquals(_project, project)) return;

        _project = project;

        foreach (var pane in _panes.Values.ToList()) _layout.Close(pane);
        _panes.Clear();
        Active = null;

        foreach (var session in project.Sessions) Add(session);
    }

    /// <summary>把会话加成页签，但不切过去（会话列表刷新后补齐用）。</summary>
    public void Add(SessionModel session)
    {
        if (_panes.ContainsKey(session.ConversationId)) return;

        var view = new SessionPaneView();

        // 转发而不是取当时的委托：外层可能在页签建好之后才接上发送。
        view.SendRequested = (session, prompt) =>
            SendRequested is { } send ? send(session, prompt) : Task.FromResult<string?>("界面没接上发送。");
        view.CancelRequested = session =>
            CancelRequested is { } cancel ? cancel(session) : Task.FromResult<string?>("界面没接上停止。");
        view.OlderRequested = session =>
            OlderRequested is { } older ? older(session) : Task.FromResult<string?>(null);
        view.Show(session);

        var pane = new DockPane(session.ConversationId, session.Title, view) { CanFloat = false };
        _panes[session.ConversationId] = pane;

        session.Changed += (_, _) =>
        {
            pane.Title = session.Title;
            if (ReferenceEquals(_layout.ActivePane, pane) && !ReferenceEquals(Active, session))
            {
                Active = session;
                SessionActivated?.Invoke(this, session);
            }
        };

        _layout.Open(pane);

        // 空布局里开第一页时 Dock 自己不会把它选上：主动激活，用户与探针看到的都是这一页。
        if (_layout.ActivePane is null) _layout.Activate(pane);

        if (Active is null)
        {
            Active = session;
            SessionActivated?.Invoke(this, session);
        }
    }

    /// <summary>已开着的会话切过去（没有就现场加一个）；外层据此订阅它。</summary>
    public void Open(SessionModel session)
    {
        Add(session);
        _layout.Activate(_panes[session.ConversationId]);
        Active = session;
        SessionOpened?.Invoke(this, session);
    }

    /// <summary>当前开着的页签数（外层用它判断要不要补页签）。</summary>
    public int TabCount => _panes.Count;

    /// <summary>一个页签都没选中时，选中第一个（新补进来的会话不能停在空白页上）。</summary>
    public void ActivateFirst()
    {
        if (_layout.ActivePane is not null || _panes.Count == 0) return;

        _layout.Activate(_panes.Values.First());
    }

    private void OnActivePaneChanged(object? sender, DockPaneEventArgs e)
    {
        // 点页签切过去时也要通知：模型没变就不会有 Changed，增量却得从这一下起订阅。
        var session = _project?.Sessions.FirstOrDefault(item => item.ConversationId == e.Pane?.Id);
        if (session is null || ReferenceEquals(Active, session)) return;
        Active = session;
        SessionActivated?.Invoke(this, session);
    }

    private void OnPaneClosed(object? sender, DockPaneEventArgs e)
    {
        // 关闭只是把页签收起来：会话还在项目里，重新 Open 就能回来。
        var pane = e.Pane;
        if (pane is null) return;

        if (ReferenceEquals(_panes.GetValueOrDefault(pane.Id), pane) && ReferenceEquals(Active?.ConversationId, pane.Id))
        {
            _panes.Remove(pane.Id);
            Active = null;
        }
    }
}
