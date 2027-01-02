using System.Windows.Controls;
using IPAStudio.App.ViewModels;

namespace IPAStudio.App.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();

        // The load reading samples the process list every second, so it is tied to this page
        // being on screen rather than to the view model, which is a singleton and outlives it.
        // Unloaded fires when the user navigates away, which is exactly when measuring should
        // stop — otherwise the diagnostic meant to reveal idle CPU use would be causing it.
        Loaded += (_, _) => (DataContext as SettingsViewModel)?.StartLoadMonitor();
        Unloaded += (_, _) => (DataContext as SettingsViewModel)?.StopLoadMonitor();
    }

    private void OpenBugReport_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        var dialog = new BugReportDialog
        {
            Owner = System.Windows.Window.GetWindow(this)
        };
        dialog.ShowDialog();
    }

    private void ThemeLight_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel vm) return;
        vm.ApplyThemeLive("light", GetElementCenterInWindow(sender as System.Windows.FrameworkElement));
    }

    private void ThemeDark_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel vm) return;
        vm.ApplyThemeLive("dark", GetElementCenterInWindow(sender as System.Windows.FrameworkElement));
    }

    private void SkinCard_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel vm) return;
        if (sender is not System.Windows.FrameworkElement fe) return;
        var skinId = fe.Tag as string;
        vm.ApplySkinLive(skinId, GetElementCenterInWindow(fe));
    }

    private System.Windows.Point? GetElementCenterInWindow(System.Windows.FrameworkElement? el)
    {
        if (el is null) return null;
        var win = System.Windows.Window.GetWindow(this);
        if (win is null) return null;
        try
        {
            return el.TranslatePoint(new System.Windows.Point(el.ActualWidth * 0.5, el.ActualHeight * 0.5), win);
        }
        catch
        {
            return null;
        }
    }
}
