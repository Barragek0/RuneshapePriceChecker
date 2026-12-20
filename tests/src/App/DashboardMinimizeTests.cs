using System.Reflection;
using System.Windows;
using Button = System.Windows.Controls.Button;
using RuneshapePriceChecker.App.Dashboard;
using Xunit;

namespace RuneshapePriceChecker.Tests.App;

public sealed class DashboardMinimizeTests
{
    [Fact]
    public void MinimizeButtonKeepsTaskbarEntryAndAllowsRestore()
    {
        StaTestHelper.RunOnStaThread(() =>
        {
            using var sink = new DashboardLogSink();
            var window = new DashboardWindow(sink);
            try
            {
                var button = Assert.IsType<Button>(window.FindName("MinimizeBtn"));
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                Assert.Equal(WindowState.Minimized, window.WindowState);
                Assert.True(window.ShowInTaskbar);

                window.Topmost = false;
                var forceTopmost = typeof(DashboardWindow).GetMethod("ForceTopmost", BindingFlags.NonPublic | BindingFlags.Instance);
                Assert.NotNull(forceTopmost);
                forceTopmost.Invoke(window, null);
                Assert.False(window.Topmost);
                Assert.Equal(WindowState.Minimized, window.WindowState);

                window.WindowState = WindowState.Normal;
                forceTopmost.Invoke(window, null);
                Assert.True(window.Topmost);
            }
            finally
            {
                window.Close();
            }
        });
    }
}
