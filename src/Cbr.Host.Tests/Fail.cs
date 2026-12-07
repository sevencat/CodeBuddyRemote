using System.Collections.Concurrent;

namespace Cbr.Host.Tests;

/// <summary>
/// 给“看不出来卡在哪”的路径留一条外面的口子：xunit 会把测试进程里的控制台输出吞掉，
/// 所以出了事由这里把失败信息和记号（此刻之前的轨迹）追加进一个日志文件，跑完直接看文件。
/// </summary>
/// <remarks>
/// 写哪儿由环境变量 <c>CBR_TRACE</c> 决定（文件路径）；<c>CBR_TRACE=1</c> 就用临时目录里的
/// <c>cbr-host-tests.trace.log</c>。不设就什么都不做。
/// </remarks>
internal static class Fail
{
    private static readonly ConcurrentQueue<string> Marks = new();

    /// <summary>轨迹文件；没开就是 null。</summary>
    private static readonly string? Target = Resolve();

    private static string? Resolve()
    {
        var target = Environment.GetEnvironmentVariable("CBR_TRACE");
        Sync = Environment.GetEnvironmentVariable("CBR_TRACE_SYNC") == "1";
        if (string.IsNullOrEmpty(target))
        {
            try { target = File.ReadAllText(Path.Combine(Path.GetTempPath(), "cbr-trace.txt")).Trim(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        if (string.IsNullOrEmpty(target)) return null;
        return target == "1" ? Path.Combine(Path.GetTempPath(), "cbr-host-tests.trace.log") : target;
    }

    /// <summary>每记一条就直接写盘（排查“卡在哪儿”时用，卡死也能看到最后一步）。</summary>
    private static bool Sync { get; set; }

    /// <summary>记一条发生过的事。</summary>
    public static void Mark(string what)
    {
        if (Marks.Count > 5000) return;
        Marks.Enqueue(what);
        Write($"{DateTimeOffset.Now:HH:mm:ss.fff} {what}\n");
    }

    /// <summary>把失败信息和此刻之前的轨迹写进日志文件。</summary>
    public static Task ReportAsync(string what)
    {
        Write($"{DateTimeOffset.Now:HH:mm:ss.fff} 失败：{what}\n轨迹：\n  " + string.Join("\n  ", Marks) + "\n\n");
        return Task.CompletedTask;
    }

    private static void Write(string text)
    {
        if (Target is null) return;
        try { File.AppendAllText(Target, text); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
