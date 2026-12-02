using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using IPAStudio.App.ViewModels;

namespace IPAStudio.App.Views;

public partial class DirectDownloadView : UserControl
{
    private DirectDownloadViewModel? _vm;

    public DirectDownloadView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) =>
        {
            SyncPurchasesPanelImmediate();
            SyncBatchBarImmediate();
        };
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm is not null)
            _vm.PropertyChanged -= OnViewModelPropertyChanged;

        _vm = e.NewValue as DirectDownloadViewModel;

        if (_vm is not null)
            _vm.PropertyChanged += OnViewModelPropertyChanged;

        SyncPurchasesPanelImmediate();
        SyncBatchBarImmediate();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm is null) return;

        if (e.PropertyName == nameof(DirectDownloadViewModel.IsPurchasesOpen))
        {
            AnimatePurchasesPanel(_vm.IsPurchasesOpen);
        }
        else if (e.PropertyName == nameof(DirectDownloadViewModel.IsMultiSelectActive))
        {
            AnimateBatchBar(_vm.IsMultiSelectActive);
        }
    }

    private void PurchaseRowButton_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not FrameworkElement { Tag: PurchasedAppViewModel item })
            return;

        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            _vm.TogglePurchaseSelection(item);
        }
        else
        {
            _vm.SelectPurchaseCommand.Execute(item);
        }
    }

    private void SyncPurchasesPanelImmediate()
    {
        var isOpen = _vm?.IsPurchasesOpen ?? false;
        PurchasesPanel.BeginAnimation(MaxWidthProperty, null);
        PurchasesPanel.BeginAnimation(OpacityProperty, null);
        PurchasesSlide.BeginAnimation(TranslateTransform.XProperty, null);

        if (isOpen)
        {
            PurchasesPanel.Visibility = Visibility.Visible;
            PurchasesPanel.MaxWidth = 388;
            PurchasesPanel.Opacity = 1;
            PurchasesSlide.X = 0;
        }
        else
        {
            PurchasesPanel.Visibility = Visibility.Collapsed;
            PurchasesPanel.MaxWidth = 0;
            PurchasesPanel.Opacity = 0;
            PurchasesSlide.X = 24;
        }
    }

    private void AnimatePurchasesPanel(bool open)
    {
        if (open)
        {
            PurchasesPanel.Visibility = Visibility.Visible;

            var enterEase = new CubicEase { EasingMode = EasingMode.EaseOut };

            var widthAnim = new DoubleAnimation(388, TimeSpan.FromMilliseconds(240))
            {
                EasingFunction = enterEase
            };
            var opacityAnim = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = enterEase
            };
            var slideAnim = new DoubleAnimation(0, TimeSpan.FromMilliseconds(240))
            {
                EasingFunction = enterEase
            };

            PurchasesPanel.BeginAnimation(MaxWidthProperty, widthAnim, HandoffBehavior.SnapshotAndReplace);
            PurchasesPanel.BeginAnimation(OpacityProperty, opacityAnim, HandoffBehavior.SnapshotAndReplace);
            PurchasesSlide.BeginAnimation(TranslateTransform.XProperty, slideAnim, HandoffBehavior.SnapshotAndReplace);
        }
        else
        {
            var exitEase = new CubicEase { EasingMode = EasingMode.EaseIn };

            var widthAnim = new DoubleAnimation(0, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = exitEase
            };
            var opacityAnim = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(140))
            {
                EasingFunction = exitEase
            };
            var slideAnim = new DoubleAnimation(20, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = exitEase
            };

            widthAnim.Completed += (_, _) =>
            {
                if (_vm is not { IsPurchasesOpen: true })
                {
                    PurchasesPanel.Visibility = Visibility.Collapsed;
                }
            };

            PurchasesPanel.BeginAnimation(MaxWidthProperty, widthAnim, HandoffBehavior.SnapshotAndReplace);
            PurchasesPanel.BeginAnimation(OpacityProperty, opacityAnim, HandoffBehavior.SnapshotAndReplace);
            PurchasesSlide.BeginAnimation(TranslateTransform.XProperty, slideAnim, HandoffBehavior.SnapshotAndReplace);
        }
    }

    private void SyncBatchBarImmediate()
    {
        var active = _vm?.IsMultiSelectActive ?? false;
        PurchasesBatchBar.BeginAnimation(MaxHeightProperty, null);
        PurchasesBatchBar.BeginAnimation(OpacityProperty, null);
        PurchasesBatchSlide.BeginAnimation(TranslateTransform.YProperty, null);

        if (active)
        {
            PurchasesBatchBar.Visibility = Visibility.Visible;
            PurchasesBatchBar.MaxHeight = 76;
            PurchasesBatchBar.Opacity = 1;
            PurchasesBatchSlide.Y = 0;
        }
        else
        {
            PurchasesBatchBar.Visibility = Visibility.Collapsed;
            PurchasesBatchBar.MaxHeight = 0;
            PurchasesBatchBar.Opacity = 0;
            PurchasesBatchSlide.Y = 12;
        }
    }

    private void AnimateBatchBar(bool show)
    {
        if (show)
        {
            PurchasesBatchBar.Visibility = Visibility.Visible;

            var enterEase = new CubicEase { EasingMode = EasingMode.EaseOut };
            var heightAnim = new DoubleAnimation(76, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = enterEase
            };
            var opacityAnim = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = enterEase
            };
            var slideAnim = new DoubleAnimation(0, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = enterEase
            };

            PurchasesBatchBar.BeginAnimation(MaxHeightProperty, heightAnim, HandoffBehavior.SnapshotAndReplace);
            PurchasesBatchBar.BeginAnimation(OpacityProperty, opacityAnim, HandoffBehavior.SnapshotAndReplace);
            PurchasesBatchSlide.BeginAnimation(TranslateTransform.YProperty, slideAnim, HandoffBehavior.SnapshotAndReplace);
        }
        else
        {
            var exitEase = new CubicEase { EasingMode = EasingMode.EaseIn };
            var heightAnim = new DoubleAnimation(0, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = exitEase
            };
            var opacityAnim = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(130))
            {
                EasingFunction = exitEase
            };
            var slideAnim = new DoubleAnimation(12, TimeSpan.FromMilliseconds(150))
            {
                EasingFunction = exitEase
            };

            heightAnim.Completed += (_, _) =>
            {
                if (_vm is not { IsMultiSelectActive: true })
                {
                    PurchasesBatchBar.Visibility = Visibility.Collapsed;
                }
            };

            PurchasesBatchBar.BeginAnimation(MaxHeightProperty, heightAnim, HandoffBehavior.SnapshotAndReplace);
            PurchasesBatchBar.BeginAnimation(OpacityProperty, opacityAnim, HandoffBehavior.SnapshotAndReplace);
            PurchasesBatchSlide.BeginAnimation(TranslateTransform.YProperty, slideAnim, HandoffBehavior.SnapshotAndReplace);
        }
    }
}
