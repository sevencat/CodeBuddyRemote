using Avalonia;
using Cbr.Desktop.Data;
using Cbr.Desktop.Views;
using TKCode.Arc;

namespace Cbr.Desktop;

/// <summary>PC 接收端的入口。</summary>
/// <remarks>
/// 用法：<c>Cbr.Desktop [--relay &lt;url&gt;] [--key &lt;access key&gt;] [--host &lt;device id&gt;] [--name &lt;显示名&gt;]</c>。
/// 参数只覆盖当次运行，正式配置在 <c>%LOCALAPPDATA%\CbrDesktop\settings.json</c>（登录成功后自动写回）。
/// 窗口起来之前先把配置读好，窗口里不再碰命令行。
/// </remarks>
internal static class Program
{
    [STAThread]
    public static void Main(string[] args) => BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

    /// <summary>界面用 Sevencat 的 Win64 后端；Arc 负责主题与 Dock 标签条。</summary>
    public static AppBuilder BuildAvaloniaApp()
    {
        var settings = LoadSettings(Environment.GetCommandLineArgs().Skip(1).ToArray());

        return AppBuilder.Configure(() => new App(settings))
            .UseWin32()
            .UseSkia()
            .UseHarfBuzz()
            .WithInterFont()
            .UseArc(arc => arc
                .UseArcControls()
                .UseArcDock())
            .LogToTrace();
    }

    private static DesktopSettings LoadSettings(string[] args)
    {
        var settings = DesktopSettings.Load(DesktopSettings.PathOf());
        settings.ApplyEnvironment();

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--relay" or "-r" when i + 1 < args.Length: settings.Relay = args[++i]; break;
                case "--key" or "-k" when i + 1 < args.Length: settings.AccessKey = args[++i]; break;
                case "--host" when i + 1 < args.Length: settings.HostDeviceId = args[++i]; break;
                case "--name" when i + 1 < args.Length: settings.DeviceName = args[++i]; break;
            }
        }

        return settings;
    }
}

/// <summary>没有 App.axaml：码里注册 Arc，不手动调用 AvaloniaXamlLoader（那会要求预编译 XAML）。</summary>
public sealed class App(DesktopSettings settings) : Application
{
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow(settings);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
