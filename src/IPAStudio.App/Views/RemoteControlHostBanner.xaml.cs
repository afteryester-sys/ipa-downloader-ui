using System.Windows;
using IPAStudio.Core.Localization;
using IPAStudio.Core.Services;

namespace IPAStudio.App.Views;

public partial class RemoteControlHostBanner : Window
{
    public event Action? StopRequested;

    public RemoteControlHostBanner(string peerName, RemoteControlAccessMode mode)
    {
        InitializeComponent();
        var key = mode == RemoteControlAccessMode.FullControl
            ? "L.RC.Banner.Controlling"
            : "L.RC.Banner.Viewing";
        StatusText.Text = Loc.Format(key, string.IsNullOrWhiteSpace(peerName) ? "PC" : peerName);
        Loaded += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            Left = area.Left + (area.Width - ActualWidth) / 2;
            Top = area.Top + 8;
        };
    }

    private void OnBannerMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ButtonState == System.Windows.Input.MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void OnStopClick(object sender, RoutedEventArgs e)
    {
        StopRequested?.Invoke();
    }
}
