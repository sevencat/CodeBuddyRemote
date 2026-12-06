using System.Collections.ObjectModel;
using System.Net;
using System.Net.Sockets;
using Avalonia.Threading;
using Cbr.Relay;

namespace Cbr.RelayApp;

/// <summary>
/// 中转的运行壳：启停 <see cref="RelayServer"/>，每 500 毫秒取一份快照刷到各个列表上。
/// 界面只对着这里暴露的属性和集合；所有改动都在界面线程上做。
/// </summary>
internal sealed class RelayHostViewModel : IDisposable
{
    private readonly RelayServer _relay;
    private readonly DispatcherTimer _timer;
    private bool _refreshing;

    /// <summary>没有指定端口时用的端口；被占用就退回到让系统挑。</summary>
    private const int DefaultPort = 49000;

    public RelayHostViewModel()
    {
        _relay = new RelayServer(new RelayServerOptions());
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => Refresh());
    }

    public string AccessKey => _relay.AccessKey;

    /// <summary>各网卡对应的连接地址，给手机端抄。</summary>
    public ObservableCollection<string> ListenAddresses { get; } = [];

    /// <summary>登记过的设备。</summary>
    public ObservableCollection<DeviceRow> Devices { get; } = [];

    /// <summary>在线计算机，以及正在分享它的设备。</summary>
    public ObservableCollection<HostRow> Hosts { get; } = [];

    public ObservableCollection<TunnelRow> Tunnels { get; } = [];

    public ObservableCollection<EventRow> Events { get; } = [];

    public string Summary { get; private set; } = "中转未启动";

    public string Totals { get; private set; } = "";

    public bool IsRunning { get; private set; }

    /// <summary>运行状态或地址变了，界面要跟着换按钮与标题。</summary>
    public event Action? Changed;

    /// <summary>启动失败之类的一次性提示。</summary>
    public event Action<string>? Failed;

    /// <summary>0 表示全部网络，1 表示只监听本机回环。</summary>
    public int InterfaceIndex { get; set; }

    public int Port { get; private set; } = DefaultPort;

    public async Task StartAsync()
    {
        if (_relay.Running) return;
        var address = InterfaceIndex == 1 ? IPAddress.Loopback : IPAddress.Any;
        try
        {
            await _relay.StartAsync(address, Port);
        }
        catch (Exception e) when (e is SocketException or InvalidOperationException)
        {
            Failed?.Invoke($"启动失败：{e.Message}");
            return;
        }
        IsRunning = true;
        Port = _relay.Port;
        ShowAddresses();
        _timer.Start();
        Refresh();
        Changed?.Invoke();
    }

    public async Task StopAsync()
    {
        if (!_relay.Running) return;
        _timer.Stop();
        await _relay.StopAsync();
        IsRunning = false;
        ShowAddresses();
        Refresh();
        Changed?.Invoke();
    }

    /// <summary>选定端口：0 表示让系统挑一个。</summary>
    public void SetPort(int port)
    {
        if (IsRunning || port is < 0 or > 65535) return;
        Port = port;
        ShowAddresses();
        Changed?.Invoke();
    }

    public void SetInterface(int index)
    {
        if (IsRunning || index is < 0 or > 1) return;
        InterfaceIndex = index;
        ShowAddresses();
        Changed?.Invoke();
    }

    private void ShowAddresses()
    {
        ListenAddresses.Clear();
        if (!IsRunning)
        {
            // 还没监听，先给个样子：端口定了就显示端口，地址等启动后再列。
            ListenAddresses.Add($"ws://…:{(Port == 0 ? "自动" : Port.ToString())}/v1");
            return;
        }
        var addresses = InterfaceIndex == 1
            ? ["127.0.0.1"]
            : RelayServer.LocalAddresses().Select(address => address.ToString()).ToList();
        foreach (var text in addresses) ListenAddresses.Add($"ws://{text}:{Port}/v1");
    }

    private void Refresh()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            var snapshot = _relay.Snapshot();
            Merge(Devices, snapshot.Devices, info => new DeviceRow(info), row => row.Info.Id, (row, info) => row.Update(info));
            Merge(Hosts, snapshot.Hosts, info => new HostRow(info), row => row.Info.DeviceId, (row, info) => row.Update(info));
            Merge(Tunnels, snapshot.Tunnels, info => new TunnelRow(info), row => row.Info.Id, (row, info) => row.Update(info));
            RefreshEvents(snapshot.Events);

            var online = snapshot.Devices.Count(device => device.Online);
            var sharing = snapshot.Hosts.Count(host => host.Shares.Count > 0);
            Summary = IsRunning
                ? $"{online} 台设备在线（共 {snapshot.Devices.Count} 台登记过），{snapshot.Tunnels.Count} 条隧道转发中，{sharing} 台计算机正被分享"
                : "中转未启动";
            Totals = $"设备 → 计算机 {DeviceRow.Size(snapshot.BytesFromDevices)} / {snapshot.MessagesFromDevices} 条" +
                     $"    计算机 → 设备 {DeviceRow.Size(snapshot.BytesToDevices)} / {snapshot.MessagesToDevices} 条" +
                     $"    累计隧道 {snapshot.TunnelsTotal}，登录 {snapshot.LoginsTotal}，被拒 {snapshot.RejectedTunnels}";
            Changed?.Invoke();
        }
        finally
        {
            _refreshing = false;
        }
    }

    /// <summary>事件流只追加：比最上面那条新的插到最前面，超过 300 条从尾巴上裁。</summary>
    private void RefreshEvents(IReadOnlyList<RelayEvent> events)
    {
        var since = Events.Count == 0 ? (DateTimeOffset?)null : Events[0].Info.At;
        var fresh = since is { } known
            ? events.Where(item => item.At > known).Reverse().ToList()
            : events.Reverse().ToList();
        foreach (var item in fresh) Events.Insert(0, new EventRow(item));
        while (Events.Count > 300) Events.RemoveAt(Events.Count - 1);
    }

    /// <summary>
    /// 按 key 把新快照并进现有行：同 key 只更新、新 key 插到对应位置、消失的 key 删掉。
    /// 这样列表项始终是同一批对象，选中行和数据绑定都不会被刷掉。
    /// </summary>
    private static void Merge<TItem, TRow>(
        ObservableCollection<TRow> rows,
        IReadOnlyList<TItem> items,
        Func<TItem, TRow> create,
        Func<TRow, string> keyOf,
        Action<TRow, TItem> update)
    {
        // 新快照里该有哪几行（同 key 只认第一条）。
        var byItem = new List<(string Key, TItem Item)>(items.Count);
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var key = keyOf(create(item));
            if (wanted.Add(key)) byItem.Add((key, item));
        }

        // 现有行按 key 归位；重复的行直接删掉。
        var existing = new Dictionary<string, TRow>(StringComparer.Ordinal);
        for (var index = rows.Count - 1; index >= 0; index--)
        {
            var key = keyOf(rows[index]);
            if (!wanted.Contains(key) || !existing.TryAdd(key, rows[index])) rows.RemoveAt(index);
        }

        // 新 key 插到它在快照里的位置，老 key 只更新字段。
        for (var index = 0; index < byItem.Count; index++)
        {
            var (key, item) = byItem[index];
            if (existing.TryGetValue(key, out var row))
            {
                update(row, item);
                continue;
            }
            row = create(item);
            rows.Insert(Math.Min(index, rows.Count), row);
        }
    }

    public void Dispose()
    {
        _timer.Stop();
        try { _relay.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5)); }
        catch (AggregateException) { }
    }
}
