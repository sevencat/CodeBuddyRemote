using System.Diagnostics;
using System.Text.Json;

namespace Cbr.Host;

/// <summary>
/// 本机上的一个 CodeBuddy IDE 窗口：命名管道地址、这次运行的令牌、工作区目录、进程号。
/// </summary>
public sealed class IdeInstance(int pid, string socket, string token, string? cwd, DateTimeOffset updatedAt, bool alive)
{
    public int Pid { get; } = pid;
    public string Socket { get; } = socket;
    public string Token { get; } = token;

    /// <summary>工作区目录；IDE 没报就是 null。</summary>
    public string? Cwd { get; } = cwd;

    public DateTimeOffset UpdatedAt { get; } = updatedAt;

    public bool Alive { get; } = alive;

    /// <summary>页签上的名字：工作区目录名。没报 cwd 时退回进程号。</summary>
    public string WorkspaceName
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Cwd)) return $"IDE {Pid}";
            var trimmed = Cwd.TrimEnd('\\', '/');
            var slash = trimmed.LastIndexOfAny(['\\', '/']);
            return slash >= 0 && slash < trimmed.Length - 1 ? trimmed[(slash + 1)..] : trimmed;
        }
    }

    public override string ToString() => $"pid={Pid} cwd={Cwd}";
}

/// <summary>
/// 扫描本机所有 CodeBuddy IDE 实例：<c>~/.codebuddy/ide-acp/&lt;pid&gt;.json</c>。
/// 每个窗口一份，文件里是命名管道地址与本次运行的令牌。
/// </summary>
public static class IdeInstanceScanner
{
    public static string RootDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codebuddy", "ide-acp");

    private static readonly JsonDocumentOptions Options = new() { AllowTrailingCommas = true };

    /// <summary>所有实例，按最后更新时间倒序；文件损坏或 pid 已退出的会被标出来。</summary>
    public static IReadOnlyList<IdeInstance> Scan()
    {
        var found = new List<IdeInstance>();

        if (!Directory.Exists(RootDirectory)) return found;

        foreach (var file in Directory.EnumerateFiles(RootDirectory, "*.json"))
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(file), Options);
                var root = document.RootElement;

                if (!root.TryGetProperty("socket", out var socket) || socket.ValueKind != JsonValueKind.String) continue;
                if (!root.TryGetProperty("token", out var token) || token.ValueKind != JsonValueKind.String) continue;

                var socketText = socket.GetString();
                var tokenText = token.GetString();
                if (string.IsNullOrWhiteSpace(socketText) || string.IsNullOrWhiteSpace(tokenText)) continue;

                var pid = root.TryGetProperty("pid", out var pidNode) && pidNode.TryGetInt32(out var parsedPid) ? parsedPid : 0;
                var cwd = root.TryGetProperty("cwd", out var cwdNode) && cwdNode.ValueKind == JsonValueKind.String ? cwdNode.GetString() : null;
                var updated = root.TryGetProperty("updatedAt", out var updatedNode) && updatedNode.TryGetInt64(out var millis)
                    ? DateTimeOffset.FromUnixTimeMilliseconds(millis)
                    : File.GetLastWriteTimeUtc(file);

                found.Add(new IdeInstance(pid, socketText, tokenText, cwd, updated, IsAlive(pid)));
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
            {
                // 损坏或正在写的文件，跳过。
            }
        }

        return [.. found.OrderByDescending(instance => instance.UpdatedAt)];
    }

    /// <summary>同一个工作区可能有旧进程的残留：按 cwd 取存活的最新一个。</summary>
    public static IReadOnlyList<IdeInstance> ScanAlive() =>
        [.. Scan().Where(instance => instance.Alive)
            .GroupBy(instance => (instance.Cwd ?? $"#pid{instance.Pid}").ToLowerInvariant())
            .Select(group => group.First())];

    public static bool IsAlive(int pid)
    {
        if (pid <= 0) return false;

        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            // 进程已经没了（ArgumentException）；或者是别的用户的进程，宿主无权问它是否退出（Win32Exception 5）。
            // 后者不能当成「活着」也不能当成「死了」——老实返回 false，下一轮扫描再看。
            return false;
        }
    }
}
