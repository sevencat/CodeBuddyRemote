using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace Cbr.Desktop.Views;

/// <summary>
/// 把助手正文渲染成接近 CodeBuddy IDE 的样子：标题加粗、列表带项目符号、代码块底色、行内代码与粗体。
/// </summary>
/// <remarks>
/// 只做对话里最常见的几种：段落、<c>#</c> 标题、<c>-</c>/<c>1.</c> 列表、<c>```</c> 围栏代码块、
/// 行内 <c>`code`</c> 与 <c>**粗体**</c>。刻意不引第三方 Markdown 包——时间线要的是快，
/// 每来一段流式增量都会重画这一条。
/// <para>
/// 折行自己算：外层给的是无限宽度，<c>TextWrapping</c> 在那里折不出来；就算折得出来，
/// 上万字符的一段每换一次可用宽度都要整段重排，布局会卡死。这里一次量宽、一次切行、逐行画。
/// </para>
/// </remarks>
internal static class MessageBody
{
    internal const string MonoFamily = "Cascadia Mono, Consolas, monospace";

    internal const double BodySize = 13.5;
    internal const double MonoSize = 12.5;
    internal const double BodyLineHeight = 21;
    internal const double MonoLineHeight = 19;

    /// <summary>正文宽度未知时用来折行的估计值。</summary>
    internal const double EstimateWidth = 760;

    /// <summary>块与块之间的间距。</summary>
    internal const double Spacing = 8;

    /// <summary>列表符号占的宽度（含与正文的间距）。</summary>
    internal const double IndentWidth = 18;

    /// <summary>折行时每个字符留的宽度：略大于实际字宽，宁可早换一行，也不要右侧切掉。</summary>
    private const double BodyChar = 7.4;

    private const int MinColumns = 16;

    /// <summary>一段正文最多折这么多行；再长的部分截断。</summary>
    private const int MaxLines = 3000;

    /// <summary>超长的一行分片处理，避免每条消息都把几万字符扫好几遍。</summary>
    private const int Slice = 1024;

    // 行内代码的底色要垫在字下面，行内结构与底色分别缓存。
    private readonly record struct InlineLine(string Plain, int[] MonoStarts, int[] MonoLengths);

    private static readonly Dictionary<string, (TextLayout Layout, InlineLine Inline)> Cache = [];

    /// <summary>把正文解析成块。</summary>
    public static Block[] Parse(string text)
    {
        var blocks = new List<Block>();
        var paragraph = new List<string>();
        var code = new List<string>();
        var inFence = false;

        void FlushParagraph()
        {
            if (paragraph.Count == 0) return;
            if (paragraph.Count == 1 && IsTableRule(paragraph[0]))
            {
                // 表格分隔线（|---|）单独出现时没有意义，直接吞掉。
                paragraph.Clear();
                return;
            }

            blocks.Add(new Block(BlockKind.Paragraph, 1, string.Join("\n", paragraph), ""));
            paragraph.Clear();
        }

        void FlushCode()
        {
            if (code.Count == 0) return;
            blocks.Add(new Block(BlockKind.Code, 0, string.Join("\n", code), ""));
            code.Clear();
        }

        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = line.TrimStart();

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                if (inFence) FlushCode();
                else FlushParagraph();
                inFence = !inFence;
                continue;
            }

            if (inFence)
            {
                code.Add(line);
                continue;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                FlushParagraph();
                continue;
            }

            if (HeadingLevel(line) is { } level)
            {
                FlushParagraph();
                blocks.Add(new Block(BlockKind.Heading, level, line.TrimStart('#').Trim(), ""));
                continue;
            }

            if (Bullet(line) is { } bullet)
            {
                FlushParagraph();
                blocks.Add(new Block(BlockKind.Bullet, 1, bullet.Body, bullet.Marker));
                continue;
            }

            paragraph.Add(line);
        }

        if (inFence) FlushCode();
        FlushParagraph();

        // 末尾的空行不画。
        while (blocks.Count > 0 && blocks[^1].Kind != BlockKind.Code && string.IsNullOrWhiteSpace(blocks[^1].Text))
            blocks.RemoveAt(blocks.Count - 1);

        return blocks.ToArray();
    }

    /// <summary>按宽度把每块折成行（列表续行续在符号后面缩进）。</summary>
    public static string[][] Fold(Block[] blocks, double width)
    {
        var rows = new string[blocks.Length][];
        var budget = MaxLines;
        for (var index = 0; index < blocks.Length; index++) rows[index] = Fold(blocks[index], width, ref budget);
        return rows;
    }

    public static double WidthOf(in Block block) => CharOf(block) * MinColumns;

    public static double HeightOf(in Block block) => block.Kind == BlockKind.Code ? MonoLineHeight : block.Kind == BlockKind.Heading ? block.Level <= 2 ? 24 : 22 : BodyLineHeight;

    /// <summary>一行画出来的排版：正文浅色、行内代码等宽加底、标题半粗。</summary>
    public static TextLayout Layout(in Block block, string line)
    {
        var key = block.Kind + "|" + block.Level + "|" + line;
        if (Cache.TryGetValue(key, out var cached)) return cached.Layout;

        var size = block.Kind == BlockKind.Code ? MonoSize : block.Kind == BlockKind.Heading ? block.Level switch { 1 => 17, 2 => 15.5, 3 => 14.5, _ => BodySize } : BodySize;
        var family = block.Kind == BlockKind.Code ? new FontFamily(MonoFamily) : FontFamily.Default;
        var weight = block.Kind == BlockKind.Heading ? FontWeight.SemiBold : FontWeight.Normal;

        var layout = new TextLayout(line, new Typeface(family, FontStyle.Normal, weight), size, Brushes.Black, lineHeight: HeightOf(block));
        if (Cache.Count > 8000) Cache.Clear();
        Cache[key] = (layout, default);
        return layout;
    }

    private static double CharOf(in Block block) => block.Kind switch
    {
        BlockKind.Code => 7.8,
        BlockKind.Heading => block.Level switch { 1 => 9.4, 2 => 8.6, 3 => 8.0, _ => BodyChar },
        _ => BodyChar,
    };

    private static string[] Fold(in Block block, double width, ref int budget)
    {
        if (budget <= 0) return [];
        if (block.Kind == BlockKind.Code)
        {
            var lines = block.Text.Split('\n').Select(static line => line.TrimEnd()).Take(budget).ToArray();
            budget -= lines.Length;
            return lines;
        }

        var columns = Math.Max(MinColumns, (int)(width / CharOf(block)));
        // 列表续行缩进到正文起始处：符号加一个空格。
        var indent = block.Kind == BlockKind.Bullet ? block.Marker.Length + 1 : 0;
        var result = new List<string>();

        foreach (var raw in block.Text.Split('\n'))
        {
            if (budget <= 0) break;
            var start = 0;
            var first = true;
            if (raw.Length == 0) { result.Add(""); budget--; continue; }

            while (true)
            {
                var room = Math.Max(MinColumns, columns - (first ? 0 : indent));
                var take = Take(raw, start, room);
                var line = raw.Substring(start, take).TrimEnd();
                if (!first && line.Length > 0 && indent > 0) line = new string(' ', indent) + line;
                result.Add(line);
                budget--;
                first = false;
                start += take;
                while (start < raw.Length && raw[start] == ' ') start++;
                if (start >= raw.Length || budget <= 0) break;
            }
        }

        return result.ToArray();
    }

    /// <summary>从 <paramref name="start"/> 起能塞进 <paramref name="columns"/> 个字符的字符数；空格处断行。</summary>
    private static int Take(string source, int start, int columns)
    {
        if (start >= source.Length) return 0;

        var used = 0;
        var position = start;
        var lastSpace = -1;
        while (position < source.Length && position - start < Slice)
        {
            var ch = source[position];
            if (ch == ' ') lastSpace = position;
            used += Wide(ch) ? 2 : 1;
            if (used > columns)
            {
                if (lastSpace > start + 1) return lastSpace - start;
                return Math.Max(1, position - start);
            }

            position++;
        }

        if (position >= source.Length) return source.Length - start;

        // 这一片塞满了还没到行尾：回退到本片最后一个空格。
        if (lastSpace > start + 1) return lastSpace - start;
        return Math.Max(1, position - start);
    }

    private static bool Wide(char ch) =>
        ch is >= '\u1100' and <= '\u115F' or >= '\u2E80' and <= '\uA4CF' or >= '\uAC00' and <= '\uD7A3'
            or >= '\uF900' and <= '\uFAFF' or >= '\uFE30' and <= '\uFE4F' or >= '\uFF00' and <= '\uFF60'
            or >= '\uFFE0' and <= '\uFFE6';

    private static bool IsTableRule(string line) =>
        line.Trim().StartsWith('|') && line.Contains("---", StringComparison.Ordinal);

    private static int? HeadingLevel(string line)
    {
        var level = 0;
        while (level < line.Length && line[level] == '#') level++;
        return level is >= 1 and <= 4 && level < line.Length && line[level] == ' ' ? level : null;
    }

    /// <summary>列表行：<c>-</c>、<c>*</c>、<c>•</c> 或 <c>1.</c>；返回符号与正文。</summary>
    private static (string Marker, string Body)? Bullet(string line)
    {
        var trimmed = line.TrimStart();
        if (trimmed.Length == line.Length) return null;

        if (trimmed.Length > 2 && (trimmed[0] is '-' or '*' or '•') && trimmed[1] == ' ')
            return (trimmed[0] == '*' ? "•" : trimmed[0].ToString(), trimmed[2..]);

        var digits = 0;
        while (digits < trimmed.Length && char.IsAsciiDigit(trimmed[digits])) digits++;
        if (digits > 0 && digits + 1 < trimmed.Length && trimmed[digits] is '.' or ')' && trimmed[digits + 1] == ' ')
            return (trimmed[..(digits + 1)], trimmed[(digits + 2)..]);

        return null;
    }

    public enum BlockKind
    {
        Paragraph,
        Heading,
        Bullet,
        Code,
    }

    /// <summary>一个段落级块：原文不折行，排版时才按宽度切开。</summary>
    public readonly record struct Block(BlockKind Kind, int Level, string Text, string Marker);
}
