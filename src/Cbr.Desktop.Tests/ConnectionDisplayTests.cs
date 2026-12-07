using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Cbr.Desktop.Data;
using Cbr.Desktop.Tests.Fakes;
using Cbr.Desktop.Views;
using Cbr.Protocol;
using Xunit;

namespace Cbr.Desktop.Tests;

/// <summary>
/// 连接层的显示：从「还没连接」到「已连接」、项目页签、会话页签，全在 Avalonia 无窗口环境里用假宿主跑。
/// </summary>
/// <remarks>
/// 假宿主接在同一条 <see cref="SecureChannel"/> / <see cref="RemoteConnection"/> 协议栈上，只省掉中转与登录，
/// 所以这里对界面显示的断言与真链路同义：状态条、项目页签、会话页签都只看连接层送进来的数据。
/// </remarks>
public sealed class ConnectionDisplayTests
{
    private const string ProjectId = "proj-1";
    private const string ConversationId = "conv-1";

    [AvaloniaFact]
    public async Task 连上假宿主后显示已连接和项目页签()
    {
        await using var host = new FakeHost { Setup = RegisterProject };
        var (window, store) = Open(host);
        try
        {
            // 项目页一出来就自动 attach：会话页进视觉树、状态条定成「已连接」，才算这一轮显示走完。
            await WaitForAsync(() => store.Projects.Count == 1 && window.TabStrip.Children.Count == 1 && FindSessionPanes(window).Count == 1);
            await WaitForAsync(() => window.Status.Text == "已连接");

            Assert.Equal("已连接", window.Status.Text);
            Assert.False(window.Hint.IsVisible);
            Assert.Single(store.Projects);
            Assert.Equal("演示项目", store.Projects[0].Name);
            Assert.True(store.Projects[0].Connected);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task 会话列表到达后补齐内层会话页签()
    {
        await using var host = new FakeHost { Setup = RegisterProject };
        var (window, store) = Open(host);
        try
        {
            await WaitForAsync(() => store.Projects.FirstOrDefault()?.Sessions.Count == 1);

            // 会话页签在项目页里，项目页只有被激活时才挂进窗口；这里等它进视觉树再找。
            await WaitForAsync(() => FindSessionPanes(window).Count == 1);

            var pane = Assert.Single(FindSessionPanes(window));
            Assert.Contains("第一次对话", FindTexts(pane), StringComparer.Ordinal);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task 打开会话后时间线显示快照里的消息()
    {
        await using var host = new FakeHost
        {
            Setup = connection =>
            {
                RegisterProject(connection);
                connection.Handle(SessionMethods.ConversationAttach, SessionJsonContext.Default.ConversationRequest,
                    SessionJsonContext.Default.ConversationAttachResult, (request, _) => Task.FromResult(Attach(request)));
            },
        };

        var (window, store) = Open(host);
        try
        {
            await WaitForAsync(() => FindSessionPanes(window).Count == 1);

            // 快照落地后时间线重绘排在 Background 优先级，得泵到它跑完。
            await WaitForAsync(() => FindBodies(window).Count == 2);

            var texts = FindBodies(window).Select(body => body.Text).ToList();
            Assert.Contains("你好，来自假宿主", texts);
            Assert.Contains("收到，这是一段回答。", texts);
            Assert.Equal(2, store.Projects[0].Sessions[0].Items.Count);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task 宿主漏掉后连接层报不可重试的失败原因()
    {
        await using var host = new FakeHost
        {
            FailWith = () => new HostLinkException(HostLinkFailure.Fatal, "还没有配置中转访问密钥。"),
        };

        var (window, store) = Open(host);
        try
        {
            await WaitForAsync(() => window.Status.Text == "还没有配置中转访问密钥。");

            // 不可重试的错误只试一次就停下，不能原地每 5 秒重试一遍。
            await Task.Delay(300);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, host.AcceptCount);
            Assert.Empty(store.Projects);
            Assert.True(window.Hint.IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task 可重试的失败先提示再重连()
    {
        var attempts = 0;
        await using var host = new FakeHost
        {
            // 第一次说宿主不在线，第二次起正常连上：看「重连中 → 已连接」这一路显示。
            FailWith = () => Interlocked.Increment(ref attempts) == 1
                ? new HostLinkException(HostLinkFailure.HostOffline, "宿主不在线。")
                : null,
            Setup = RegisterProject,
        };

        var (window, store) = Open(host);
        try
        {
            await WaitForAsync(() => window.Status.Text == "宿主不在线。" || window.Status.Text == "正在重连…");
            Assert.Equal("宿主不在线。", window.Status.Text);

            // 重连要等 5 秒，测试给足时间；连上后项目页签与状态都要回来。
            // 连上会自动 attach，状态条中途会闪一下「会话没打开」：等它定成「已连接」。
            await WaitForAsync(() => store.Projects.Count == 1 && window.Status.Text == "已连接", TimeSpan.FromSeconds(20));
            Assert.Equal("已连接", window.Status.Text);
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

        // Opened 里会开始连接；先 Show 再等。
        window.Show();
        return (window, store);
    }

    /// <summary>假宿主会回答的东西：项目列表 + 那个项目的会话列表 + 空快照（连上就会自动 attach）。</summary>
    private static void RegisterProject(RemoteConnection connection)
    {
        // 项目页一出来就把会话开出来并 attach：不答这一笔，状态条会被「会话没打开」顶掉。
        connection.Handle(SessionMethods.ConversationAttach, SessionJsonContext.Default.ConversationRequest,
            SessionJsonContext.Default.ConversationAttachResult, (_, _) => Task.FromResult(new ConversationAttachResult
            {
                SubscriptionId = "sub-1",
                Snapshot = new ConversationSnapshot
                {
                    Title = "第一次对话",
                    Messages = [],
                    State = new JsonObject { ["hasInflight"] = false, ["activityState"] = "idle" },
                },
            }));


        connection.Handle(SessionMethods.ProjectList, SessionJsonContext.Default.ProjectListResult, _ => Task.FromResult(
            new ProjectListResult
            {
                Projects =
                [
                    new ProjectInfo { Id = ProjectId, Name = "演示项目", HostDeviceId = "dev-1", HostName = "测试机", Pid = 1234, Online = true },
                ],
            }));

        connection.Handle(SessionMethods.ConversationList, SessionJsonContext.Default.ProjectRequest, SessionJsonContext.Default.ConversationListResult,
            (request, _) => Task.FromResult(new ConversationListResult
            {
                Conversations =
                [
                    new ConversationInfo { ConversationId = ConversationId, Title = "第一次对话", UpdatedAt = "2026-12-07T10:00:00+08:00" },
                ],
            }));
    }

    private static ConversationAttachResult Attach(ConversationRequest request)
    {
        Assert.Equal(ProjectId, request.ProjectId);
        Assert.Equal(ConversationId, request.ConversationId);

        return new ConversationAttachResult
        {
            SubscriptionId = "sub-1",
            Snapshot = new ConversationSnapshot
            {
                Title = "第一次对话",
                Messages =
                [
                    new JsonObject
                    {
                        ["id"] = "m1",
                        ["messageType"] = "user",
                        ["content"] = "你好，来自假宿主",
                    },
                    new JsonObject
                    {
                        ["id"] = "m2",
                        ["messageType"] = "assistant",
                        ["content"] = new JsonArray
                        {
                            new JsonObject { ["type"] = "text", ["text"] = "收到，这是一段回答。" },
                        },
                    },
                ],
                State = new JsonObject { ["hasInflight"] = false, ["activityState"] = "idle" },
            },
        };
    }

    // ------------------------------------------------------------------ 查找与等待

    private static List<SessionPaneView> FindSessionPanes(Window window) =>
        [.. window.GetVisualDescendants().OfType<SessionPaneView>()];

    /// <summary>时间线里画出来的正文：自绘控件，文字只在它自己的 Text 上。</summary>
    private static List<MessageBodyView> FindBodies(Visual root) =>
        [.. root.GetVisualDescendants().OfType<MessageBodyView>()];

    private static List<string> FindTexts(Visual root) =>
        [.. root.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text ?? "").Where(text => text.Length > 0)];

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
