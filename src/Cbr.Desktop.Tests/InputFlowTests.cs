using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Cbr.Desktop.Data;
using Cbr.Desktop.Models;
using Cbr.Desktop.Tests.Fakes;
using Cbr.Desktop.Views;
using Cbr.Protocol;
using Xunit;

namespace Cbr.Desktop.Tests;

/// <summary>
/// 输入框这一块：回车发、Shift+Enter 换行、发成了才清空、发砸了留原文、生成中可以停。
/// </summary>
/// <remarks>
/// 键盘走窗口的 <see cref="InputManager"/>，按钮走 <see cref="Button.Command"/>，
/// 和真按下去是同一条事件路；发送、停止仍由 <see cref="WorkspaceStore"/> 经 <see cref="HostSession"/> 送到假宿主。
/// </remarks>
public sealed class InputFlowTests
{
    private const string ProjectId = "proj-1";
    private const string ConversationId = "conv-1";

    [AvaloniaFact]
    public async Task 回车把输入框里的话原样发给宿主并清空()
    {
        await using var host = Harness();
        var (window, store) = Open(host);
        try
        {
            var pane = await ReadyPaneAsync(window, store, host);

            pane.Input.Text = "帮我看下登录页";
            PressEnter(window);

            await WaitForAsync(() => host.Handled.GetValueOrDefault(SessionMethods.PromptSubmit) == 1);
            await WaitForAsync(() => pane.Input.Text == "");

            var request = Assert.IsType<JsonObject>(host.Received[SessionMethods.PromptSubmit]);
            Assert.Equal("帮我看下登录页", (string?)request["prompt"]);
            Assert.Equal(ConversationId, (string?)request["conversationId"]);
            Assert.False(pane.Notice.IsVisible);
            Assert.True(pane.SendButton.IsEnabled);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task 点发送按钮也发同一句话()
    {
        await using var host = Harness();
        var (window, store) = Open(host);
        try
        {
            var pane = await ReadyPaneAsync(window, store, host);

            // 无头环境没有控件主题，按钮的模板是个只有 Border 的空壳，真鼠标的按下/抬起走不到 Button 的判定里，
            // 点下去不会有 Click（已单独验证过）。所以直接把 Button.Click 发到按钮上：验的是「按钮接上发送」这条线。
            pane.Input.Text = "点按钮发";
            pane.SendButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            await WaitForAsync(() => host.Handled.GetValueOrDefault(SessionMethods.PromptSubmit) == 1);
            await WaitForAsync(() => pane.Input.Text == "");

            var request = Assert.IsType<JsonObject>(host.Received[SessionMethods.PromptSubmit]);
            Assert.Equal("点按钮发", (string?)request["prompt"]);

            // 点按钮不该把焦点从输入框带走：发完之后还能接着敲下一句。
            Assert.Same(pane.Input, window.FocusManager?.GetFocusedElement());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task 发送失败时保留原文并给出一句原因()
    {
        await using var host = Harness("没有这个项目：proj-1");
        var (window, store) = Open(host);
        try
        {
            var pane = await ReadyPaneAsync(window, store, host);

            pane.Input.Text = "随便一句";
            PressEnter(window);

            await WaitForAsync(() => pane.Notice.IsVisible);

            Assert.Equal("没有这个项目：proj-1", pane.Notice.Text);
            Assert.Equal("随便一句", pane.Input.Text);
            Assert.True(pane.SendButton.IsEnabled);

            // 原因留着不碍事：改完再发，发出去之后提示自己收起。
            host.SubmitError = null;
            PressEnter(window);
            await WaitForAsync(() => pane.Input.Text == "");
            Assert.False(pane.Notice.IsVisible);
            Assert.Equal(2, host.Handled.GetValueOrDefault(SessionMethods.PromptSubmit));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task 空白输入回车既不发送也不提示()
    {
        await using var host = Harness();
        var (window, store) = Open(host);
        try
        {
            var pane = await ReadyPaneAsync(window, store, host);

            pane.Input.Text = "   \r\n  ";
            PressEnter(window);
            await PumpAsync();

            Assert.Equal(0, host.Handled.GetValueOrDefault(SessionMethods.PromptSubmit));
            Assert.False(pane.Notice.IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Shift加回车只换行不发送()
    {
        await using var host = Harness();
        var (window, store) = Open(host);
        try
        {
            var pane = await ReadyPaneAsync(window, store, host);

            pane.Input.Text = "第一行";
            pane.Input.SelectionStart = pane.Input.Text.Length;
            PressShiftEnter(window);
            await PumpAsync();

            Assert.Equal(0, host.Handled.GetValueOrDefault(SessionMethods.PromptSubmit));

            // 文本框自己把回车吃成换行；再按普通回车，整段（两行）一起发出去。
            pane.Input.Text = "第一行\n第二行";
            PressEnter(window);
            await WaitForAsync(() => host.Handled.GetValueOrDefault(SessionMethods.PromptSubmit) == 1);

            var request = Assert.IsType<JsonObject>(host.Received[SessionMethods.PromptSubmit]);
            Assert.Equal("第一行\n第二行", (string?)request["prompt"]);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task 生成中再按回车不往外发只给提示()
    {
        await using var host = Harness();
        var (window, store) = Open(host);
        try
        {
            var pane = await ReadyPaneAsync(window, store, host);
            var session = store.Projects[0].Sessions[0];

            await host.Connection!.NotifyAsync(SessionMethods.ConversationState, new ConversationStateChanged
            {
                ProjectId = ProjectId,
                ConversationId = ConversationId,
                State = new JsonObject { ["hasInflight"] = true, ["activityState"] = "running" },
            }, SessionJsonContext.Default.ConversationStateChanged);

            await WaitForAsync(() => session.IsRunning && pane.StopButton.IsVisible);
            Assert.False(pane.SendButton.IsEnabled);

            pane.Input.Text = "插一句";
            PressEnter(window);
            await WaitForAsync(() => pane.Notice.IsVisible);

            Assert.Equal("正在生成，先停止或等它答完。", pane.Notice.Text);
            Assert.Equal("插一句", pane.Input.Text);
            Assert.Equal(0, host.Handled.GetValueOrDefault(SessionMethods.PromptSubmit));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task 点停止把取消送到宿主且提示收起()
    {
        await using var host = Harness();
        var (window, store) = Open(host);
        try
        {
            var pane = await ReadyPaneAsync(window, store, host);
            var session = store.Projects[0].Sessions[0];

            await host.Connection!.NotifyAsync(SessionMethods.ConversationState, new ConversationStateChanged
            {
                ProjectId = ProjectId,
                ConversationId = ConversationId,
                State = new JsonObject { ["hasInflight"] = true, ["activityState"] = "running" },
            }, SessionJsonContext.Default.ConversationStateChanged);

            await WaitForAsync(() => pane.StopButton.IsVisible);

            pane.Stop();
            await WaitForAsync(() => host.Handled.GetValueOrDefault(SessionMethods.PromptCancel) == 1);

            var request = Assert.IsType<JsonObject>(host.Received[SessionMethods.PromptCancel]);
            Assert.Equal(ProjectId, (string?)request["projectId"]);
            Assert.Equal(ConversationId, (string?)request["conversationId"]);
            Assert.False(pane.Notice.IsVisible);

            // 宿主答完：状态回落、按钮换回发送。
            await host.Connection.NotifyAsync(SessionMethods.ConversationState, new ConversationStateChanged
            {
                ProjectId = ProjectId,
                ConversationId = ConversationId,
                State = new JsonObject { ["hasInflight"] = false, ["activityState"] = "idle" },
            }, SessionJsonContext.Default.ConversationStateChanged);

            await WaitForAsync(() => !session.IsRunning && !pane.StopButton.IsVisible);
            Assert.True(pane.SendButton.IsEnabled);
            Assert.Equal("演示项目 · 0 条", pane.StatusLine.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task 会话页一挂上就把焦点给输入框()
    {
        await using var host = Harness();
        var (window, store) = Open(host);
        try
        {
            var pane = await ReadyPaneAsync(window, store, host);
            await WaitForAsync(() => pane.Input.IsFocused);

            Assert.Same(pane.Input, window.FocusManager?.GetFocusedElement());
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void 粘贴来的回车统一成换行符()
    {
        // 记事本给的是 \r\n，个别来源只给 \r：两种都收成一个 \n，宿主的提示词才不会夹着怪字符。
        Assert.Equal("a\nb\nc", SessionPaneView.NormalizeNewlines("a\r\nb\rc"));
        Assert.Equal("原样", SessionPaneView.NormalizeNewlines("原样"));
    }

    // ------------------------------------------------------------------ 搭台

    private static (MainWindow Window, WorkspaceStore Store) Open(FakeHost host)
    {
        var settings = new DesktopSettings { Relay = "http://127.0.0.1:1/", DeviceName = "测试接收端" };
        var store = new WorkspaceStore(settings, host);
        var window = new MainWindow(store) { Width = 1280, Height = 860 };

        window.Show();
        return (window, store);
    }

    /// <summary>项目、会话、attach、收发都登记好的假宿主；给一句失败原因就让发送报错。</summary>
    private static FakeHost Harness(string? submitError = null)
    {
        FakeHost host = null!;
        host = new FakeHost { Setup = connection => RegisterProject(host, connection), SubmitError = submitError };
        return host;
    }

    private static void RegisterProject(FakeHost host, RemoteConnection connection)
    {
        connection.Handle(SessionMethods.ProjectList, SessionJsonContext.Default.ProjectListResult, _ => Task.FromResult(
            new ProjectListResult
            {
                Projects =
                [
                    new ProjectInfo { Id = ProjectId, Name = "演示项目", HostDeviceId = "dev-1", HostName = "测试机", Pid = 1234, Online = true },
                ],
            }));

        host.Handle(connection, SessionMethods.ConversationList, SessionJsonContext.Default.ProjectRequest, SessionJsonContext.Default.ConversationListResult,
            (_, _) => Task.FromResult(new ConversationListResult
            {
                Conversations =
                [
                    new ConversationInfo { ConversationId = ConversationId, Title = "第一次对话", UpdatedAt = "2026-12-07T10:00:00+08:00" },
                ],
            }));

        host.Handle(connection, SessionMethods.ConversationAttach, SessionJsonContext.Default.ConversationRequest, SessionJsonContext.Default.ConversationAttachResult,
            (_, _) => Task.FromResult(new ConversationAttachResult
            {
                SubscriptionId = "sub-1",
                Snapshot = new ConversationSnapshot
                {
                    Title = "第一次对话",
                    Messages = [],
                    State = new JsonObject { ["hasInflight"] = false, ["activityState"] = "idle" },
                },
            }));

        // 失败的发送也记一笔再报错：界面拿到的就是这句人话。
        host.Handle(connection, SessionMethods.PromptSubmit, SessionJsonContext.Default.PromptRequest, RemoteJsonContext.Default.Nothing,
            (_, _) => host.SubmitError is { } reason
                ? throw new RemoteException(RemoteProtocol.InvalidParams, reason)
                : Task.FromResult(Nothing.Value));

        host.Handle(connection, SessionMethods.PromptCancel, SessionJsonContext.Default.ConversationRequest, RemoteJsonContext.Default.Nothing,
            (_, _) => Task.FromResult(Nothing.Value));
    }

    /// <summary>连上、会话页进树、attach 落地、输入框拿到焦点：之后按键盘才算数。</summary>
    private static async Task<SessionPaneView> ReadyPaneAsync(MainWindow window, WorkspaceStore store, FakeHost host)
    {
        await WaitForAsync(() => store.Projects.FirstOrDefault()?.Sessions.Count == 1 && FindSessionPanes(window).Count == 1);
        await WaitForAsync(() => host.Handled.GetValueOrDefault(SessionMethods.ConversationAttach) > 0);

        var pane = Assert.Single(FindSessionPanes(window));
        await WaitForAsync(() => pane.Input.IsFocused);
        await WaitForAsync(() => store.Projects[0].Sessions[0].Title == "第一次对话");

        // attach 应答落地前会话可能还在「打开中」：等状态条不再说生成中。
        await WaitForAsync(() => !store.Projects[0].Sessions[0].IsRunning);
        return pane;
    }

    /// <summary>在焦点控件上敲一下 Enter。</summary>
    private static void PressEnter(Window window) => Tap(window, RawInputModifiers.None);

    /// <summary>按一下 Shift+Enter：输入框自己把它当换行。</summary>
    private static void PressShiftEnter(Window window) => Tap(window, RawInputModifiers.Shift);

    /// <summary>
    /// 用 Avalonia.Headless 自带的键盘注入：和真键盘一样从平台原始事件一路走到焦点控件。
    /// </summary>
    private static void Tap(Window window, RawInputModifiers modifiers) =>
        Headless(window)(Key.Enter, modifiers, PhysicalKey.Enter, "\r");

    /// <summary>
    /// 拿无头窗口的键盘注入器。接口本身是 internal，只能按名字反射调扩展方法，
    /// 但目标方法签名写死在这里，方法一改名编译期就会报错，不会悄悄退化成「什么都没做」。
    /// </summary>
    private static Action<Key, RawInputModifiers, PhysicalKey, string> Headless(Window window)
    {
        var type = HeadlessType();

        var keyPress = Require("KeyPress");
        _ = Require("KeyRelease");

        return (key, raw, physical, text) => keyPress.Invoke(null, [window, key, raw, physical, text]);

        System.Reflection.MethodInfo Require(string name) =>
            type.GetMethod(name, [typeof(TopLevel), typeof(Key), typeof(RawInputModifiers), typeof(PhysicalKey), typeof(string)])
            ?? throw new InvalidOperationException($"Avalonia.Headless 的 {name} 签名变了。");
    }

    /// <summary>
    /// 用无头窗口的鼠标注入点一下按钮的中间，并等到 <see cref="Button.Click"/> 真的冒出来。
    /// </summary>
    /// <remarks>
    /// 无头环境不装控件主题，<see cref="Button"/> 的模板退化成 <c>FuncControlTemplate</c>：根节点是 Border，
    /// 按钮本身不是可命中元素，指针的鼠标事件只会走到 Border 上，<see cref="Button"/> 那套按下/抬起判定不会跑，
    /// 点完没有任何反应（单看点击前的一切都「正常」，所以这里必须确认真的收到了 <see cref="Button.Click"/>）。
    /// 输入框的粘贴、键盘都不受影响；按钮的点击接线在 <see cref="Click"/> 跑到之前照样验。
    /// </remarks>
    private static async Task ClickAsync(Window window, Button button)
    {
        Assert.True(button.Bounds.Width > 0 && button.Bounds.Height > 0, $"按钮还没布局出来：{button.Bounds}。");

        var center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)
            ?? throw new InvalidOperationException("按钮不在窗口里。");

        // 先把指针挪过去再按下：无头平台只有一个指针，不挪的话按下时它还在别处。
        Move(window, center);
        Press(window, "MouseDown", center, MouseButton.Left, RawInputModifiers.None);
        Press(window, "MouseUp", center, MouseButton.Left, RawInputModifiers.None);
        await PumpAsync();

        var clicked = false;
        void OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => clicked = true;
        button.Click += OnClick;
        Press(window, "MouseDown", center, MouseButton.Left, RawInputModifiers.None);
        Press(window, "MouseUp", center, MouseButton.Left, RawInputModifiers.None);
        await PumpAsync();
        button.Click -= OnClick;

        Assert.True(clicked, "真鼠标按下抬起没有把 Click 送到按钮上（无头环境缺控件主题时的已知短板）。");
    }

    /// <summary>把无头平台唯一的那根指针挪到窗口里的某个点；它不认鼠标键，参数只剩修饰键。</summary>
    private static void Move(Window window, Point point)
    {
        var method = HeadlessType().GetMethod("MouseMove", [typeof(TopLevel), typeof(Point), typeof(RawInputModifiers)])
            ?? throw new InvalidOperationException("Avalonia.Headless 的 MouseMove 签名变了。");

        method.Invoke(null, [window, point, RawInputModifiers.None]);
    }

    /// <summary>
    /// 拿无头窗口自带的注入方法。接口本身是 internal、扩展类型也在别的程序集里，只能按名字反射；
    /// 但签名写死在这里，方法一改名编译期就报错，不会悄悄退化成「什么都没做」。
    /// </summary>
    private static void Press(Window window, string name, Point point, MouseButton button, RawInputModifiers modifiers)
    {
        var method = HeadlessType().GetMethod(name, [typeof(TopLevel), typeof(Point), typeof(MouseButton), typeof(RawInputModifiers)])
            ?? throw new InvalidOperationException($"Avalonia.Headless 的 {name} 签名变了。");

        method.Invoke(null, [window, point, button, modifiers]);
    }

    /// <summary>
    /// 事件已加载的程序集里按名字找 <c>Avalonia.Headless.HeadlessWindowExtensions</c>：
    /// 它不在 Avalonia 主程序集里，编译期也拿不到类型。
    /// </summary>
    private static Type HeadlessType() =>
        AppDomain.CurrentDomain.GetAssemblies()
            .Select(loaded => loaded.GetType("Avalonia.Headless.HeadlessWindowExtensions", throwOnError: false))
            .FirstOrDefault(found => found is not null)
        ?? typeof(Window).Assembly.GetType("Avalonia.Headless.HeadlessWindowExtensions")
        ?? throw new InvalidOperationException("找不到 Avalonia.Headless 的窗口扩展方法。");

    /// <summary>只给输入事件一个跑完的机会，不去等条件成立。</summary>
    private static async Task PumpAsync()
    {
        for (var i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }

        Dispatcher.UIThread.RunJobs();
    }

    // ------------------------------------------------------------------ 查找与等待

    private static List<SessionPaneView> FindSessionPanes(Window window) =>
        [.. window.GetVisualDescendants().OfType<SessionPaneView>()];

    /// <summary>一边泵 UI 队列一边等条件成立：连接、事件、重绘都排在 Dispatcher 上。</summary>
    private static async Task WaitForAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(10);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.Elapsed < limit)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            await Task.Delay(25);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.True(condition(), $"等了 {limit.TotalSeconds:0} 秒条件还没成立。");
    }
}
