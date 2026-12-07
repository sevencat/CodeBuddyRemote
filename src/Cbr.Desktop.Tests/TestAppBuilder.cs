using Avalonia;
using Avalonia.Headless;
using Cbr.Desktop;
using Cbr.Desktop.Data;
using Cbr.Desktop.Tests;
using TKCode.Arc;

[assembly: AvaloniaTestApplication(typeof(TestAppBuilder))]

namespace Cbr.Desktop.Tests;

/// <summary>
/// 测试用的 Avalonia 启动配置：与产品入口同一套 Arc 主题和 Dock 控件，但换成 headless 后端，
/// 也不去读 <c>%LOCALAPPDATA%</c> 里的真实设置（测试不该碰用户配置）。
/// </summary>
public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure(() => new App(new DesktopSettings()))
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = true })
            .WithInterFont()
            .UseArc(arc => arc
                .UseArcControls()
                .UseArcDock());
}
