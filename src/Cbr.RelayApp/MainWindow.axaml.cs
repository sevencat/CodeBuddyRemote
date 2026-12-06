using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;

namespace Cbr.RelayApp;

public sealed partial class MainWindow : Window
{
    private readonly RelayHostViewModel _relay = new();
    private bool _busy;

    public MainWindow()
    {
        InitializeComponent();

        DeviceList.ItemsSource = _relay.Devices;
        HostList.ItemsSource = _relay.Hosts;
        TunnelList.ItemsSource = _relay.Tunnels;
        EventList.ItemsSource = _relay.Events;
        AddressList.ItemsSource = _relay.ListenAddresses;

        PortBox.ValueChanged += (_, e) => _relay.SetPort((int)(e.NewValue ?? 0));
        InterfaceBox.SelectionChanged += (_, _) => _relay.SetInterface(InterfaceBox.SelectedIndex);

        _relay.Changed += OnRelayChanged;
        _relay.Failed += message => _ = ShowMessage("启动失败", message);

        _relay.SetPort((int)(PortBox.Value ?? 0));
        _relay.SetInterface(InterfaceBox.SelectedIndex);
        ApplyState();

        Opened += async (_, _) =>
        {
            ApplyState();
            await _relay.StartAsync();
        };
        Closed += (_, _) => _relay.Dispose();
    }

    private async void OnToggleClick(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            if (_relay.IsRunning) await _relay.StopAsync();
            else await _relay.StartAsync();
        }
        catch (Exception error)
        {
            await ShowMessage("操作失败", error.Message);
        }
        finally
        {
            _busy = false;
        }
    }

    private async void OnCopyKeyClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(_relay.AccessKey);
        }
    }

    private void OnRelayChanged() => Dispatcher.UIThread.Post(ApplyState, DispatcherPriority.Background);

    private void ApplyState()
    {
        var running = _relay.IsRunning;
        SummaryText.Text = _relay.Summary;
        StatusDot.Fill = new SolidColorBrush(Color.Parse(running ? "#2EA043" : "#B0B6C0"));
        ToggleButton.Content = running ? "停止中转" : "启动中转";
        AccessKeyText.Text = _relay.AccessKey;
        if (!running && PortBox.Value != _relay.Port) PortBox.Value = _relay.Port;
        PortBox.IsEnabled = !running;
        InterfaceBox.IsEnabled = !running;
        TotalsText.Text = _relay.Totals;
        Title = running ? $"Cbr 中转监控 · 端口 {_relay.Port}" : "Cbr 中转监控";
    }

    private async Task ShowMessage(string title, string message)
    {
        var text = new SelectableTextBlock { Text = message, TextWrapping = TextWrapping.Wrap };
        var button = new Button { Content = "知道了", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        var dialog = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel { Margin = new Avalonia.Thickness(18), Spacing = 14, Children = { text, button } },
        };
        button.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
    }
}
