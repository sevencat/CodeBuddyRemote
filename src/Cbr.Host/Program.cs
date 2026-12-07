using Cbr.Host;

// 转发客户端：把本机 CodeBuddy IDE 的会话经中转发布给远程的接收端。
// 用法：cbr-host [--config <path>] [--relay <url>] [--key <access key>] [--name <device name>]

string? configPath = null;
string? relay = null;
string? key = null;
string? name = null;

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--config" or "-c" when i + 1 < args.Length: configPath = args[++i]; break;
        case "--relay" or "-r" when i + 1 < args.Length: relay = args[++i]; break;
        case "--key" or "-k" when i + 1 < args.Length: key = args[++i]; break;
        case "--name" or "-n" when i + 1 < args.Length: name = args[++i]; break;
        case "--help" or "-h":
            Console.WriteLine("""
                cbr-host — CodeBuddy IDE 转发客户端

                --config, -c <path>   配置文件路径（默认 %LOCALAPPDATA%\CbrHost\settings.json）
                --relay,  -r <url>    中转地址（默认 http://127.0.0.1:49000/）
                --key,    -k <key>    中转访问密钥（也可用环境变量 CBR_ACCESS_KEY）
                --name,   -n <name>   监控界面上显示的设备名（默认计算机名）
                --help,   -h          显示这段说明
                """);
            return 0;
    }
}

var settingsPath = HostSettings.PathOf(configPath);
var settings = HostSettings.Load(settingsPath);
settings.ApplyEnvironment();
if (relay is not null) settings.Relay = relay;
if (key is not null) settings.AccessKey = key;
if (name is not null) settings.DeviceName = name;
settings.Save(settingsPath);

using var stopping = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stopping.Cancel();
};

await using var hub = new HostHub(settings, settingsPath, new Uri(settings.Relay));
try
{
    await hub.RunAsync(stopping.Token);
}
catch (OperationCanceledException)
{
}
catch (Exception e)
{
    // 宿主是常驻进程：主循环意外抛了也要留下原因，再以非零退出让上层（探针、任务计划）看得出区别。
    Log.Info($"宿主主循环异常退出：{e}");
    return 1;
}

Log.Info("已退出");
return 0;
