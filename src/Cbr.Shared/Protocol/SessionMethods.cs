using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Cbr.Protocol;

/// <summary>
/// 隧道内宿主回答的业务方法：接收端（PC）调用，转发客户端（宿主）转给 IDE。
/// </summary>
/// <remarks>
/// 与 IDE 桥接用的名字保持一致（<c>conversation/list</c> 等），这样宿主转发时不必做名字映射，
/// 排错时两边的日志也能直接对照。载荷原样透传，宿主只补上 <c>projectId</c> 以便区分是哪个 IDE 实例。
/// </remarks>
public static class SessionMethods
{
    /// <summary>列出宿主发布的全部项目（一台主机上的每个 IDE 工作区）。参数 <see cref="Nothing"/>，回答 <see cref="ProjectListResult"/>。</summary>
    public const string ProjectList = "project/list";

    /// <summary>列出某个项目的会话。参数 <see cref="ProjectRequest"/>，回答 <see cref="ConversationListResult"/>。</summary>
    public const string ConversationList = "conversation/list";

    /// <summary>订阅一个会话，回答里带历史快照。参数 <see cref="ConversationRequest"/>，回答 <see cref="ConversationAttachResult"/>。</summary>
    /// <remarks>
    /// 快照只带最新一页（宿主有上限），<see cref="ConversationSnapshot.HasMore"/> 说还有没有更早的；
    /// 那样一条消息都不会超帧上限。更早的用 <see cref="ConversationHistory"/> 一页页往回要。
    /// </remarks>
    public const string ConversationAttach = "conversation/attach";

    /// <summary>往回翻一页历史，不改变订阅。参数 <see cref="ConversationRequest"/>（<c>before</c> 是上一页的游标），回答 <see cref="ConversationAttachResult"/>。</summary>
    public const string ConversationHistory = "conversation/history";

    /// <summary>不看了：把这台设备的订阅摘掉，名额让给排队的会话。参数 <see cref="ConversationRequest"/>，回答 <see cref="Nothing"/>。</summary>
    public const string ConversationDetach = "conversation/detach";

    /// <summary>发一条提示词。参数 <see cref="PromptRequest"/>，回答 <see cref="Nothing"/>。</summary>
    public const string PromptSubmit = "prompt/submit";

    /// <summary>停止当前生成。参数 <see cref="ConversationRequest"/>，回答 <see cref="Nothing"/>。</summary>
    public const string PromptCancel = "prompt/cancel";

    /// <summary>宿主发布了新的项目（新的 IDE 实例连上、或工作区变化）。<see cref="ProjectListResult"/>。</summary>
    public const string ProjectChanged = "project/changed";

    /// <summary>一个项目的会话列表变了。<see cref="ProjectConversationsResult"/>。</summary>
    public const string ConversationChanged = "conversation/changed";

    /// <summary>会话增量：<c>reset</c> 表示整体重放，<c>ops</c> 里是 upsert/remove。参数 <see cref="ConversationDelta"/>。</summary>
    public const string ConversationMessages = "conversation/messages";

    /// <summary>会话状态（生成中、待确认等）。参数 <see cref="ConversationStateChanged"/>。</summary>
    public const string ConversationState = "conversation/state";

    /// <summary>
    /// 宿主不再实时推这个会话了（订阅名额被更热门的会话抢走）。参数 <see cref="ConversationRequest"/>；
    /// 接收端要重新 <c>conversation/attach</c> 才能接着收增量。
    /// </summary>
    public const string ConversationPaused = "conversation/paused";

    /// <summary>宿主那一侧出了状况，界面上按项目显示一行原因。</summary>
    public const string HostStatus = "host/status";
}

/// <summary>一台主机发布的一个项目 = 一个 IDE 窗口的工作区。</summary>
/// <param name="Id">宿主给的稳定 id：设备 id + 工作区路径，IDE 重启后不变。</param>
/// <param name="Pid">IDE 进程号；0 表示当前没连上。</param>
public sealed class ProjectInfo
{
    public string Id { get; set; } = "";

    /// <summary>页签上的名字：工作区目录名。</summary>
    public string Name { get; set; } = "";

    /// <summary>工作区目录的完整路径。</summary>
    public string? Folder { get; set; }

    /// <summary>主机的设备 id。</summary>
    public string HostDeviceId { get; set; } = "";

    /// <summary>主机名，主机自己报上来的。</summary>
    public string HostName { get; set; } = "";

    public int Pid { get; set; }

    /// <summary>true 表示这个 IDE 窗口此刻连着，消息是实时的。</summary>
    public bool Online { get; set; }

    /// <summary>没连上时的原因，连上了就为空。</summary>
    public string? Status { get; set; }
}

public sealed class ProjectListResult
{
    public List<ProjectInfo> Projects { get; set; } = [];
}

/// <summary>会话列表里的一项。字段名与 IDE 的 <c>conversation/list</c> 一致。</summary>
public sealed class ConversationInfo
{
    public string ConversationId { get; set; } = "";

    public string Title { get; set; } = "";

    /// <summary>ISO 8601；IDE 给什么就原样带过来。</summary>
    public string? UpdatedAt { get; set; }
}

public sealed class ConversationListResult
{
    public List<ConversationInfo> Conversations { get; set; } = [];
}

/// <summary>指到某个项目。</summary>
public sealed class ProjectRequest
{
    public string ProjectId { get; set; } = "";
}

/// <summary>指到某个会话。attach 时还可以指定要哪一段历史（见 <see cref="SessionMethods.ConversationHistory"/>）。</summary>
public sealed class ConversationRequest
{
    public string ProjectId { get; set; } = "";

    public string ConversationId { get; set; } = "";

    /// <summary>要哪一段历史之前的消息；空表示最新的那一页。只对 attach 有意义。</summary>
    public string? Before { get; set; }

    /// <summary>这一页最多几条；空表示宿主的上限。只对 attach 有意义。</summary>
    public int? Limit { get; set; }
}

public sealed class PromptRequest
{
    public string ProjectId { get; set; } = "";

    public string ConversationId { get; set; } = "";

    public string Prompt { get; set; } = "";
}

/// <summary>
/// 订阅成功的回答：<c>snapshot.messages</c> 与 <c>snapshot.state</c> 的形状与 IDE 一模一样，
/// 接收端用同一套解析（<c>TimelineMapper</c>）。
/// </summary>
public sealed class ConversationAttachResult
{
    public string SubscriptionId { get; set; } = "";

    public ConversationSnapshot Snapshot { get; set; } = new();
}

public sealed class ConversationSnapshot
{
    /// <summary>这一页的消息，按 IDE 给的顺序。</summary>
    public List<JsonNode?> Messages { get; set; } = [];

    public JsonObject? State { get; set; }

    public string? Title { get; set; }

    /// <summary>更早还有消息：拿 <see cref="Before"/> 再要一页（见 <see cref="SessionMethods.ConversationHistory"/>）。</summary>
    public bool HasMore { get; set; }

    /// <summary>接在下一段的游标（不含）：要更早的，传它的 id。</summary>
    public string? Before { get; set; }

    /// <summary>这个会话一共多少条消息；IDE 没说就是空。</summary>
    public int? Total { get; set; }
}

/// <summary>
/// 会话增量。形状照 IDE 的 <c>conversation/messages</c>：
/// <c>ops</c> 每项是 <c>{type:"upsert", message}</c> 或 <c>{type:"remove", id}</c>。
/// </summary>
public sealed class ConversationDelta
{
    public string ProjectId { get; set; } = "";

    public string ConversationId { get; set; } = "";

    /// <summary>订阅方要整体重放：先清空，再按 <see cref="Ops"/> 应用。</summary>
    public bool Reset { get; set; }

    public List<JsonObject> Ops { get; set; } = [];

    /// <summary>顺带带来的完整状态；没有就为空。</summary>
    public JsonObject? State { get; set; }
}

public sealed class ConversationStateChanged
{
    public string ProjectId { get; set; } = "";

    public string ConversationId { get; set; } = "";

    /// <summary>IDE 原样的 state 对象（<c>activityState</c>、<c>hasInflight</c>、<c>pendingPermissions</c> 等）。</summary>
    public JsonObject? State { get; set; }
}

public sealed class ProjectConversationsResult
{
    public string ProjectId { get; set; } = "";

    public List<ConversationInfo> Conversations { get; set; } = [];
}

public sealed class HostStatusEvent
{
    public string ProjectId { get; set; } = "";

    public bool Online { get; set; }

    public string? Message { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ProjectInfo))]
[JsonSerializable(typeof(ProjectListResult))]
[JsonSerializable(typeof(ConversationInfo))]
[JsonSerializable(typeof(ConversationListResult))]
[JsonSerializable(typeof(ProjectRequest))]
[JsonSerializable(typeof(ConversationRequest))]
[JsonSerializable(typeof(PromptRequest))]
[JsonSerializable(typeof(ConversationAttachResult))]
[JsonSerializable(typeof(ConversationSnapshot))]
[JsonSerializable(typeof(ConversationDelta))]
[JsonSerializable(typeof(ConversationStateChanged))]
[JsonSerializable(typeof(ProjectConversationsResult))]
[JsonSerializable(typeof(HostStatusEvent))]
public sealed partial class SessionJsonContext : JsonSerializerContext;
