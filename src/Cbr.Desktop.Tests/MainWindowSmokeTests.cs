using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Cbr.Desktop.Views;
using Xunit;

namespace Cbr.Desktop.Tests;

/// <summary>窗口在没连上任何宿主时的样子：提示语、状态条、标题。</summary>
public sealed class MainWindowSmokeTests
{
    [AvaloniaFact]
    public void 没有主机时显示提示语和初始状态()
    {
        var window = new MainWindow { Width = 1280, Height = 860 };
        window.Show();

        var hint = window.GetVisualDescendants().OfType<TextBlock>()
            .FirstOrDefault(block => block.Text?.Contains("还没有连接任何主机", StringComparison.Ordinal) == true);

        Assert.NotNull(hint);
        Assert.True(hint!.IsVisible);

        var status = window.GetVisualDescendants().OfType<TextBlock>()
            .FirstOrDefault(block => block.Text == "还没连接");
        Assert.NotNull(status);

        window.Close();
    }
}
