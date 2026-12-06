using System.Text;
using System.Text.Json.Nodes;

namespace Cbr.Desktop.Formatting;

/// <summary>
/// 把工具调用压成一行能读的摘要。
/// </summary>
/// <remarks>
/// 规则沿用旧桌面端（ref/MessageParts.cs）里验证过的做法：
/// <list type="bullet">
///   <item>正文原样保留，工具调用压成一行，参数一律不铺开；</item>
///   <item>认不出来的工具只显示名字，绝不到参数里翻找；</item>
///   <item>失败的调用加「（失败）」，别让人误以为成功了。</item>
/// </list>
/// 原来的做法是把工具参数原样倒出来，结果满屏 <c>file_path: … limit: 30 offset: 395</c> 这种噪音。
/// </remarks>
public static class ToolSummary
{
    /// <summary>路径显示的上限，超过就压成「开头…文件名」。</summary>
    private const int MaxPath = 46;

    /// <summary>单行摘要里其它字段（搜索词、命令）的上限。</summary>
    private const int MaxDetail = 44;

    public static string Describe(string name, JsonObject? args, string status)
    {
        args ??= [];
        var line = name switch
        {
            "Read" or "read" => ReadLine(args),
            "Edit" or "edit" or "MultiEdit" => EditLine(args),
            "Write" or "write" => WriteLine(args),
            "Grep" or "grep" or "Search" => SearchLine("搜索", args),
            "Glob" or "glob" => SearchLine("查找", args),
            "PowerShell" or "Bash" or "Shell" or "RunCommand" => RunLine(args),
            "TaskOutput" => "等待任务 " + Detail(Text(args["task_id"])),
            "TaskCreate" => "新建任务",
            "TaskUpdate" => "更新任务",
            "TaskList" => "查看任务",
            "TaskStop" => "停止任务",
            "Agent" => "子任务 " + Detail(Text(args["description"])),
            "BrowserNavigate" => "打开 " + Detail(Text(args["url"])),
            "BrowserSnapshot" => "查看页面",
            "BrowserClick" => "点击元素",
            "BrowserType" => "输入文本",
            "BrowserFill" => "填写表单",
            "BrowserScroll" => "滚动页面",
            "BrowserConsole" => "读取控制台",
            "BrowserNetwork" => "查看网络",
            "BrowserTakeScreenshot" => "截图",
            "BrowserPressKey" => "按键",
            "BrowserHistory" => "页面前进/后退",
            "BrowserTabs" => "切换标签页",
            "BrowserSelectOption" => "选择选项",
            "BrowserDrag" => "拖拽元素",
            "BrowserPaste" => "粘贴文本",
            "WebFetch" => "抓取 " + Detail(Text(args["url"])),
            "WebSearch" => "搜索 " + Detail(Text(args["query"])),
            "ReadLints" => LintLine(args),
            "Skill" => "技能 " + Detail(Text(args["skill"])),
            "AskUserQuestion" => "向你提问",
            _ => name
        };

        if (string.IsNullOrWhiteSpace(line)) line = name;

        if (status is "failed" or "error" or "rejected") line += "（失败）";
        else if (status is "cancelled" or "canceled") line += "（已取消）";
        else if (status is "pending" or "running") line += "…";

        // 摘要必须是一行：路径或命令里若带换行，会把整个列表撑乱。
        return OneLine(line);
    }

    private static string OneLine(string text) =>
        string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));

    private static string ReadLine(JsonObject args)
    {
        var path = ShortenPath(Text(args["file_path"]).Length > 0 ? Text(args["file_path"]) : Text(args["path"]));
        if (path.Length == 0) return "已读取";

        var offset = Number(args["offset"]);
        var limit = Number(args["limit"]);

        if (offset is { } start && limit is { } count && count > 0)
        {
            return $"已读取 {path}  L{start}-{start + count - 1}";
        }

        return offset is { } only ? $"已读取 {path}  L{only}+" : $"已读取 {path}";
    }

    private static string EditLine(JsonObject args)
    {
        var path = ShortenPath(Text(args["file_path"]).Length > 0 ? Text(args["file_path"]) : Text(args["path"]));
        if (path.Length == 0) return "编辑";

        var added = LineCount(Text(args["new_string"]));
        var removed = LineCount(Text(args["old_string"]));

        return added == 0 && removed == 0 ? $"编辑 {path}" : $"编辑 {path}  +{added} -{removed}";
    }

    private static string WriteLine(JsonObject args)
    {
        var path = ShortenPath(Text(args["file_path"]).Length > 0 ? Text(args["file_path"]) : Text(args["path"]));
        if (path.Length == 0) return "写入";

        var added = LineCount(Text(args["content"]));
        return added == 0 ? $"写入 {path}" : $"写入 {path}  +{added}";
    }

    private static string SearchLine(string verb, JsonObject args)
    {
        var pattern = Detail(Text(args["pattern"]));
        var where = ShortenPath(Text(args["path"]));

        if (pattern.Length == 0) return where.Length == 0 ? verb : $"{verb} {where}";
        return where.Length == 0 ? $"{verb} {pattern}" : $"{verb} {pattern}  ({where})";
    }

    private static string RunLine(JsonObject args)
    {
        var command = Text(args["command"]);

        if (string.IsNullOrWhiteSpace(command) && args["command"] is JsonArray steps)
        {
            command = steps.Count > 0 ? Text(steps[0]) : "";
        }

        // 多行命令只取第一行：完整脚本没有任何阅读价值。
        var first = command.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";

        if (first.Length == 0) return "运行命令";

        // 这个项目里的命令常带一串编码样板，截断后会只剩样板，把真正的命令挤掉。
        var meaningful = string.Join(';', first
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .SkipWhile(segment =>
                segment.Contains("OutputEncoding", StringComparison.OrdinalIgnoreCase)
                || segment.Contains("BD_OUTPUT_ENCODING", StringComparison.OrdinalIgnoreCase)
                || segment.StartsWith("chcp", StringComparison.OrdinalIgnoreCase)));

        if (meaningful.Length == 0) meaningful = first;

        return "运行 " + Detail(meaningful);
    }

    private static string LintLine(JsonObject args)
    {
        var path = ShortenPath(Text(args["path"]).Length > 0 ? Text(args["path"]) : Text(args["file_path"]));
        return path.Length == 0 ? "检查诊断" : $"检查诊断 {path}";
    }

    private static string Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    private static double? Number(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<double>(out var number)) return number;
        return null;
    }

    private static int LineCount(string? text) =>
        string.IsNullOrEmpty(text) ? 0 : text.Count(c => c == '\n') + 1;

    /// <summary>路径太长就压成「开头…文件名」，保留能认出是哪个文件的尾部。</summary>
    private static string ShortenPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";

        var trimmed = path.Trim().Replace('/', '\\');

        if (trimmed.Length <= MaxPath) return trimmed;

        var file = trimmed[(trimmed.LastIndexOf('\\') + 1)..];
        var head = MaxPath - file.Length - 2;

        return head > 4 ? $"{trimmed[..head]}…{file}" : "…" + file;
    }

    /// <summary>搜索词、命令之类：单行、去空白、超长截断。</summary>
    private static string Detail(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";

        var flat = string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));
        return flat.Length <= MaxDetail ? flat : flat[..MaxDetail] + "…";
    }

    /// <summary>把一条会话的正文摊平，用于复制与自检。</summary>
    public static string Flatten(IEnumerable<Cbr.Desktop.Models.TimelineItem> items)
    {
        var builder = new StringBuilder();
        foreach (var item in items)
        {
            foreach (var part in item.Parts)
            {
                if (builder.Length > 0) builder.Append('\n');
                builder.Append(part switch
                {
                    Cbr.Desktop.Models.TextPart text => text.Text,
                    Cbr.Desktop.Models.ToolCallPart tool => Describe(tool.Tool.Name, tool.Tool.Args, tool.Tool.Status),
                    _ => "",
                });
            }
        }

        return builder.ToString();
    }
}
