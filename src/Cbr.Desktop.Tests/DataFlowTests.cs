using System.Diagnostics;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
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
/// 收发数据：接收端发出去的话要原样落到宿主那头，宿主推来的增量与状态要立刻变成时间线和按钮。
/// </summary>
/// <remarks>
/// 走的是产品里的 <see cref="WorkspaceStore"/> → <see cref="HostSession"/> → <see cref="RemoteConnection"/> 整套，
/// 只有中转与隧道换成进程内管道，所以这里断言的参数、返回值和界面变化与真链路同义。
/// </remarks>
public sealed class DataFlowTests
{
    private const string ProjectId = "proj-1";
    private const string ConversationId = "conv-1";

    [AvaloniaFact]
    public async Task 发出去的一句话原样到达宿主并返回成功()
    {
        await using var host = Harness();

        var (window, store) = Open(host);
        try
        {
            var session = await ConnectedSessionAsync(window, store, host);

            var error = await store.SubmitAsync(session, "帮我看下登录页为什么会闪");

            Assert.Null(error);
            Assert.Equal(1, host.Handled.GetValueOrDefault(SessionMethods.PromptSubmit));

            // 宿主收到的是序列化后的原文：字段名与 IDE 那边一致。
            var request = Assert.IsType<JsonObject>(host.Received[SessionMethods.PromptSubmit]);
            Assert.Equal(ProjectId, (string?)request["projectId"]);
            Assert.Equal(ConversationId, (string?)request["conversationId"]);
            Assert.Equal("帮我看下登录页为什么会闪", (string?)request["prompt"]);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task 宿主拒绝时把原因交回界面()
    {
        await using var host = Harness();

        // 宿主认不出这个项目：走真链路里的错误应答（RemoteException 整句回来）。
        host.Setup = connection =>
        {
            RegisterProject(host, connection);
            host.Handle(connection, SessionMethods.PromptSubmit, SessionJsonContext.Default.PromptRequest, RemoteJsonContext.Default.Nothing,
                (_, _) => throw new RemoteException(RemoteProtocol.InvalidParams, "没有这个项目：proj-1"));
        };

        var (window, store) = Open(host);
        try
        {
            var session = await ConnectedSessionAsync(window, store, host);

            var error = await store.SubmitAsync(session, "随便一句");

            // 界面拿到的就是这句人话：输入框留着原文，用户不必重打。
            Assert.Equal("没有这个项目：proj-1", error);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task 停止请求带上项目和会话()
    {
        await using var host = Harness();

        var (window, store) = Open(host);
        try
        {
            var session = await ConnectedSessionAsync(window, store, host);

            Assert.Null(await store.CancelAsync(session));
            Assert.Equal(1, host.Handled.GetValueOrDefault(SessionMethods.PromptCancel));

            var request = Assert.IsType<JsonObject>(host.Received[SessionMethods.PromptCancel]);
            Assert.Equal(ProjectId, (string?)request["projectId"]);
            Assert.Equal(ConversationId, (string?)request["conversationId"]);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task 时间线收到增量后画出新消息()
    {
        await using var host = Harness();

        var (window, store) = Open(host);
        try
        {
            var session = await ConnectedSessionAsync(window, store, host);
            await WaitForAsync(() => FindBodies(window).Count == 0 && FindSessionPanes(window).Count == 1);

            // 真宿主那边：订阅之后 IDE 推来的一问一答。
            await PushDeltaAsync(host, new JsonObject
            {
                ["id"] = "u1",
                ["messageType"] = "user",
                ["content"] = "第一条",
            });
            await PushDeltaAsync(host, Assistant("a1", "答第一条"));
            await PushDeltaAsync(host, Assistant("a2", "答第二条"));

            await WaitForAsync(() => FindBodies(window).Count == 3);
            var texts = FindBodies(window).Select(body => body.Text).ToList();
            Assert.Equal(["第一条", "答第一条", "答第二条"], texts);
            Assert.Equal(3, session.Items.Count);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task 增量更新同一条时只换内容不加条()
    {
        await using var host = Harness();

        var (window, store) = Open(host);
        try
        {
            var session = await ConnectedSessionAsync(window, store, host);
            await WaitForAsync(() => FindSessionPanes(window).Count == 1);

            await PushDeltaAsync(host, Assistant("a1", "正在输"));
            await WaitForAsync(() => FindBodies(window).Count == 1);

            await PushDeltaAsync(host, Assistant("a1", "正在输入的答案。"));
            await WaitForAsync(() => FindBodies(window).Any(body => body.Text == "正在输入的答案。"));

            Assert.Single(FindBodies(window));
            Assert.Single(session.Items);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task 宿主说在生成时露出停止按钮且不能再发()
    {
        await using var host = Harness();

        var (window, store) = Open(host);
        try
        {
            var session = await ConnectedSessionAsync(window, store, host);
            await WaitForAsync(() => FindSessionPanes(window).Count == 1);
            var pane = Assert.Single(FindSessionPanes(window));
            Assert.False(pane.StopButton.IsVisible);

            await host.Connection!.NotifyAsync(SessionMethods.ConversationState, new ConversationStateChanged
            {
                ProjectId = ProjectId,
                ConversationId = ConversationId,
                State = Running(),
            }, SessionJsonContext.Default.ConversationStateChanged);

            await WaitForAsync(() => session.IsRunning);
            Assert.True(pane.StopButton.IsVisible);
            Assert.Equal("生成中…", pane.StatusLine.Text);

            // 生成中按发送只给一句提示，不往外发。
            pane.Input.Text = "再问一句";
            pane.Submit();
            await WaitForAsync(() => pane.Notice.IsVisible);
            Assert.Equal("正在生成，先停止或等它答完。", pane.Notice.Text);
            Assert.Equal("再问一句", pane.Input.Text);

            // 答完：状态回落，停止按钮收起。
            await host.Connection.NotifyAsync(SessionMethods.ConversationState, new ConversationStateChanged
            {
                ProjectId = ProjectId,
                ConversationId = ConversationId,
                State = new JsonObject { ["hasInflight"] = false, ["activityState"] = "idle" },
            }, SessionJsonContext.Default.ConversationStateChanged);

            await WaitForAsync(() => !session.IsRunning);
            Assert.False(pane.StopButton.IsVisible);
            Assert.Equal("演示项目 · 0 条", pane.StatusLine.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task 没连上时发送直接说还没连上()
    {
        await using var host = new FakeHost
        {
            FailWith = () => new HostLinkException(HostLinkFailure.HostOffline, "宿主不在线。"),
        };

        var (window, store) = Open(host);
        try
        {
            await WaitForAsync(() => window.Status.Text == "宿主不在线。" || window.Status.Text == "正在重连…");

            // 借一个离线项目当载体：连接层不认它，发送根本不会到宿主。
            var project = new ProjectModel { Id = ProjectId, Name = "演示项目", HostDeviceId = "dev-1", HostName = "测试机" };
            var session = new SessionModel { ConversationId = ConversationId, Project = project };

            Assert.Equal("还没连上宿主。", await store.SubmitAsync(session, "有人吗"));
            Assert.Equal("还没连上宿主。", await store.CancelAsync(session));
        }
        finally
        {
            window.Close();
        }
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

    /// <summary>项目、会话、attach 与收发都登记好的假宿主：接收端一连上就把会话页开出来并 attach。</summary>
    private static FakeHost Harness()
    {
        FakeHost host = null!;
        host = new FakeHost { Setup = connection => RegisterProject(host, connection) };
        return host;
    }

    /// <summary>假宿主会回答的东西：项目列表、会话列表、空快照，以及收发那三样（都先记一笔再应答）。</summary>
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

        host.Handle(connection, SessionMethods.PromptSubmit, SessionJsonContext.Default.PromptRequest, RemoteJsonContext.Default.Nothing,
            (_, _) => Task.FromResult(Nothing.Value));

        host.Handle(connection, SessionMethods.PromptCancel, SessionJsonContext.Default.ConversationRequest, RemoteJsonContext.Default.Nothing,
            (_, _) => Task.FromResult(Nothing.Value));
    }

    /// <summary>等连上、页签出来、attach 落地（宿主收下了请求），再把会话模型交出来。</summary>
    private static async Task<SessionModel> ConnectedSessionAsync(MainWindow window, WorkspaceStore store, FakeHost host)
    {
        await WaitForAsync(() => store.Projects.FirstOrDefault()?.Sessions.Count == 1 && FindSessionPanes(window).Count == 1);
        await WaitForAsync(() => host.Handled.GetValueOrDefault(SessionMethods.ConversationAttach) > 0);

        // attach 的应答落回界面后才算订阅好：之后推的增量才会被认。
        var session = store.Projects[0].Sessions[0];
        await WaitForAsync(() => session.Title == "第一次对话");
        return session;
    }

    private static async Task PushDeltaAsync(FakeHost host, JsonObject message)
    {
        Assert.NotNull(host.Connection);
        await host.Connection.NotifyAsync(SessionMethods.ConversationMessages, new ConversationDelta
        {
            ProjectId = ProjectId,
            ConversationId = ConversationId,
            Ops = [new JsonObject { ["type"] = "upsert", ["message"] = message }],
        }, SessionJsonContext.Default.ConversationDelta);
    }

    private static JsonObject Assistant(string id, string text) => new()
    {
        ["id"] = id,
        ["messageType"] = "assistant",
        ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = text } },
    };

    private static JsonObject Running() => new() { ["hasInflight"] = true, ["activityState"] = "running" };

    // ------------------------------------------------------------------ 查找与等待

    private static List<SessionPaneView> FindSessionPanes(Window window) =>
        [.. window.GetVisualDescendants().OfType<SessionPaneView>()];

    private static List<MessageBodyView> FindBodies(Visual root) =>
        [.. root.GetVisualDescendants().OfType<MessageBodyView>()];

    /// <summary>一边泵 UI 队列一边等条件成立：连接、事件、重绘都排在 Dispatcher 上。</summary>
    private static async Task WaitForAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(10);
        var watch = Stopwatch.StartNew();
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
