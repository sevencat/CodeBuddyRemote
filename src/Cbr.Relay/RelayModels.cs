namespace Cbr.Relay;

/// <summary>中转上某个设备的当前状态，给监控界面看。</summary>
public sealed record RelayDeviceInfo(
    string Id,
    string Name,
    string Kind,
    bool Online,
    string? Platform,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt,
    long BytesIn = 0,
    long BytesOut = 0,
    int ActiveTunnels = 0);

/// <summary>一条已经建立的隧道。</summary>
public sealed record RelayTunnelSnapshot(
    string Id,
    string HostDeviceId,
    string HostName,
    string DeviceId,
    string DeviceName,
    string DeviceAddress,
    DateTimeOffset StartedAt,
    long BytesFromDevice,
    long BytesToDevice,
    int MessagesFromDevice,
    int MessagesToDevice,
    bool DeviceConnected,
    bool HostConnected);

public enum RelayEventKind
{
    ServerStarted,
    ServerStopped,
    HostOnline,
    HostOffline,
    TunnelOpened,
    TunnelClosed,
    TunnelRejected,
    LoginSucceeded,
    LoginFailed,
}

public sealed record RelayEvent(DateTimeOffset At, RelayEventKind Kind, string Message);

public sealed record RelayServerOptions
{
    /// <summary>使用的访问密钥；留空则由 <see cref="AccessKeyStore"/> 生成或沿用。</summary>
    public string? AccessKey { get; init; }

    /// <summary>重启后沿用同一把密钥与已登录设备，这样配对的接收端不必重新登录。</summary>
    public string StateDirectory { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CbrRelay");

    /// <summary>每天最多登录的设备数，防止密钥外泄后被无限占用。</summary>
    public int MaxDevices { get; init; } = 20;

    /// <summary>只放行本机与内网；公网部署（比如走隧道）时关掉它。</summary>
    public bool AllowOnlyLocalNetwork { get; init; } = true;

    /// <summary>WebSocket 单条消息的上限；端到端加密帧自身有上限，这里比它略宽。</summary>
    public int MaxMessageBytes { get; init; } = 2 * 1024 * 1024;

    /// <summary>接受 WebSocket 后，多久内必须登记（host）或带令牌连上隧道，否则断开。</summary>
    public TimeSpan SocketRegistrationTimeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>访问密钥：命令行给了就用它，否则从状态目录读，读不到就生成一把并写回。</summary>
public static class AccessKeyStore
{
    private const string FileName = "access-key.txt";

    public static string LoadOrCreate(string directory, string? preferred = null)
    {
        if (!string.IsNullOrWhiteSpace(preferred)) return preferred.Trim();
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, FileName);
        try
        {
            if (File.Exists(path))
            {
                var existing = File.ReadAllText(path).Trim();
                if (existing.Length >= 8) return existing;
            }
        }
        catch (IOException)
        {
            // 读不出来就当作没有，下面生成新的。
        }
        var generated = Generate();
        try { File.WriteAllText(path, generated); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return generated;
    }

    /// <summary>形如 <c>cbr-1f2e-9a8b-7c6d-5e4f</c> 的随机密钥，好念也好抄。</summary>
    public static string Generate()
    {
        Span<byte> bytes = stackalloc byte[8];
        System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
        var hex = Convert.ToHexStringLower(bytes);
        return $"cbr-{hex[..4]}-{hex[4..8]}-{hex[8..12]}-{hex[12..16]}";
    }
}
