using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Cbr.Desktop.Formatting;
using Cbr.Desktop.Models;

namespace Cbr.Desktop.Views;

/// <summary>
/// 一个会话的对话时间线：用户消息在右、助手消息在左，工具调用压成一行小卡片。
/// </summary>
/// <remarks>
/// 仿 CodeBuddy IDE 的会话外观：没有气泡边框堆叠，靠留白、颜色和一行摘要区分角色。
/// 消息按 id 原地更新：流式输出会反复刷新同一条，所以只重建内容变了的那条，其余控件原样保留
/// （整表重绘在长会话里会让滚动位置和输入焦点都跟着抖）。
/// </remarks>
public sealed class SessionTimelineView : UserControl
{
    private readonly ScrollViewer _scroll = new()
    {
        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        Padding = new Thickness(0),
    };

    private readonly StackPanel _messages = new()
    {
        Spacing = 18,
        Margin = new Thickness(0, 18, 0, 28),
    };

    private readonly TextBlock _empty = new()
    {
        Text = "这个会话还没有消息。",
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Opacity = 0.55,
        FontSize = 13,
    };

    /// <summary>已经画出来的每条：控件与它上次渲染用的快照（快照没变就不重画）。</summary>
    private readonly Dictionary<string, (Control View, string Signature)> _rendered = [];

    private SessionModel? _session;
    private bool _stickToBottom = true;
    private bool _pending;
    private bool _scheduled;

    /// <summary>滚到顶了：该往回要一页更早的消息。要不要真去要由上层决定（见 <c>WorkspaceStore.CanLoadOlder</c>）。</summary>
    public event EventHandler? LoadOlderRequested;

    public SessionTimelineView()
    {
        // 让消息区居中到可读宽度，窗口再宽也不会一行拉得太长。
        var centered = new Border
        {
            MaxWidth = 940,
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = _messages,
        };

        var host = new Grid
        {
            Children = { _scroll, _empty },
        };

        _scroll.Content = centered;
        _scroll.ScrollChanged += (_, _) =>
        {
            _stickToBottom = _scroll.Offset.Y >= Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height - 48);

            // 贴顶就往前翻：一页插进来之后 Extent 变高、Offset 不变，接着滚还能继续往上翻。
            if (_scroll.Offset.Y <= 24) LoadOlderRequested?.Invoke(this, EventArgs.Empty);
        };

        Content = host;
    }

    public void Show(SessionModel? session)
    {
        if (ReferenceEquals(_session, session)) return;

        if (_session is not null) _session.Changed -= OnSessionChanged;

        _session = session;
        _rendered.Clear();
        _messages.Children.Clear();

        if (_session is null)
        {
            _empty.IsVisible = true;
            return;
        }

        _session.Changed += OnSessionChanged;
        Sync();
        _empty.IsVisible = _session.Items.Count == 0;
        _stickToBottom = true;
    }

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        // 一次通知可能来自一整批修改（快照、增量里的多条 op），不逐条重画：先记下，攒到这一轮结束再说。
        _pending = true;
        if (_scheduled) return;
        _scheduled = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(Flush, Avalonia.Threading.DispatcherPriority.Background);
    }

    private void Flush()
    {
        _scheduled = false;
        if (!_pending) return;
        _pending = false;

        Sync();
        _empty.IsVisible = _session?.Items.Count == 0;
        if (_stickToBottom) ScrollToBottomSoon();
    }

    /// <summary>按模型对齐控件：没变的留着、内容变了的就地换掉、消失的删掉。</summary>
    private void Sync()
    {
        if (_session is null) return;

        var live = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < _session.Items.Count; index++)
        {
            var item = _session.Items[index];
            live.Add(item.Id);

            var signature = SignatureOf(item);
            if (_rendered.TryGetValue(item.Id, out var known) && known.Signature == signature)
            {
                if (index < _messages.Children.Count && ReferenceEquals(_messages.Children[index], known.View)) continue;
                if (_messages.Children.Remove(known.View)) _messages.Children.Insert(index, known.View);
                continue;
            }

            var view = BuildItem(item);
            if (_rendered.TryGetValue(item.Id, out var stale)) _messages.Children.Remove(stale.View);
            var at = index <= _messages.Children.Count ? index : _messages.Children.Count;
            _messages.Children.Insert(at, view);
            _rendered[item.Id] = (view, signature);
        }

        foreach (var gone in _rendered.Keys.Where(id => !live.Contains(id)).ToList())
        {
            _messages.Children.Remove(_rendered[gone].View);
            _rendered.Remove(gone);
        }
    }

    /// <summary>一条消息画出来依靠的全部内容；变了才重画。</summary>
    private static string SignatureOf(TimelineItem item)
    {
        if (item.IsDivider) return "1|" + item.DividerText;

        var builder = new System.Text.StringBuilder();
        builder.Append(item.Streaming ? '!' : '.');
        foreach (var part in item.Parts)
        {
            switch (part)
            {
                case TextPart textPart:
                    builder.Append('\u0001').Append(textPart.Text);
                    break;

                case ToolCallPart tool:
                    builder.Append('\u0002')
                        .Append(tool.Tool.Id).Append('\u0003')
                        .Append(tool.Tool.Name).Append('\u0003')
                        .Append(tool.Tool.Status).Append('\u0003')
                        .Append(tool.Tool.Args?.ToJsonString() ?? "");
                    break;
            }
        }

        return builder.ToString();
    }

    private Control BuildItem(TimelineItem item)
    {
        if (item.IsDivider)
        {
            return new Grid
            {
                Margin = new Thickness(24, 4, 24, 0),
                ColumnDefinitions = new ColumnDefinitions("*,Auto,*"),
                Children =
                {
                    new Border { Height = 1, Background = Brush("#DDE0E5"), VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock
                    {
                        Text = item.DividerText,
                        FontSize = 11,
                        Opacity = 0.6,
                        Margin = new Thickness(10, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                    new Border { Height = 1, Background = Brush("#DDE0E5"), VerticalAlignment = VerticalAlignment.Center, [Grid.ColumnProperty] = 2 },
                },
            };
        }

        var body = new StackPanel { Spacing = 6 };
        BodyText(body, item);

        if (item.IsUser)
        {
            // 用户消息做成浅色块，靠右，和助手正文区分开。
            var card = new Border
            {
                Background = Brush("#EEF1F6"),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 10),
                MaxWidth = 720,
                HorizontalAlignment = HorizontalAlignment.Right,
                Child = body,
            };
            return Wrap(item, card, HorizontalAlignment.Right, "你");
        }

        var pad = new StackPanel { Margin = new Thickness(0, 2, 0, 0), Children = { body } };
        return Wrap(item, pad, HorizontalAlignment.Stretch, "CodeBuddy");
    }

    private static Control Wrap(TimelineItem item, Control body, HorizontalAlignment align, string name)
    {
        var header = new TextBlock
        {
            Text = name,
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            Opacity = 0.55,
            Margin = new Thickness(0, 0, 0, 4),
            HorizontalAlignment = align,
        };

        var stack = new StackPanel { Spacing = 0, Children = { header, body } };
        if (align == HorizontalAlignment.Stretch) stack.HorizontalAlignment = HorizontalAlignment.Stretch;

        return new Border
        {
            Margin = new Thickness(24, 0),
            Child = stack,
        };
    }

    private static void BodyText(StackPanel body, TimelineItem item)
    {
        foreach (var part in item.Parts)
        {
            switch (part)
            {
                case TextPart text:
                    body.Children.Add(new MessageBodyView(text.Text));
                    break;

                case ToolCallPart tool:
                    body.Children.Add(ToolRow(tool.Tool));
                    break;
            }
        }

        if (item.Streaming && item.IsAssistant)
        {
            body.Children.Add(new TextBlock
            {
                Text = "▍",
                FontSize = 13,
                Opacity = 0.5,
                Margin = new Thickness(0, -2, 0, 0),
            });
        }
    }

    /// <summary>一次工具调用 = 一行带状态点的小卡片，参数不铺开。</summary>
    private static Control ToolRow(ToolCallInfo tool)
    {
        var summary = ToolSummary.Describe(tool.Name, tool.Args, tool.Status);

        var dotColor = tool.Failed ? "#D64545" : tool.Cancelled ? "#9AA1AB" : tool.Pending ? "#E0A100" : "#3AA76D";

        var dot = new Ellipse
        {
            Width = 6,
            Height = 6,
            Fill = Brush(dotColor),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };

        var label = new TextBlock
        {
            Text = summary,
            FontSize = 12,
            FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 0,
            Children = { dot, label },
        };

        var row = new Border
        {
            Background = Brush("#F6F7F9"),
            BorderBrush = Brush("#E3E6EB"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 5),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = content,
        };

        ToolTip.SetTip(row, $"{tool.Name}  ·  {tool.Status}");
        return row;
    }

    private void ScrollToBottomSoon()
    {
        // 布局完成后才知道新的 Extent。
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            try { _scroll.ScrollToEnd(); } catch (Exception) { }
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    private static IBrush Brush(string color) => new SolidColorBrush(Color.Parse(color));
}
