using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Cbr.Desktop.Data;
using Cbr.Desktop.Models;
namespace Cbr.Desktop.Views;

/// <summary>
/// 主窗口：外面一层是项目页签（主机 → 项目），里面一层是该项目的会话页签。
/// </summary>
/// <remarks>
/// 两层都在同一窗口里，是因为它们共享同一份状态：外层只有一页、且页内没有别的入口时，再单开一个窗口反而更难用。
/// 外层页签手写（标签条 + <see cref="ContentControl"/>）：项目页签数量少、不需要拖曳；内层用 Dock，才有 IDE 那样的标签条。
/// 不用原生 <see cref="TabControl"/> 是因为它只实例化模板、不在窗口视觉树里直接挂出页签内容，探针与布局都拿不到那一页。
/// </remarks>
public sealed class MainWindow : Window
{
    /// <summary>外层项目标签条：每个项目一个 <see cref="ToggleButton"/>，同一时刻只有一个选中。</summary>
    private readonly StackPanel _tabStrip = new() { Orientation = Orientation.Horizontal, Spacing = 2 };

    /// <summary>当前项目那一页（随 <see cref="SessionTabsView"/> 进出窗口）。</summary>
    /// <remarks>Pages 里的控件默认按内容放置，这里必须拉伸：否则 Dock 按内容折行，整页会比窗口宽十几像素、露到窗口外面。</remarks>
    private readonly ContentControl _content = new()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Stretch,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch,
    };

    private readonly TextBlock _hint = new()
    {
        Text = "还没有连接任何主机。等转发客户端接上后，这里的项目会由远端发布过来。",
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        MaxWidth = 420,
        Opacity = 0.6,
        FontSize = 13,
    };

    private readonly Dictionary<ProjectModel, SessionTabsView> _views = [];

    /// <summary>项目对应的标签条按钮（刷新标题、收项目时用）。</summary>
    private readonly Dictionary<ProjectModel, ToggleButton> _tabs = [];

    /// <summary>挂在项目上的 Changed 处理器：收项目时要摘掉，免得旧模型还把事件发给这里。</summary>
    private readonly Dictionary<ProjectModel, EventHandler> _projectChanged = [];

    private ProjectModel? _active;

    /// <summary>窗口背后的数据（探针排障用：界面没画出来时，先分清是数据没到还是没画）。</summary>
    internal WorkspaceStore Store => _store;

    private readonly WorkspaceStore _store;

    private readonly TextBlock _status = new()
    {
        Text = "正在连接…",
        FontSize = 11.5,
        Opacity = 0.55,
        VerticalAlignment = VerticalAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Right,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    public MainWindow() : this(new DesktopSettings())
    {
    }

    public MainWindow(DesktopSettings settings) : this(new WorkspaceStore(settings))
    {
    }

    /// <summary>测试用：窗口挂在给定的 store 上，不连真宿主（store 里早已注入假连接）。</summary>
    internal MainWindow(WorkspaceStore store)
    {
        _store = store;

        Title = "Cbr 接收端";
        Width = 1280;
        Height = 860;
        MinWidth = 900;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Brush("#FFFFFF");
        FontSize = 13;

        var header = BuildHeader();

        var head = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            Margin = new Avalonia.Thickness(8, 6, 8, 0),
        };

        var projects = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(head, Dock.Top);
        projects.Children.Add(head);
        projects.Children.Add(_tabStrip);

        var body = new Panel { Children = { _content, _hint } };

        var tabbed = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(projects, Dock.Top);
        tabbed.Children.Add(projects);
        tabbed.Children.Add(body);

        var root = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        root.Children.Add(tabbed);

        Content = root;

        _store.ProjectAdded += (_, project) => AddProjectTab(project);
        _store.ProjectRemoved += (_, project) => RemoveProjectTab(project);

        // ProjectUpdated 管「会话列表变了」这一件项目属性反应不出来的事：宿主推来新会话时，页签要跟着补。
        // 改名、上/下线走 project.Changed（在 AddProjectTab 里订阅），两边都进 RefreshProjectTab，谁先到都行。
        // 事件从界面线程发出（WorkspaceStore 已经切好了），这里直接动控件。
        // 写全名是因为窗口自己有个实例 Dispatcher 属性，光写 Dispatcher 会被解析成它（CS0176）。
        _store.ProjectUpdated += (_, project) => global::Avalonia.Threading.Dispatcher.UIThread.Post(() => RefreshProjectTab(project));
        _store.StatusChanged += (_, text) => _status.Text = text;

        _status.Text = _store.StatusText;
        UpdateHint();

        Opened += (_, _) => _ = _store.ConnectAsync();
        Closed += async (_, _) => await _store.DisposeAsync();
    }

    private Control BuildHeader()
    {
        var title = new TextBlock
        {
            Text = "CodeBuddy",
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var subtitle = new TextBlock
        {
            Text = "远程会话",
            FontSize = 12,
            Opacity = 0.5,
            Margin = new Avalonia.Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };

        var left = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { title, subtitle },
        };

        var row = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(_status, Dock.Right);
        row.Children.Add(_status);
        row.Children.Add(left);

        return new Border
        {
            Background = Brush("#F7F8FA"),
            BorderBrush = Brush("#E4E7EC"),
            BorderThickness = new Avalonia.Thickness(0, 0, 0, 1),
            Padding = new Avalonia.Thickness(16, 9),
            Child = row,
        };
    }

    private void AddProjectTab(ProjectModel project)
    {
        if (_views.ContainsKey(project)) return;

        var view = new SessionTabsView();
        view.Show(project);
        view.SendRequested = (session, prompt) => _store.SubmitAsync(session, prompt);        view.CancelRequested = session => _store.CancelAsync(session);
        // 滚到顶要更早的消息：宿主说没有更早的了就什么都不做。
        view.OlderRequested = session => _store.CanLoadOlder(session) ? _store.LoadOlderAsync(session) : Task.FromResult<string?>(null);
        view.SessionOpened += (_, session) =>
        {
            _ = _store.AttachAsync(session);
        };
        view.SessionActivated += (_, session) =>
        {
            _ = _store.AttachAsync(session);
        };
        _views[project] = view;

        var tab = MakeProjectTab(project);
        _tabs[project] = tab;
        _tabStrip.Children.Add(tab);

        // 宿主推来的改名、上/下线、会话列表变化都走这里，页签不用等下一次整表刷新。
        // 订阅时项目已经建好（还没交给界面），所以这一下不会因为「事件建好之前就发过」而漏掉。
        void OnProjectChanged(object? _, EventArgs __) => RefreshProjectTab(project);
        project.Changed += OnProjectChanged;
        _projectChanged[project] = OnProjectChanged;

        // 会话列表常常比项目晚半步到（两趟推送），页签不能等到刷新事件才补：一出项目页就把会话一次性补齐，
        // 会话页签本来就不在视觉树里，这里加完由 RefreshProjectTab 负责把选中的那页挂出去。
        foreach (var session in project.Sessions) view.Add(session);

        if (_active is null) Activate(project);
        UpdateHint();
    }

    /// <summary>切到某个项目的页内；没打开过就现场加一个。</summary>
    private void Activate(ProjectModel project)
    {
        if (!_views.TryGetValue(project, out var view)) return;

        // 上一页从窗口里拿下来再放下一页：同一时刻只挂一棵树，布局只算当前项目。
        _active = project;
        _content.Content = view;
        foreach (var (item, tab) in _tabs) tab.IsChecked = ReferenceEquals(item, project);

        view.ActivateFirst();
        if (view.Active is { } session) _ = _store.AttachAsync(session);
    }

    private ToggleButton MakeProjectTab(ProjectModel project)
    {
        var tab = new ToggleButton
        {
            Content = BuildProjectHeader(project),
            Padding = new Avalonia.Thickness(12, 6),
            Background = Brushes.Transparent,
            BorderThickness = new Avalonia.Thickness(0),
            CornerRadius = new Avalonia.CornerRadius(6),
            Classes = { "projectTab" },
            Tag = project,
        };
        tab.Click += (_, _) =>
        {
            if (tab.Tag is ProjectModel target) Activate(target);
        };
        return tab;
    }

    /// <summary>项目状态变了（宿主重报、断线重连）：页签还留着，只换状态点；会话列表变了补齐页签。</summary>
    private void RefreshProjectTab(ProjectModel project)
    {
        if (!_views.TryGetValue(project, out var view)) return;
        if (!_tabs.TryGetValue(project, out var tab)) return;

        tab.Content = BuildProjectHeader(project);

        // 会话列表按宿主说法合并过：新会话补一个页签，已开着的保留原对象、不会丢时间线。
        var before = view.TabCount;
        foreach (var session in project.Sessions) view.Add(session);
        if (view.TabCount == before) return;

        // 新补进来的页签也要订阅到宿主（关闭过再重开、或宿主那边新开的会话）。
        if (_active is null) Activate(project);
        else if (ReferenceEquals(_active, project))
        {
            // 已挂着的页里补了新页签：只把当前选中恢复过来，重新订阅交给 AddProjectTab / 页签切换去做。
            view.ActivateFirst();
        }
    }

    private Control BuildProjectHeader(ProjectModel project)
    {
        var dot = new Ellipse
        {
            Width = 7,
            Height = 7,
            Fill = Brush(project.Connected ? "#3AA76D" : "#C2C8D0"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Avalonia.Thickness(0, 0, 7, 0),
        };

        var name = new TextBlock
        {
            Text = project.Name,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var host = new TextBlock
        {
            Text = project.HostName,
            FontSize = 11,
            Opacity = 0.45,
            Margin = new Avalonia.Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };

        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { dot, name, host },
        };
    }

    private void RemoveProjectTab(ProjectModel project)
    {
        if (!_views.Remove(project, out var view)) return;

        if (_projectChanged.Remove(project, out var handler)) project.Changed -= handler;
        if (_tabs.Remove(project, out var tab)) _tabStrip.Children.Remove(tab);
        if (!ReferenceEquals(_active, project)) return;

        // 收掉的是当前页：顺手切到剩下的第一个，没有就空着。
        if (ReferenceEquals(_content.Content, view)) _content.Content = null;
        _active = null;
        if (_views.Keys.FirstOrDefault() is { } next) Activate(next);
        UpdateHint();
    }

    private void UpdateHint() => _hint.IsVisible = _views.Count == 0;

    /// <summary>测试用：看提示语有没有在（项目来了以后要藏起来）。</summary>
    internal TextBlock Hint => _hint;

    /// <summary>测试用：标题条右下角那句连接状态。</summary>
    internal TextBlock Status => _status;

    /// <summary>测试用：外层项目页签条。</summary>
    internal StackPanel TabStrip => _tabStrip;

    /// <summary>测试用：当前项目那一页。</summary>
    internal ContentControl Page => _content;

    private static IBrush Brush(string color) => new SolidColorBrush(Color.Parse(color));
}
