using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using IPAStudio.App.ViewModels;

namespace IPAStudio.App.Views;

public partial class StatisticsView : UserControl
{
    private StatisticsViewModel? _vm;

    public StatisticsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Unloaded += OnUnloaded;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm is not null)
            _vm.PropertyChanged -= OnVmPropertyChanged;

        _vm = e.NewValue as StatisticsViewModel;
        if (_vm is not null)
            _vm.PropertyChanged += OnVmPropertyChanged;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_vm is not null)
            _vm.PropertyChanged -= OnVmPropertyChanged;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm is null) return;

        if (e.PropertyName == nameof(StatisticsViewModel.IsDevicesTab))
        {
            if (_vm.IsDevicesTab)
                AnimateEntrance(DevicesRoot, DevicesSlide, 14, 240);
            else
                AnimateEntrance(OverviewRoot, OverviewSlide, 14, 240);
        }
        else if (e.PropertyName == nameof(StatisticsViewModel.SelectedDevice) && _vm.IsDevicesTab && _vm.SelectedDevice is not null)
        {
            AnimateEntrance(DeviceDetailPanel, DeviceDetailSlide, 12, 220);
        }
        else if (e.PropertyName == nameof(StatisticsViewModel.IsMonthPickerOpen) && _vm.IsMonthPickerOpen)
        {
            AnimateEntrance(MonthPickerPanel, MonthPickerSlide, -10, 210);
        }
        else if (e.PropertyName == nameof(StatisticsViewModel.IsDeviceDateFilterOpen) && _vm.IsDeviceDateFilterOpen)
        {
            AnimateEntrance(DeviceDateFilterPanel, DeviceDateFilterSlide, -8, 190);
        }
    }

    private static void AnimateEntrance(UIElement target, TranslateTransform slide, double fromY, int durationMs)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(durationMs);

        target.BeginAnimation(OpacityProperty, new DoubleAnimation(0.15, 1.0, duration)
        {
            EasingFunction = ease
        });
        slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(fromY, 0, duration)
        {
            EasingFunction = ease
        });
    }
}
