using System.Diagnostics;
using Cbr.Protocol;
using Cbr.Relay;
using Cbr.Security;
using Cbr.Transport;

namespace Cbr.Desktop.Data;

/// <summary>连不上原因里，界面要单独处理的几种。</summary>
public enum HostLinkFailure
{
    /// <summary>配置不全、中转上找不到宿主这类，重试也没用。</summary>
    Fatal,

    /// <summary>中转上没有宿主在线：等宿主上线，隔一会儿再试。</summary>
    HostOffline,

    /// <summary>网络或安全通道一时断了：隔一会儿再试。</summary>
    Transient,
}

public sealed class HostLinkException(HostLinkFailure failure, string message, Exception? inner = null) : Exception(message, inner)
{
    public HostLinkFailure Failure { get; } = failure;

    public bool Retryable => Failure is HostLinkFailure.HostOffline or HostLinkFailure.Transient;
}

/// <summary>连上宿主的一条通道；换掉它就能在本进程里接一台假宿主（界面测试用）。</summary>
internal interface IHostLinkFactory
{
    /// <summary>开一条到宿主的连接：握手、hello 协商都做完才返回。</summary>
    Task<RemoteConnection> ConnectAsync(DesktopSettings settings, Uri relay, DeviceIdentity identity, CancellationToken cancellationToken);
}

/// <summary>默认实现：走中转去连真宿主。</summary>
internal sealed class HostConnectionFactory : IHostLinkFactory
{
    public static HostConnectionFactory Default { get; } = new();

    public async Task<RemoteConnection> ConnectAsync(DesktopSettings settings, Uri relay, DeviceIdentity identity, CancellationToken cancellationToken)
    {
        var (connection, _) = await HostConnection.ConnectAsync(settings, relay, identity, cancellationToken).ConfigureAwait(false);
        return connection;
    }
}

/// <summary>
/// 一条到宿主的安全通道：登录中转 → 在设备列表里找到宿主 → 开隧道 → 安全通道握手 → hello 协商。
/// </summary>
/// <remarks>
/// 这里只管「连上」，重连与断线回调由 <see cref="HostSession"/> 负责。
/// 宿主 id 是中转上那台计算机的设备 id，也就是宿主配置里自己身份的公钥摘要；中转只做搬运，
/// 真正证明对方是宿主的是隧道握手（与宿主一侧的 <c>PeerExpectation</c> 对称）。
/// </remarks>
internal static class HostConnection
{
    /// <summary>hello 里要声明的功能：握手后宿主才肯转发 <c>conversation/*</c>。</summary>
    private static readonly string[] ClientFeatures =
    [
        SessionMethods.ProjectList,
        SessionMethods.ConversationList,
        SessionMethods.ConversationAttach,
        SessionMethods.PromptSubmit,
        SessionMethods.PromptCancel,
    ];

    public static async Task<(RemoteConnection Connection, HelloMessage Hello)> ConnectAsync(
        DesktopSettings settings, Uri relay, DeviceIdentity identity, CancellationToken cancellationToken)
    {
        var deviceName = string.IsNullOrWhiteSpace(settings.DeviceName) ? Environment.MachineName + " 接收端" : settings.DeviceName;

        string accessToken;
        if (!string.IsNullOrEmpty(settings.RefreshToken))
        {
            using var refresher = new RelayClient(identity, relay);
            var refreshed = await refresher.RefreshAsync(settings.RefreshToken, cancellationToken).ConfigureAwait(false);
            if (refreshed is not null)
            {
                settings.RefreshToken = refreshed.RefreshToken;
                accessToken = refreshed.AccessToken;
            }
            else
            {
                settings.RefreshToken = null;
                accessToken = await LoginAsync(identity, relay, settings, deviceName, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            accessToken = await LoginAsync(identity, relay, settings, deviceName, cancellationToken).ConfigureAwait(false);
        }

        using var client = new RelayClient(identity, relay, accessToken);
        var hostDeviceId = await FindHostAsync(client, settings, cancellationToken).ConfigureAwait(false);

        IMessageTransport transport;
        try
        {
            transport = await client.OpenTunnelAsync(hostDeviceId, cancellationToken).ConfigureAwait(false);
        }
        catch (RelayException e) when (e.Message.Contains("不在线", StringComparison.Ordinal) || e.Message.Contains("offline", StringComparison.OrdinalIgnoreCase))
        {
            throw new HostLinkException(HostLinkFailure.HostOffline, $"宿主 {Short(hostDeviceId)} 不在线。", e);
        }
        catch (RelayException e)
        {
            throw new HostLinkException(HostLinkFailure.Transient, e.Message, e);
        }

        SecureChannel channel;
        try
        {
            channel = await SecureChannel.ConnectAsync(transport, identity, new DeviceDescription(deviceName, DeviceKind.Desktop), PeerExpectation.AnyForPairing, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            await transport.DisposeAsync().ConfigureAwait(false);
            throw e switch
            {
                HandshakeException => new HostLinkException(HostLinkFailure.Transient, $"和宿主的安全通道没握上手：{e.Message}", e),
                IOException => new HostLinkException(HostLinkFailure.Transient, $"隧道在握手时断了：{e.Message}", e),
                _ => new HostLinkException(HostLinkFailure.Transient, $"隧道打不开：{e.Message}", e),
            };
        }

        var connection = new RemoteConnection(channel);
        connection.Start();
        try
        {
            var hello = await RemoteHello.SendAsync(connection, new HelloMessage
            {
                AppVersion = typeof(HostConnection).Assembly.GetName().Version?.ToString(3) ?? "0",
                Capabilities = [.. ClientFeatures],
                // 不带这一项只能发 1MB，attach 一个长会话就会报 too large。
                Transport = TransportNegotiation.CreateDefault(),
            }, cancellationToken).ConfigureAwait(false);

            if (!hello.Capabilities.Contains("sessions/1"))
                throw new HostLinkException(HostLinkFailure.Fatal, "对面的宿主版本太旧，不支持会话转发。");

            return (connection, hello);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<string> LoginAsync(DeviceIdentity identity, Uri relay, DesktopSettings settings, string deviceName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(settings.AccessKey))
            throw new HostLinkException(HostLinkFailure.Fatal, "还没有配置中转访问密钥（配置文件里的 AccessKey，或环境变量 CBR_ACCESS_KEY）。");

        try
        {
            using var login = new RelayClient(identity, relay);
            var credentials = await login.LoginWithAccessKeyAsync(settings.AccessKey.Trim(), deviceName, "desktop", cancellationToken).ConfigureAwait(false);
            settings.RefreshToken = credentials.RefreshToken;
            return credentials.AccessToken;
        }
        catch (RelayException e)
        {
            throw new HostLinkException(HostLinkFailure.Fatal, e.Message, e);
        }
    }

    /// <summary>
    /// 找要连的宿主：配置里写了 id 就用它；没写就取中转上在线的、不是本机的第一台。
    /// 中转的设备列表只包含同一个访问密钥登录过的设备，所以这里看到的都是自己家的机器。
    /// </summary>
    private static async Task<string> FindHostAsync(RelayClient client, DesktopSettings settings, CancellationToken cancellationToken)
    {
        IReadOnlyList<RelayDevice> devices;
        try
        {
            devices = await client.GetDevicesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (RelayException e)
        {
            throw new HostLinkException(HostLinkFailure.Transient, $"读不到中转的设备列表：{e.Message}", e);
        }

        IReadOnlyList<RelayDevice> candidates = [.. devices.Where(device => !device.Current)];

        if (!string.IsNullOrWhiteSpace(settings.HostDeviceId))
        {
            var wanted = candidates.FirstOrDefault(device => string.Equals(device.Id, settings.HostDeviceId, StringComparison.Ordinal));
            if (wanted is null)
                throw new HostLinkException(HostLinkFailure.Fatal, $"中转上没有配置的宿主 {Short(settings.HostDeviceId)}，请检查 HostDeviceId。");
            if (!wanted.Online)
                throw new HostLinkException(HostLinkFailure.HostOffline, $"宿主「{wanted.Name}」不在线。");
            return wanted.Id;
        }

        var online = candidates.FirstOrDefault(device => device.Online);
        if (online is not null) return online.Id;

        if (candidates.Count > 1)
            throw new HostLinkException(HostLinkFailure.Fatal,
                $"中转上有多台计算机（{string.Join("、", candidates.Select(d => d.Name))}），请在配置里写上 HostDeviceId 指定连哪台。");

        var only = candidates.FirstOrDefault();
        throw new HostLinkException(HostLinkFailure.HostOffline, only is null ? "中转上还没有计算机登记过。" : $"宿主「{only.Name}」不在线。");
    }

    internal static void AssertValidRelay(Uri relay)
    {
        if (relay.Scheme is not ("http" or "https"))
            throw new HostLinkException(HostLinkFailure.Fatal, $"中转地址要以 http:// 或 https:// 开头：{relay}");
    }

    private static string Short(string id) => id.Length <= 12 ? id : id[..12];

    /// <summary>诊断用：当前时刻。</summary>
    internal static string Now() => DateTimeOffset.Now.ToString("HH:mm:ss");
}
