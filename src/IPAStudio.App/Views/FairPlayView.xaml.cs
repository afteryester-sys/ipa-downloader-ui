using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;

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
}
