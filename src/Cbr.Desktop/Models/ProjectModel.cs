namespace Cbr.Desktop.Models;

/// <summary>一个远程项目：一台主机上的一个 IDE 工作区。</summary>
/// <remarks>
/// 宿主侧发布的就是 IDE 实例（一个窗口 = 一个工作区），所以 <see cref="Id"/> 用「设备 id + IDE pid」拼成，
/// 同一个工作区重开 IDE 会换 pid，界面上按工作区目录合并展示由宿主侧决定。
/// </remarks>
public sealed class ProjectModel
{
    public required string Id { get; init; }

    /// <summary>页签上显示的名字：工作区目录名。</summary>
    /// <remarks>
    /// 宿主重报项目时会更新它（工作区被改名），所以不是 init-only。
    /// 写了值就通知页签，界面不用等下一次整表刷新。
    /// </remarks>
    public required string Name
    {
        get => _name;
        set => Set(ref _name, value, notify: true);
    }

    public string? Folder { get; set; }

    /// <summary>产品名，例如「CodeBuddy CN」。</summary>
    public string? Product { get; init; }

    /// <summary>来自哪台主机（设备 id）。</summary>
    public required string HostDeviceId { get; set; }

    public required string HostName { get; set; }

    /// <summary>IDE 进程号；未连上时为空。</summary>
    public int? Pid { get; set; }

    /// <summary>页签状态点用的文案。</summary>
    public string Status
    {
        get => _status;
        set => Set(ref _status, value, notify: true);
    }

    /// <summary>IDE 还连着。改了才通知，页签状态点跟着变。</summary>
    public bool Connected
    {
        get => _connected;
        set => Set(ref _connected, value, notify: true);
    }

    public List<SessionModel> Sessions { get; } = [];

    /// <summary>改了页签上显示的东西（名字、状态点、会话标题/时间）之后，界面上开着的项目页 tab 据此刷新。</summary>
    public event EventHandler? Changed;

    private string _name = "工作区";
    private string _status = "未连接";
    private bool _connected;

    private void Set<T>(ref T field, T value, bool notify)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;

        // required 成员在构造器里先于订阅者赋值：此时还没有人听，发了也没用。
        field = value;
        if (notify) Changed?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>一个会话。</summary>
public sealed class SessionModel
{
    public required string ConversationId { get; init; }

    public required ProjectModel Project { get; init; }

    public string Title { get; set; } = "新会话";

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>生成中，页签和输入框据此显示状态。</summary>
    public bool IsRunning { get; set; }

    public List<TimelineItem> Items { get; } = [];

    /// <summary>改了内容之后，界面上已经打开的页签据此刷新。</summary>
    public event EventHandler? Changed;

    private int _quiet;
    private bool _dirty;

    /// <summary>
    /// 批量改多条时先压住通知，改完一次性发：快照灌进来是几十条，一条一发等于让界面整表重建几十遍。
    /// 只推迟，不丢失——压住期间只要有人改过，放开时就补发一次。
    /// </summary>
    public IDisposable Defer()
    {
        _quiet++;
        return new Resume(this);
    }

    public void NotifyChanged()
    {
        if (_quiet > 0)
        {
            _dirty = true;
            return;
        }

        _dirty = false;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private sealed class Resume(SessionModel session) : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done) return;
            _done = true;
            session._quiet--;
            if (session._quiet == 0 && session._dirty) session.NotifyChanged();
        }
    }
}

/// <summary>时间线上的一条：一条消息，或一个「上下文已压缩」之类的分隔。</summary>
public sealed class TimelineItem
{
    public required string Id { get; init; }

    /// <summary>user / assistant / system。</summary>
    public required string Role { get; init; }

    public bool IsUser => Role == "user";

    public bool IsAssistant => Role == "assistant";

    public bool IsSystem => Role == "system";

    /// <summary>正在流式输出：最后一条助手消息会带着光标。</summary>
    public bool Streaming { get; set; }

    /// <summary>系统消息是分隔条（例如上下文压缩），不显示正文。</summary>
    public bool IsDivider => IsSystem;

    public string DividerText { get; set; } = "上下文已压缩";

    public List<MessagePart> Parts { get; } = [];

    /// <summary>正文摊平后的纯文本，复制和自检用。</summary>
    public string PlainText => string.Join("\n", Parts.OfType<TextPart>().Select(p => p.Text));

    public bool HasToolCalls => Parts.Any(p => p is ToolCallPart);
}

/// <summary>消息里的一个片段。</summary>
public abstract class MessagePart;

/// <summary>正文片段：显示文本原样保留。</summary>
public sealed class TextPart(string text) : MessagePart
{
    public string Text { get; } = text;
}

/// <summary>工具调用片段：一行摘要 + 状态。</summary>
public sealed class ToolCallPart(ToolCallInfo tool) : MessagePart
{
    public ToolCallInfo Tool { get; } = tool;
}

/// <summary>工具调用的原始信息。</summary>
public sealed class ToolCallInfo
{
    public required string Id { get; init; }

    /// <summary>工具名，例如 Bash、Read、Edit。</summary>
    public required string Name { get; init; }

    /// <summary>executed / failed / cancelled / pending。</summary>
    public string Status { get; init; } = "executed";

    public bool Failed => Status is "failed" or "error" or "rejected";

    public bool Cancelled => Status is "cancelled" or "canceled";

    public bool Pending => Status is "pending" or "running";

    /// <summary>参数快照：摘要由 <see cref="Formatting.ToolSummary"/> 从这里生成。</summary>
    public System.Text.Json.Nodes.JsonObject? Args { get; init; }
}

/// <summary><see cref="MessagePart"/> 的种类常量，给界面模板选择用。</summary>
public static class MessagePartKind
{
    public const string Text = "text";

    public const string Tool = "tool";
}