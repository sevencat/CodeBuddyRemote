using System.Text.Json;
using Cbr.Security;

namespace Cbr.Desktop.Data;

/// <summary>接收端自己的配置：连哪个中转、用哪个密钥登录、这台机器的身份。</summary>
/// <remarks>
/// 和宿主用同一个思路：配置放在 <c>%LOCALAPPDATA%\CbrDesktop\settings.json</c>，私钥与刷新令牌都在里面，
/// 重启后不必再输访问密钥。命令行参数只覆盖不写回（见 <c>Program</c> 的 <c>--relay</c> / <c>--key</c>）。
/// </remarks>
public sealed class DesktopSettings
{
    /// <summary>中转的 HTTP 地址；程序内部换成 ws/wss。</summary>
    public string Relay { get; set; } = "http://127.0.0.1:49000/";

    /// <summary>中转的访问密钥；环境变量 <c>CBR_ACCESS_KEY</c> 优先于配置文件。</summary>
    public string? AccessKey { get; set; }

    /// <summary>中转设备列表里看到的名字。</summary>
    public string DeviceName { get; set; } = Environment.MachineName + " 接收端";

    /// <summary>这台计算机的 P-256 私钥（PKCS#8，base64）。第一次登录时生成并保存。</summary>
    public string? Identity { get; set; }

    /// <summary>刷新令牌：重启后不必再输访问密钥。</summary>
    public string? RefreshToken { get; set; }

    /// <summary>
    /// 要连的宿主设备 id。留空表示「找中转上唯一在线的那台计算机」；一台中转挂多台宿主时必须指定。
    /// </summary>
    public string? HostDeviceId { get; set; }

    public static string PathOf() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CbrDesktop", "settings.json");

    public static DesktopSettings Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return new DesktopSettings();
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<DesktopSettings>(json, Options) ?? new DesktopSettings();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return new DesktopSettings();
        }
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    public void Save(string path)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(path, JsonSerializer.Serialize(this, Options));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 写不下来最多是下次要重新登录，不该拦着界面起来。
        }
    }

    /// <summary>配置里没写的东西：环境变量补上。</summary>
    public void ApplyEnvironment()
    {
        if (Environment.GetEnvironmentVariable("CBR_ACCESS_KEY") is { Length: > 0 } key) AccessKey = key;
        if (Environment.GetEnvironmentVariable("CBR_RELAY") is { Length: > 0 } relay) Relay = relay;
    }

    /// <summary>取出（必要时生成）这台机器的身份。每次启动都重新导入，不跨实例共享密钥句柄。</summary>
    public DeviceIdentity OpenIdentity()
    {
        if (!string.IsNullOrWhiteSpace(Identity))
        {
            try { return DeviceIdentity.Import(Convert.FromBase64String(Identity)); }
            catch (Exception e) when (e is FormatException or System.Security.Cryptography.CryptographicException) { }
        }

        var created = DeviceIdentity.Create();
        Identity = Convert.ToBase64String(created.Export());
        return created;
    }

    /// <summary>
    /// 同一份身份再取一份。有了私钥句柄就不该重复生成：两台设备同名同时在线，中转侧会互相顶掉。
    /// </summary>
    public DeviceIdentity CloneIdentity()
    {
        if (string.IsNullOrWhiteSpace(Identity)) throw new InvalidOperationException("配置里还没有身份，先调 OpenIdentity。");
        return DeviceIdentity.Import(Convert.FromBase64String(Identity!));
    }

    /// <summary>复制一份（同一个身份）：几个 <see cref="WorkspaceStore"/> 各连各的，但对外是同一台设备。</summary>
    public DesktopSettings Clone() => new()
    {
        Relay = Relay,
        AccessKey = AccessKey,
        DeviceName = DeviceName,
        Identity = Identity,
        RefreshToken = RefreshToken,
        HostDeviceId = HostDeviceId,
    };
}
