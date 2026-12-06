using System.Text.Json.Nodes;
using Cbr.Desktop.Models;
using Cbr.Desktop.Timeline;

namespace Cbr.Desktop.Data;

/// <summary>
/// 还没有连上真实主机时用的数据：两个项目、各几个会话，时间线用实测抓到的样例填充。
/// </summary>
/// <remarks>
/// 这是界面骨架阶段的脚手架：连上宿主后 <see cref="WorkspaceStore"/> 会用真实项目整体替换掉；
/// 第一次连接就失败（没配密钥、密码不对、中途没有宿主）时保留它，窗口不至于空着。
/// 样例来自本机 IDE 的 conversation/attach 快照（已截断）。
/// </remarks>
public static class SampleData
{
    public static void Fill(WorkspaceStore store, string reason = "示例数据")
    {
        var relay = new ProjectModel
        {
            Id = "demo:desk:CodeBuddyRemote",
            Name = "CodeBuddyRemote",
            Folder = @"F:\proj\CodeBuddyRemote",
            Product = "CodeBuddy CN",
            HostDeviceId = "demo",
            HostName = "这台的 IDE",
            Pid = 0,
            Status = reason,
        };

        var octopus = new ProjectModel
        {
            Id = "demo:desk:Octopus",
            Name = "Octopus-1.0.3026",
            Folder = @"F:\proj\CodeBuddyRemote\Octopus-1.0.3026",
            Product = "CodeBuddy CN",
            HostDeviceId = "demo",
            HostName = "这台的 IDE",
            Pid = 0,
            Status = reason,
        };

        var sample = LoadSample();

        var first = new SessionModel
        {
            ConversationId = "sample-history",
            Project = relay,
            Title = "规划远程 CodeBuddy 方案",
            UpdatedAt = DateTimeOffset.Now,
            IsRunning = true,
        };
        FillFromSnapshot(first, sample, streamingLast: true);

        var second = new SessionModel
        {
            ConversationId = "sample-short",
            Project = relay,
            Title = "接收端界面怎么做",
            UpdatedAt = DateTimeOffset.Now.AddMinutes(-20),
        };
        FillFromSnapshot(second, sample, streamingLast: false, take: 4);
        second.Title = "接收端界面怎么做";

        var third = new SessionModel
        {
            ConversationId = "sample-dock",
            Project = octopus,
            Title = "Dock 页签怎么复用",
            UpdatedAt = DateTimeOffset.Now.AddMinutes(-45),
        };
        FillFromSnapshot(third, sample, streamingLast: false, take: 2);
        third.Title = "Dock 页签怎么复用";

        var fourth = new SessionModel
        {
            ConversationId = "sample-empty",
            Project = octopus,
            Title = "新会话",
            UpdatedAt = DateTimeOffset.Now.AddMinutes(-2),
        };

        relay.Sessions.Add(first);
        relay.Sessions.Add(second);
        octopus.Sessions.Add(third);
        octopus.Sessions.Add(fourth);
        store.Projects.Add(relay);
        store.Projects.Add(octopus);
    }

    private static JsonObject? LoadSample()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Samples", "session-sample.json");
            if (!File.Exists(path)) return null;
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void FillFromSnapshot(SessionModel session, JsonObject? snapshot, bool streamingLast, int take = int.MaxValue)
    {
        if (snapshot?["messages"] is not JsonArray messages) return;

        var index = 0;
        foreach (var message in messages)
        {
            if (index++ >= take) break;
            if (message is not JsonObject objectMessage) continue;
            var last = index >= Math.Min(take, messages.Count);
            var item = TimelineMapper.Upsert(session, objectMessage, streaming: streamingLast && last);
            // 样例里最后一条助手消息带着流式光标，其余静态展示。
            if (item is not null && !(streamingLast && last)) item.Streaming = false;
        }

        session.NotifyChanged();
    }
}
