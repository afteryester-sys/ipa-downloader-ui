using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using IPAStudio.App.ViewModels;

namespace IPAStudio.App.Views;

public partial class QueueView : UserControl
{
    private QueueViewModel? _vm;
    private int _lastDoneCount = -1;

    public QueueView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Unloaded += OnUnloaded;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
        }

        _vm = e.NewValue as QueueViewModel;
        if (_vm is not null)
        {
            _lastDoneCount = _vm.DoneCount;
            _vm.PropertyChanged += OnVmPropertyChanged;
        }
        else
        {
            _lastDoneCount = -1;
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
        }
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(QueueViewModel.DoneCount) || _vm is null) return;

        int current = _vm.DoneCount;
        if (current == _lastDoneCount) return;
        _lastDoneCount = current;

        AnimateCounterChange();
    }

    private void AnimateCounterChange()
    {
        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };

        var slide = new DoubleAnimation(9, 0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = easeOut
        };
        CounterDoneSlide.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, slide);

        var fade = new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = easeOut
        };
        CounterDoneText.BeginAnimation(OpacityProperty, fade);

        var pop = new DoubleAnimationUsingKeyFrames();
        pop.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        pop.KeyFrames.Add(new EasingDoubleKeyFrame(1.09, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(110)), easeOut));
        pop.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(260)), easeOut));

        CounterBadgeScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, pop);
        CounterBadgeScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, pop);
    }
}
