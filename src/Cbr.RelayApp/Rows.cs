namespace Cbr.RelayApp;

/// <summary>
/// 监控界面显示用的行。中转的 <see cref="Cbr.Relay.RelaySnapshot"/> 每次刷新都是一份新对象，
/// 直接塞进列表会让控件反复重建；这里让每一行稳定地对应一台设备/一条隧道，只改字段。
/// </summary>
internal sealed class DeviceRow(Cbr.Relay.RelayDeviceInfo info)
{
    public Cbr.Relay.RelayDeviceInfo Info { get; private set; } = info;

    public string Name => Info.Name;
    public string Kind => Info.Kind switch { "phone" => "手机", _ => "桌面" };
    public string State => Info.Online ? "在线" : "离线";
    public string Traffic => Human(Info.BytesIn, Info.BytesOut);
    public string LastSeen => Info.LastSeenAt.ToLocalTime().ToString("MM-dd HH:mm");

    public void Update(Cbr.Relay.RelayDeviceInfo next) => Info = next;

    internal static string Human(long inBytes, long outBytes) => $"↓{Size(inBytes)}  ↑{Size(outBytes)}";

    internal static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
    };
}

/// <summary>一台在线的计算机，以及正在被哪几台设备分享。</summary>
internal sealed class HostRow(Cbr.Relay.RelayHostSnapshot info)
{
    public Cbr.Relay.RelayHostSnapshot Info { get; private set; } = info;

    public string Name => Info.Name;
    public string Sharing => Info.Shares.Count == 0
        ? "还没有人连进来"
        : string.Join("、", Info.Shares.Select(share => share.DeviceName));

    public void Update(Cbr.Relay.RelayHostSnapshot next) => Info = next;
}

/// <summary>一条正在搬运数据的隧道。</summary>
internal sealed class TunnelRow(Cbr.Relay.RelayTunnelSnapshot info)
{
    public Cbr.Relay.RelayTunnelSnapshot Info { get; private set; } = info;

    public string Route => $"{Info.DeviceName} → {Info.HostName}";
    public string Address => Info.DeviceAddress;
    public string Since => Info.StartedAt.ToLocalTime().ToString("HH:mm:ss");
    public string Duration
    {
        get
        {
            var span = DateTimeOffset.UtcNow - Info.StartedAt;
            return span.TotalHours >= 1 ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}" : $"{span.Minutes:00}:{span.Seconds:00}";
        }
    }
    public string FromDevice => $"{Info.MessagesFromDevice} 条 / {DeviceRow.Size(Info.BytesFromDevice)}";
    public string ToDevice => $"{Info.MessagesToDevice} 条 / {DeviceRow.Size(Info.BytesToDevice)}";
    public string State => Info is { DeviceConnected: true, HostConnected: true } ? "转发中" : "收尾中";

    public void Update(Cbr.Relay.RelayTunnelSnapshot next) => Info = next;
}

/// <summary>一条事件。中转不写日志文件，这里把它的事件流当滚动日志用。</summary>
internal sealed class EventRow(Cbr.Relay.RelayEvent info)
{
    public Cbr.Relay.RelayEvent Info { get; } = info;

    public string Time => Info.At.ToString("HH:mm:ss");
    public string Kind => Info.Kind switch
    {
        Cbr.Relay.RelayEventKind.ServerStarted => "启动",
        Cbr.Relay.RelayEventKind.ServerStopped => "停止",
        Cbr.Relay.RelayEventKind.HostOnline => "上线",
        Cbr.Relay.RelayEventKind.HostOffline => "下线",
        Cbr.Relay.RelayEventKind.TunnelOpened => "隧道",
        Cbr.Relay.RelayEventKind.TunnelClosed => "关闭",
        Cbr.Relay.RelayEventKind.TunnelRejected => "拒绝",
        Cbr.Relay.RelayEventKind.LoginSucceeded => "登录",
        Cbr.Relay.RelayEventKind.LoginFailed => "登录失败",
        _ => "其他",
    };
    public string Message => Info.Message;
    public bool IsProblem => Info.Kind is Cbr.Relay.RelayEventKind.LoginFailed or Cbr.Relay.RelayEventKind.TunnelRejected;
}
