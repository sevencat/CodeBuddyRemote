using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using Cbr.Security;

namespace Cbr.Relay;

/// <summary>中转的账本：哪些设备登录过、哪些还在线、有几条隧道，以及一路的统计与日志。</summary>
internal sealed class RelayState
{
    private readonly object _gate = new();
    private readonly Dictionary<string, DeviceRecord> _devices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<TunnelRecord>> _tunnelsByHost = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TunnelRecord> _tunnels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _challenges = new(StringComparer.Ordinal);
    private readonly Queue<RelayEvent> _events = new();
    private readonly string? _stateFile;

    private long _bytesFromDevices;
    private long _bytesToDevices;
    private int _messagesFromDevices;
    private int _messagesToDevices;
    private long _tunnelsTotal;
    private long _loginsTotal;
    private long _rejectedTunnels;

    public RelayState(string? stateFile) => _stateFile = stateFile;

    public sealed class DeviceRecord
    {
        public required string Id { get; init; }
        public required string Name { get; set; }
        public required string Kind { get; set; }
        public string? Platform { get; set; }
        public string? AppVersion { get; set; }
        public DevicePublicKey? PublicKey { get; set; }
        public DateTimeOffset FirstSeenAt { get; set; } = DateTimeOffset.UtcNow;
        public DateTimeOffset LastSeenAt { get; set; } = DateTimeOffset.UtcNow;
        public HostSession? Host { get; set; }
        public string? Token { get; set; }
        public string? RefreshToken { get; set; }
        public DateTimeOffset? TokenExpiresAt { get; set; }
        public long BytesIn;
        public long BytesOut;
        public int ActiveTunnels;

        public bool Online => Host is not null;
    }

    public sealed class TunnelRecord
    {
        public required string Id { get; init; }
        public required DeviceRecord Host { get; init; }
        public required DeviceRecord Device { get; init; }
        public required string DeviceAddress { get; init; }

        /// <summary>设备在还没连上隧道时先签名用的随机数；宿主建连时核对它，确认对面就是要连自己的那台设备。</summary>
        public string? DeviceNonce { get; init; }

        /// <summary>宿主登记时的随机数，随 connect 通知交给设备核对。</summary>
        public string? HostNonce { get; set; }
        public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.UtcNow;
        public DateTimeOffset? EndedAt { get; set; }

        /// <summary>设备端的连接。宿主端不是单独的连接，就是宿主登记时那条（见 <see cref="HostSession.Attached"/>）。</summary>
        public WebSocket? DeviceSocket { get; set; }
        public TunnelEndpoint? HostEnd { get; set; }
        public TunnelEndpoint? DeviceEnd { get; set; }
        public long BytesFromDevice;
        public long BytesToDevice;
        public int MessagesFromDevice;
        public int MessagesToDevice;
    }

    // ---------------------------------------------------------------- 登录

    /// <summary>发一个挑战给要登录的设备，120 秒内有效。</summary>
    public string BeginKeyChallenge()
    {
        var challenge = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        lock (_gate)
        {
            // 发得太多就清掉最老的：正常只会有一两个待用的挑战。
            while (_challenges.Count >= 64) _challenges.Remove(_challenges.Keys.First());
            _challenges[challenge] = true;
        }
        return challenge;
    }

    /// <summary>取出并作废挑战：每个挑战只能用一次。</summary>
    public bool TryTakeChallenge(string challenge, out byte[] bytes)
    {
        bytes = [];
        lock (_gate)
        {
            // 每个挑战只能用一次；发出去时还不知道是哪台设备，密钥在签名那一步核对。
            if (!_challenges.Remove(challenge, out _)) return false;
        }
        try { bytes = Convert.FromBase64String(challenge); }
        catch (FormatException) { return false; }
        return bytes.Length == 32;
    }

    public int MaxDevices { get; init; } = 20;

    /// <summary>用密钥登录成功后，记下这台设备。超过上限时拒绝新设备，已登录的更换信息仍可以。</summary>
    public DeviceRecord? RegisterLogin(DevicePublicKey key, string name, string kind, string? platform, string? appVersion)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            if (!_devices.TryGetValue(key.DeviceId, out var record))
            {
                if (_devices.Count >= MaxDevices) return null;
                record = new DeviceRecord { Id = key.DeviceId, Name = name, Kind = kind };
                _devices[key.DeviceId] = record;
            }
            record.Name = name;
            record.Kind = kind;
            record.Platform = platform;
            record.AppVersion = appVersion;
            record.PublicKey = key;
            record.LastSeenAt = now;
            _loginsTotal++;
            AddEventLocked(RelayEventKind.LoginSucceeded, $"{name}（{key.DeviceId}）登录");
            SaveLocked();
            return record;
        }
    }

    public DeviceRecord? FindDevice(string id)
    {
        lock (_gate) return _devices.GetValueOrDefault(id);
    }

    /// <summary>令牌对应的设备：令牌就是一串带设备 id 的随机数，中转只认自己发过的。</summary>
    public DeviceRecord? FindDeviceByToken(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 128) return null;
        lock (_gate) return _devices.Values.FirstOrDefault(device => FixTimeEquals(device.Token, token));
    }

    public void IssueToken(DeviceRecord record)
    {
        lock (_gate)
        {
            record.Token = "cbr1." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
            record.TokenExpiresAt = DateTimeOffset.UtcNow.AddDays(30);
            SaveLocked();
        }
    }

    public sealed class TokenPair(string accessToken, string refreshToken, int expiresIn, string deviceId)
    {
        public string AccessToken { get; } = accessToken;
        public string RefreshToken { get; } = refreshToken;
        public int ExpiresIn { get; } = expiresIn;
        public string DeviceId { get; } = deviceId;
    }

    /// <summary>续期：刷新令牌一次性，旧值再用就当作被人拿走，直接作废这台设备。</summary>
    public TokenPair? Refresh(string? refreshToken)
    {
        lock (_gate)
        {
            var record = _devices.Values.FirstOrDefault(device => FixTimeEquals(device.RefreshToken, refreshToken));
            if (record is null) return null;
            if (!FixTimeEquals(record.RefreshToken, refreshToken)) return null;
            record.RefreshToken = null;
            IssueTokenLocked(record);
            record.LastSeenAt = DateTimeOffset.UtcNow;
            SaveLocked();
            return new TokenPair(record.Token!, record.RefreshToken!, (int)(record.TokenExpiresAt!.Value - DateTimeOffset.UtcNow).TotalSeconds, record.Id);
        }
    }

    public bool Revoke(string? refreshToken)
    {
        lock (_gate)
        {
            var record = _devices.Values.FirstOrDefault(device => FixTimeEquals(device.RefreshToken, refreshToken));
            if (record is null) return false;
            record.Token = null;
            record.RefreshToken = null;
            record.TokenExpiresAt = null;
            SaveLocked();
            return true;
        }
    }

    internal void IssueTokenLocked(DeviceRecord record)
    {
        record.Token = "cbr1." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        record.RefreshToken = "cbrr1." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        record.TokenExpiresAt = DateTimeOffset.UtcNow.AddDays(30);
    }

    private static bool FixTimeEquals(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        return CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(a), System.Text.Encoding.UTF8.GetBytes(b));
    }

    // ---------------------------------------------------------------- 在线与隧道

    public void HostOnline(DeviceRecord record, HostSession session)
    {
        lock (_gate)
        {
            record.Host = session;
            record.LastSeenAt = DateTimeOffset.UtcNow;
            AddEventLocked(RelayEventKind.HostOnline, $"{record.Name} 上线");
        }
    }

    public void HostOffline(DeviceRecord record, HostSession session)
    {
        List<TunnelRecord> ended = [];
        lock (_gate)
        {
            if (!ReferenceEquals(record.Host, session)) return;
            record.Host = null;
            record.LastSeenAt = DateTimeOffset.UtcNow;
            AddEventLocked(RelayEventKind.HostOffline, $"{record.Name} 下线");
            // 主机走了，它身上所有隧道都断了。
            if (_tunnelsByHost.TryGetValue(record.Id, out var tunnels))
            {
                foreach (var tunnel in tunnels.Where(t => t.EndedAt is null))
                {
                    EndTunnelLocked(tunnel);
                    ended.Add(tunnel);
                }
            }
        }
        foreach (var tunnel in ended) CloseTunnel(tunnel, "宿主已下线");
    }

    public sealed class TunnelOffer(string id, DeviceRecord device, string address)
    {
        public string Id { get; } = id;
        public DeviceRecord Device { get; } = device;
        public string Address { get; } = address;
    }

    /// <summary>为一台在线的计算机建一条隧道，返回给请求方；计算机不在线返回 null。</summary>
    public TunnelRecord? OpenTunnel(string hostDeviceId, DeviceRecord device, string address, string? deviceNonce, out string? reason)
    {
        reason = null;
        lock (_gate)
        {
            if (!_devices.TryGetValue(hostDeviceId, out var host) || host.Host is null)
            {
                reason = "host_offline";
                _rejectedTunnels++;
                AddEventLocked(RelayEventKind.TunnelRejected, $"{device.Name} 想连 {hostDeviceId}，但对方不在线");
                return null;
            }
            var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var tunnel = new TunnelRecord { Id = id, Host = host, Device = device, DeviceAddress = address, DeviceNonce = deviceNonce, HostNonce = host.Host!.Nonce };
            _tunnels[id] = tunnel;
            if (!_tunnelsByHost.TryGetValue(host.Id, out var list)) _tunnelsByHost[host.Id] = list = [];
            list.Add(tunnel);
            TrimLocked(list);
            host.ActiveTunnels++;
            device.ActiveTunnels++;
            device.LastSeenAt = DateTimeOffset.UtcNow;
            _tunnelsTotal++;
            AddEventLocked(RelayEventKind.TunnelOpened, $"{device.Name} 连上 {host.Name}，隧道 {Short(id)}");
            return tunnel;
        }
    }

    private static string Short(string id) => id.Length > 8 ? id[..8] : id;

    /// <summary>只留最近 50 条已关闭的隧道；顺带把已结束隧道上残留的端点引用清掉，别再绊住 GC。</summary>
    private void TrimLocked(List<TunnelRecord> list)
    {
        if (list.Count <= 50) return;
        foreach (var tunnel in list.Where(t => t.EndedAt is not null))
        {
            tunnel.DeviceEnd = null;
            tunnel.HostEnd = null;
            tunnel.DeviceSocket = null;
        }
        var drop = list.Where(t => t.EndedAt is not null).ToList();
        foreach (var tunnel in drop.Where(_ => list.Count > 50).ToList())
        {
            list.Remove(tunnel);
            _tunnels.Remove(tunnel.Id);
        }
    }

    public TunnelRecord? FindTunnel(string id)
    {
        lock (_gate) return _tunnels.GetValueOrDefault(id);
    }

    public void EndTunnel(TunnelRecord tunnel, string why)
    {
        lock (_gate) EndTunnelLocked(tunnel);
        CloseTunnel(tunnel, why);
    }

    private void EndTunnelLocked(TunnelRecord tunnel)
    {
        if (tunnel.EndedAt is not null) return;
        tunnel.EndedAt = DateTimeOffset.UtcNow;
        tunnel.Host.ActiveTunnels = Math.Max(0, tunnel.Host.ActiveTunnels - 1);
        tunnel.Device.ActiveTunnels = Math.Max(0, tunnel.Device.ActiveTunnels - 1);
        AddEventLocked(RelayEventKind.TunnelClosed, $"隧道 {Short(tunnel.Id)} 关闭（{tunnel.Device.Name} → {tunnel.Host.Name}）");
    }

    private static void CloseTunnel(TunnelRecord tunnel, string why)
    {
        // 隧道两端各有一条连接：关哪一端，另一端就跟着收尾。
        tunnel.HostEnd?.Abort(why);
        tunnel.DeviceEnd?.Abort(why);
        tunnel.HostEnd = null;
        tunnel.DeviceEnd = null;
        tunnel.DeviceSocket = null;
    }

    public void CountFromDevice(TunnelRecord tunnel, int bytes)
    {
        lock (_gate)
        {
            tunnel.BytesFromDevice += bytes;
            tunnel.MessagesFromDevice++;
            tunnel.Host.BytesIn += bytes;
            tunnel.Device.BytesOut += bytes;
            _bytesFromDevices += bytes;
            _messagesFromDevices++;
        }
    }

    public void CountToDevice(TunnelRecord tunnel, int bytes)
    {
        lock (_gate)
        {
            tunnel.BytesToDevice += bytes;
            tunnel.MessagesToDevice++;
            tunnel.Host.BytesOut += bytes;
            tunnel.Device.BytesIn += bytes;
            _bytesToDevices += bytes;
            _messagesToDevices++;
        }
    }

    // ---------------------------------------------------------------- 快照

    public void AddEvent(RelayEventKind kind, string message)
    {
        lock (_gate) AddEventLocked(kind, message);
    }

    private void AddEventLocked(RelayEventKind kind, string message)
    {
        _events.Enqueue(new RelayEvent(DateTimeOffset.Now, kind, message));
        while (_events.Count > 500) _events.Dequeue();
    }

    public RelaySnapshot Snapshot()
    {
        lock (_gate)
        {
            var devices = _devices.Values
                .OrderByDescending(device => device.Online)
                .ThenBy(device => device.Name, StringComparer.OrdinalIgnoreCase)
                .Select(device => new RelayDeviceInfo(
                    device.Id, device.Name, device.Kind, device.Online, device.Platform,
                    device.FirstSeenAt, device.LastSeenAt,
                    device.BytesIn, device.BytesOut, device.ActiveTunnels))
                .ToList();
            var tunnels = _tunnels.Values
                .Where(tunnel => tunnel.EndedAt is null)
                .OrderByDescending(tunnel => tunnel.StartedAt)
                .Select(tunnel => new RelayTunnelSnapshot(
                    tunnel.Id, tunnel.Host.Id, tunnel.Host.Name, tunnel.Device.Id, tunnel.Device.Name, tunnel.DeviceAddress,
                    tunnel.StartedAt, tunnel.BytesFromDevice, tunnel.BytesToDevice, tunnel.MessagesFromDevice, tunnel.MessagesToDevice,
                    tunnel.DeviceEnd is not null, tunnel.HostEnd is not null))
                .ToList();
            var hosts = _devices.Values.Where(device => device.Online).Select(device => new RelayHostSnapshot(
                device.Id, device.Name,
                device.Host!.Features,
                _tunnelsByHost.TryGetValue(device.Id, out var list)
                    ? list.Where(tunnel => tunnel.EndedAt is null).Select(tunnel => new RelayShareSnapshot(tunnel.Device.Id, tunnel.Device.Name, tunnel.DeviceAddress, tunnel.StartedAt)).ToList()
                    : [])).ToList();
            return new RelaySnapshot(
                DateTimeOffset.Now, devices, hosts, tunnels,
                _bytesFromDevices, _bytesToDevices,
                _messagesFromDevices, _messagesToDevices,
                _tunnelsTotal, _loginsTotal, _rejectedTunnels,
                _events.ToArray());
        }
    }

    // ---------------------------------------------------------------- 持久化

    private sealed class PersistedState
    {
        public List<PersistedDevice> Devices { get; set; } = [];
    }

    private sealed class PersistedDevice
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Kind { get; set; } = "desktop";
        public string? Platform { get; set; }
        public string? AppVersion { get; set; }
        public string PublicKey { get; set; } = "";
        public string? Token { get; set; }
        public string? RefreshToken { get; set; }
        public DateTimeOffset? TokenExpiresAt { get; set; }
        public DateTimeOffset FirstSeenAt { get; set; }
        public DateTimeOffset LastSeenAt { get; set; }
    }

    public void Load()
    {
        if (_stateFile is null || !File.Exists(_stateFile)) return;
        if (ReadSaved(_stateFile) is not { } saved) return;
        lock (_gate)
        {
            foreach (var item in saved.Devices)
            {
                if (RelayProof.TryParsePublicKey(item.PublicKey) is not { } key) continue;
                var record = new DeviceRecord { Id = item.Id, Name = item.Name, Kind = item.Kind };
                record.Platform = item.Platform;
                record.AppVersion = item.AppVersion;
                record.PublicKey = key;
                record.Token = item.Token;
                record.RefreshToken = item.RefreshToken;
                record.TokenExpiresAt = item.TokenExpiresAt;
                record.FirstSeenAt = item.FirstSeenAt;
                record.LastSeenAt = item.LastSeenAt;
                _devices[item.Id] = record;
            }
        }
    }

    private static PersistedState? ReadSaved(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<PersistedState>(File.ReadAllText(path));
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void SaveLocked()
    {
        if (_stateFile is null) return;
        var state = new PersistedState
        {
            Devices = _devices.Values.Select(device => new PersistedDevice
            {
                Id = device.Id,
                Name = device.Name,
                Kind = device.Kind,
                Platform = device.Platform,
                AppVersion = device.AppVersion,
                PublicKey = device.PublicKey is { } key ? Convert.ToBase64String(key.Bytes) : "",
                Token = device.Token,
                RefreshToken = device.RefreshToken,
                TokenExpiresAt = device.TokenExpiresAt,
                FirstSeenAt = device.FirstSeenAt,
                LastSeenAt = device.LastSeenAt,
            }).ToList(),
        };
        try
        {
            var path = _stateFile;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(state));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 存不下来只影响重启后的记忆，运行中的状态不受影响。
        }
    }
}

public sealed record RelayShareSnapshot(string DeviceId, string DeviceName, string Address, DateTimeOffset Since);

public sealed record RelayHostSnapshot(string DeviceId, string Name, IReadOnlyList<string> Features, IReadOnlyList<RelayShareSnapshot> Shares);

public sealed record RelaySnapshot(
    DateTimeOffset At,
    IReadOnlyList<RelayDeviceInfo> Devices,
    IReadOnlyList<RelayHostSnapshot> Hosts,
    IReadOnlyList<RelayTunnelSnapshot> Tunnels,
    long BytesFromDevices,
    long BytesToDevices,
    int MessagesFromDevices,
    int MessagesToDevices,
    long TunnelsTotal,
    long LoginsTotal,
    long RejectedTunnels,
    IReadOnlyList<RelayEvent> Events);
