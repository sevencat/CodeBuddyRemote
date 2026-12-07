using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Cbr.Desktop.Views;

/// <summary>一段正文的控件：一次排好，宽度变了只重新折行、换文本，控件结构不动。</summary>
/// <remarks>
/// 自己实现 <see cref="MeasureOverride"/>，不往 <c>Children</c> 里放东西——交给面板排的话会先问无限宽
/// （这时折不了行），再按新宽度重排，等于每条都折两遍。
/// <para>
/// 可用宽度是无限的时候，看父级链上第一个有限宽的祖先；都没有（探针里的临时窗口）就用估计宽度。
/// 被放进滚动区横向拉伸时（Stretch 会直接给排好的宽），父级宽度不会变，所以另外收 <see cref="SizeChanged"/>。
/// </para>
/// </remarks>
internal sealed class MessageBodyView : Control
{
    private readonly MessageBody.Block[] _blocks;

    /// <summary>折行之前的原文（探针与界面测试校对画出来的那段字用）。</summary>
    public string Text { get; }

    /// <summary>每块折出来的行：<c>[块][行]</c>。</summary>
    private string[][] _rows = [];

    private double _width;

    public MessageBodyView(string text)
    {
        Text = text;
        _blocks = MessageBody.Parse(text);
        SizeChanged += (_, _) => Refresh(Bounds.Width);
    }

    /// <summary>已经折出来的行数（探针用）。</summary>
    public int RowCount => _rows.Sum(static rows => rows.Length);

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = WidthFor(availableSize.Width);
        Refresh(width);
        _width = width;

        var height = 0.0;
        for (var index = 0; index < _rows.Length; index++)
        {
            height += _rows[index].Length * MessageBody.HeightOf(_blocks[index]);
            if (index + 1 < _rows.Length) height += MessageBody.Spacing;
        }

        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (finalSize.Width > 0 && Math.Abs(finalSize.Width - _width) > 1)
        {
            _width = finalSize.Width;
            Refresh(_width);
        }

        return finalSize;
    }

    public override void Render(DrawingContext context)
    {
        var top = 0.0;
        for (var index = 0; index < _rows.Length; index++)
        {
            var block = _blocks[index];
            var lines = _rows[index];
            var lineHeight = MessageBody.HeightOf(block);

            // 代码块先垫底色。
            if (block.Kind == MessageBody.BlockKind.Code)
            {
                context.FillRectangle(new SolidColorBrush(Color.Parse("#F5F6F8")),
                    new Rect(-8, top - 4, Math.Max(_width, 40) + 16, lines.Length * lineHeight + 8));
            }

            var indent = block.Kind == MessageBody.BlockKind.Bullet && block.Marker.Length > 0 ? block.Marker + " " : "";
            if (indent.Length > 0)
            {
                MessageBody.Layout(block with { Marker = "" }, indent).Draw(context, new Point(0, top));
            }

            for (var line = 0; line < lines.Length; line++)
            {
                var y = top + line * lineHeight;
                if (y > Bounds.Height) return;

                var text = MessageBody.Layout(block, lines[line]);
                text.Draw(context, new Point(indent.Length > 0 ? MessageBody.IndentWidth : 0, y));
            }

            top += lines.Length * lineHeight;
            if (index + 1 < _rows.Length) top += MessageBody.Spacing;
        }
    }

    /// <summary>正文宽度；行首缩进留出符号的位置。</summary>
    private void Refresh(double width)
    {
        if (width <= 0) width = MessageBody.EstimateWidth;
        if (Math.Abs(width - _width) < 1 && _rows.Length == _blocks.Length) return;
        _rows = MessageBody.Fold(_blocks, width - MessageBody.IndentWidth);
    }

    private double WidthFor(double available)
    {
        if (double.IsFinite(available) && available > 0) return available;
        if (Bounds.Width > 0) return Bounds.Width;

        for (var parent = Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is Visual visual && visual.Bounds.Width > 0) return visual.Bounds.Width;
        }

        return MessageBody.EstimateWidth;
    }
}
