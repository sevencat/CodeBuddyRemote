using System.Text.Json;

namespace Cbr.Host;

/// <summary>宿主自己的配置：连哪个中转、用哪个密钥登录、设备名。</summary>
public sealed class HostSettings
{
    /// <summary>中转的 HTTP 地址；程序内部换成 ws/wss。</summary>
    public string Relay { get; set; } = "http://127.0.0.1:49000/";

    /// <summary>中转的访问密钥；环境变量 <c>CBR_ACCESS_KEY</c> 优先。</summary>
    public string? AccessKey { get; set; }

    /// <summary>监控界面上显示的名字。</summary>
    public string DeviceName { get; set; } = Environment.MachineName;

    /// <summary>这台计算机的 P-256 私钥（PKCS#8，base64）。登录中转与安全通道都用它。</summary>
    public string? Identity { get; set; }

    /// <summary>刷新令牌：重启后不必再输访问密钥。</summary>
    public string? RefreshToken { get; set; }

    /// <summary>
    /// 自动把新出现的 IDE 窗口发布出去，一台机器可以发布多个。关掉后只发布启动时活着的那些。
    /// </summary>
    public bool AutoDiscover { get; set; } = true;

    public static string PathOf(string? explicitPath) =>
        explicitPath ?? System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CbrHost", "settings.json");

    /// <summary>读配置；没有就返回默认值（不写盘）。</summary>
    public static HostSettings Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return new HostSettings();
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<HostSettings>(json, Options) ?? new HostSettings();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Error($"配置文件读不了（{path}）：{e.Message}");
            return new HostSettings();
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
            var directory = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(path, JsonSerializer.Serialize(this, Options));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Error($"配置写不了（{path}）：{e.Message}");
        }
    }

    /// <summary>配置里没写的东西：环境变量补上。</summary>
    public void ApplyEnvironment()
    {
        if (Environment.GetEnvironmentVariable("CBR_ACCESS_KEY") is { Length: > 0 } key) AccessKey = key;
        if (Environment.GetEnvironmentVariable("CBR_RELAY") is { Length: > 0 } relay) Relay = relay;
    }
}
