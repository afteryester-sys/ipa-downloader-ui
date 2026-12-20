using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using IPAStudio.App.ViewModels;

namespace IPAStudio.App.Views;

public partial class FairPlayView : UserControl
{
    public FairPlayView()
    {
        InitializeComponent();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (TryFindResource("PageEnterStoryboard") is Storyboard sb)
        {
            sb.Begin(this);
        }
    }

    private void CertPasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is FairPlayViewModel vm && sender is PasswordBox pb)
        {
            vm.CertPassword = pb.Password;
        }
    }

    private void AppleIdPasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is FairPlayViewModel vm && sender is PasswordBox pb)
        {
            vm.AppleIdPasswordInput = pb.Password;
        }
    }

    private void OnFileDragOver(object sender, DragEventArgs e)
    {
        var hasFiles = e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = hasFiles ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnFileDrop(object sender, DragEventArgs e)
    {
        if (DataContext is not FairPlayViewModel vm || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;

        foreach (var file in files)
        {
            if (file.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase))
            {
                vm.SetSourceIpa(file);
                vm.ActiveTabIndex = 1;
            }
            else if (file.EndsWith(".p12", StringComparison.OrdinalIgnoreCase) ||
                     file.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase))
            {
                vm.CertPath = file;
                vm.ActiveTabIndex = 1;
                vm.SignModeIndex = 1;
            }
            else if (file.EndsWith(".mobileprovision", StringComparison.OrdinalIgnoreCase))
            {
                vm.ProvisionPath = file;
                vm.ActiveTabIndex = 1;
                vm.SignModeIndex = 1;
            }
        }
    }
}
