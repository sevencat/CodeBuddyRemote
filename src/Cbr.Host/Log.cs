using System.Text;

namespace Cbr.Host;

/// <summary>
/// 控制台日志。宿主是后台进程，出问题只能看这里，所以每条都带时间与来源。
/// </summary>
public static class Log
{
    private static readonly object Gate = new();
    private static readonly StreamWriter? File;

    static Log()
    {
        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CbrHost");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "cbr-host.log");
            // 每次启动换一份，避免无限增长；上一次留着，重启前的现场还查得到。
            if (System.IO.File.Exists(path))
            {
                var previous = path + ".1";
                System.IO.File.Delete(previous);
                System.IO.File.Move(path, previous);
            }
            File = new StreamWriter(path, append: false, new UTF8Encoding(false)) { AutoFlush = true };
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            File = null;
        }
    }

    public static void Info(string message) => Write("info", message);

    public static void Error(string message) => Write("error", message);

    private static void Write(string level, string message)
    {
        var line = $"{DateTimeOffset.Now:HH:mm:ss.fff} {level,-5} {message}";
        lock (Gate)
        {
            Console.WriteLine(line);
            try { File?.WriteLine(line); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        }
    }
}
