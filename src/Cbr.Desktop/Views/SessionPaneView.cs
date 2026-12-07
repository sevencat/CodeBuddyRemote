using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Cbr.Desktop.Models;

namespace Cbr.Desktop.Views;

/// <summary>一个会话页签的内容：标题条 + 对话时间线 + 底部输入框。</summary>
public sealed class SessionPaneView : UserControl
{
    private readonly TextBlock _title = new()
    {
        FontSize = 13,
        FontWeight = FontWeight.SemiBold,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    private readonly TextBlock _status = new()
    {
        FontSize = 11.5,
        Opacity = 0.55,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(10, 0, 0, 0),
    };

    private readonly SessionTimelineView _timeline = new();

    private readonly TextBox _input = new()
    {
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        MinHeight = 60,
        MaxHeight = 200,
        BorderThickness = new Thickness(0),
        Background = Brushes.Transparent,
        FontSize = 13.5,
        PlaceholderText = "向 CodeBuddy 发送消息…",
    };

    private readonly Button _sendButton = new()
    {
        Content = "发送",
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Bottom,
    };

    private readonly Button _stopButton = new()
    {
        Content = "停止",
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Bottom,
        Margin = new Thickness(8, 0, 0, 0),
        IsVisible = false,
    };

    /// <summary>出错时的一句话；平时收起，不占地方。</summary>
    private readonly TextBlock _notice = new()
    {
        FontSize = 11.5,
        Foreground = Brush("#C2410C"),
        TextWrapping = TextWrapping.Wrap,
        IsVisible = false,
        Margin = new Thickness(2, 6, 0, 0),
    };

    private SessionModel? _session;
    private bool _sending;

    /// <summary>要发一句话：返回 null 表示发出去，否则是给人看的失败原因。</summary>
    public Func<SessionModel, string, Task<string?>>? SendRequested { get; set; }

    /// <summary>要停下正在生成的回答：返回 null 表示已发出取消。</summary>
    public Func<SessionModel, Task<string?>>? CancelRequested { get; set; }

    /// <summary>窗口滚到顶：要一页更早的消息。返回 null 表示已经要到（或不用要），否则是给人看的原因。</summary>
    public Func<SessionModel, Task<string?>>? OlderRequested { get; set; }

    public SessionPaneView()
    {
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { _stopButton, _sendButton },
        };

        var inputCard = new Border
        {
            Background = Brushes.White,
            BorderBrush = Brush("#DDE1E7"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 10, 10, 8),
            Margin = new Thickness(24, 8, 24, 16),
            Child = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,Auto,Auto"),
                Children = { _input, SetRow(buttons, 1), SetRow(_notice, 2) },
            },
        };

        var header = new Border
        {
            BorderBrush = Brush("#E6E9EE"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(20, 10),
            Background = Brush("#FBFBFC"),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children = { _title, _status },
            },
        };

        var root = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(inputCard, Dock.Bottom);
        root.Children.Add(header);
        root.Children.Add(inputCard);
        root.Children.Add(new Border { Background = Brush("#FFFFFF"), Child = _timeline });

        Content = root;

        _input.KeyDown += OnInputKeyDown;
        _input.PastingFromClipboard += OnPasting;
        _sendButton.Click += (_, _) => Submit();
        _stopButton.Click += (_, _) => Stop();
        _timeline.LoadOlderRequested += (_, _) => LoadOlder();
        _input.AttachedToVisualTree += (_, _) => _input.Focus();
    }

    /// <summary>滚到顶了：让外层去要一页更早的；失败就把原因写在输入框下面。</summary>
    private async void LoadOlder()
    {
        if (_session is not { } session || OlderRequested is null) return;
        var error = await OlderRequested(session);
        if (error is not null && ReferenceEquals(_session, session)) ShowNotice(error);
    }

    /// <summary>输入框（探针按住它敲回车用）。</summary>
    internal TextBox Input => _input;

    /// <summary>「发送」按钮。</summary>
    internal Button SendButton => _sendButton;

    /// <summary>「停止」按钮：只有宿主说会话在生成时才露出来。</summary>
    internal Button StopButton => _stopButton;

    /// <summary>出错时的那句话（发送失败、正在生成时又按发送都落在这里）。</summary>
    internal TextBlock Notice => _notice;

    /// <summary>标题条上的状态：生成中… / 项目名 · 几条。</summary>
    internal TextBlock StatusLine => _status;

    /// <summary>点一下「停止」。</summary>
    public void Stop()
    {
        if (_session is not { } session || CancelRequested is null) return;
        _ = StopAsync(session);
    }

    /// <summary>点一下发送（Enter 和「发送」按钮走的都是这里）。正在生成时给一句提示，不往外发。</summary>
    public void Submit()
    {
        if (_session is null || _sending) return;
        if (_session.IsRunning)
        {
            ShowNotice("正在生成，先停止或等它答完。");
            return;
        }
        _ = SendAsync();
    }

    public void Show(SessionModel session)
    {
        if (ReferenceEquals(_session, session)) return;

        if (_session is not null) _session.Changed -= OnSessionChanged;
        _session = session;
        _session.Changed += OnSessionChanged;

        HideNotice();
        RefreshHeader();
        _timeline.Show(session);
    }

    private void OnSessionChanged(object? sender, EventArgs e) => RefreshHeader();

    private void RefreshHeader()
    {
        if (_session is null) return;
        SetHeader(_session);
        SetSending(_sending);
    }

    private void SetHeader(SessionModel session)
    {
        _title.Text = session.Title;
        _status.Text = session.IsRunning ? "生成中…" : $"{session.Project.Name} · {session.Items.Count} 条";
    }

    /// <summary>生成中只给停止；发送留着但禁用，免得同一句话发两遍。</summary>
    private void SetSending(bool sending)
    {
        var running = _session?.IsRunning == true;
        _stopButton.IsVisible = running;
        _sendButton.IsEnabled = !sending && !running;
    }

    /// <summary>Enter 发送、Shift+Enter 换行（输入框开着 AcceptsReturn，不拦下 Enter 就只是换行）。</summary>
    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;
        e.Handled = true;
        Submit();
    }

    /// <summary>
    /// 粘贴时把换行收拾干净：从别的窗口复制来的多段文字，回车可能是 \r\n 也可能是 \r。
    /// </summary>
    /// <remarks>
    /// 事件参数只带一个「已经开始粘贴」的信号，读出剪贴板原文、改好后自己替进去；
    /// 读不到剪贴板（无头环境、没权限）就照原样让它黏。
    /// </remarks>
    private async void OnPasting(object? sender, RoutedEventArgs e)
    {
        if (sender is not TextBox box) return;

        string? text;
        try
        {
            var clipboard = TopLevel.GetTopLevel(box)?.Clipboard;
            text = clipboard is null ? null : await clipboard.TryGetTextAsync();
        }
        catch (Exception)
        {
            return;
        }

        if (text is null) return;

        var normalized = NormalizeNewlines(text);
        if (string.Equals(normalized, text, StringComparison.Ordinal)) return;

        // 事件参数拿不到原文，只能把这个粘贴信号吃掉、自己按收拾好的文字插进去。
        e.Handled = true;
        var at = box.SelectionStart;
        box.SelectedText = normalized;
        box.SelectionStart = at + normalized.Length;
        box.SelectionEnd = box.SelectionStart;
    }

    /// <summary>回车统一成 \n：\r\n 与 \r 都会一路带进宿主的提示词。</summary>
    internal static string NormalizeNewlines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private async Task SendAsync()
    {
        if (_sending || _session is null) return;

        var prompt = _input.Text?.Trim() ?? "";
        if (prompt.Length == 0) return;

        var session = _session;
        _sending = true;
        SetSending(true);

        var error = SendRequested is null ? "界面没接上发送。" : await SendRequested(session, prompt);

        _sending = false;
        SetSending(false);

        // 发成功了才清空：失败了原文还留着，用户按一下就能再发。
        if (error is null)
        {
            // 发送期间可能被切到别的会话：输入框里那时是另一个会话的草稿，别清掉。
            if (ReferenceEquals(_session, session))
            {
                _input.Text = "";
                HideNotice();
            }
        }
        else
        {
            ShowNotice(error);
        }
    }

    private async Task StopAsync(SessionModel session)
    {
        var error = CancelRequested is null ? "界面没接上停止。" : await CancelRequested(session);
        if (error is null) HideNotice();
        else ShowNotice(error);
    }

    private void ShowNotice(string text)
    {
        _notice.Text = text;
        _notice.IsVisible = true;
    }

    private void HideNotice()
    {
        _notice.Text = string.Empty;
        _notice.IsVisible = false;
    }

    private static T SetRow<T>(T control, int row) where T : Control
    {
        Grid.SetRow(control, row);
        return control;
    }

    private static IBrush Brush(string color) => new SolidColorBrush(Color.Parse(color));
}
