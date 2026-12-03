using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace IPAStudio.App.Controls;

/// <summary>
/// Attached behavior that adds silky, monitor-synced smooth mouse-wheel scrolling
/// to any <see cref="ListBox"/>, <see cref="ListView"/>, or <see cref="ScrollViewer"/>.
/// Preserves UI virtualization on large virtualized lists by switching them to pixel-unit scrolling.
/// </summary>
public static class SmoothScroll
{
    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled",
            typeof(bool),
            typeof(SmoothScroll),
            new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    private static readonly DependencyProperty StateProperty =
        DependencyProperty.RegisterAttached(
            "State",
            typeof(ScrollState),
            typeof(SmoothScroll),
            new PropertyMetadata(null));

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;

        if ((bool)e.NewValue)
        {
            element.Loaded += OnElementLoaded;
            element.IsVisibleChanged += OnElementIsVisibleChanged;
            element.PreviewMouseWheel += OnElementLazyMouseWheel;
            element.Unloaded += OnElementUnloaded;
            if (element.IsLoaded) Attach(element);
        }
        else
        {
            element.Loaded -= OnElementLoaded;
            element.IsVisibleChanged -= OnElementIsVisibleChanged;
            element.PreviewMouseWheel -= OnElementLazyMouseWheel;
            element.Unloaded -= OnElementUnloaded;
            Detach(element);
        }
    }

    private static void OnElementLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element) Attach(element);
    }

    private static void OnElementIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is FrameworkElement element && element.IsVisible)
        {
            element.Dispatcher.BeginInvoke(() => Attach(element));
        }
    }

    private static void OnElementLazyMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not FrameworkElement element) return;
        if (element.GetValue(StateProperty) is ScrollState state)
        {
            state.HandleMouseWheel(e);
            return;
        }

        if (Attach(element) && element.GetValue(StateProperty) is ScrollState attached)
        {
            attached.HandleMouseWheel(e);
        }
    }

    private static void OnElementUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element) Detach(element);
    }

    private static bool Attach(FrameworkElement element)
    {
        if (element.GetValue(StateProperty) is ScrollState) return true;

        if (element is ScrollViewer svDirect &&
            svDirect.TemplatedParent is TextBoxBase or PasswordBox or ComboBox or ListBox or ListView)
        {
            return false;
        }

        var sv = element as ScrollViewer ?? FindScrollViewer(element);
        if (sv is null) return false;

        if (element is ItemsControl && VirtualizingPanel.GetIsVirtualizing(element))
        {
            // Keep UI virtualization intact for huge lists (Photos, AppPicker, DeviceLog),
            // while ensuring VirtualizingStackPanel scrolls in device-independent pixels.
            VirtualizingPanel.SetScrollUnit(element, ScrollUnit.Pixel);
        }
        else if (sv.CanContentScroll)
        {
            // Non-virtualized lists / ScrollViewers operate in true sub-pixel scrolling.
            sv.CanContentScroll = false;
        }

        var state = new ScrollState(sv);
        element.SetValue(StateProperty, state);
        return true;
    }

    private static void Detach(FrameworkElement element)
    {
        if (element.GetValue(StateProperty) is ScrollState state)
        {
            state.Dispose();
            element.ClearValue(StateProperty);
        }
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer sv) return sv;
            var nested = FindScrollViewer(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private sealed class ScrollState : IDisposable
    {
        private readonly ScrollViewer _sv;

        private double _targetOffset;
        private double _currentOffset;
        private TimeSpan _lastRenderTime = TimeSpan.Zero;
        private bool _isAnimating;
        private bool _isProgrammaticScroll;

        public ScrollState(ScrollViewer sv)
        {
            _sv = sv;
            _currentOffset = sv.VerticalOffset;
            _targetOffset = sv.VerticalOffset;
            _sv.ScrollChanged += OnScrollChanged;
        }

        public void HandleMouseWheel(MouseWheelEventArgs e)
        {
            if (_sv.ScrollableHeight <= 0 || e.Delta == 0) return;

            e.Handled = true;

            if (!_isAnimating)
            {
                _currentOffset = _sv.VerticalOffset;
                _targetOffset = _sv.VerticalOffset;
            }

            // Smooth ~110px per standard wheel notch with inertia accumulation
            var step = e.Delta * 0.92;
            _targetOffset = Math.Clamp(_targetOffset - step, 0, _sv.ScrollableHeight);

            StartAnimation();
        }

        private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (_isProgrammaticScroll) return;

            if (!_isAnimating || Math.Abs(e.ExtentHeightChange) > 0.1 || Math.Abs(e.ViewportHeightChange) > 0.1)
            {
                _currentOffset = _sv.VerticalOffset;
                _targetOffset = Math.Clamp(_sv.VerticalOffset, 0, _sv.ScrollableHeight);
            }
        }

        private void StartAnimation()
        {
            if (_isAnimating) return;
            _isAnimating = true;
            _lastRenderTime = TimeSpan.Zero;
            CompositionTarget.Rendering += OnRendering;
        }

        private void StopAnimation()
        {
            if (!_isAnimating) return;
            _isAnimating = false;
            CompositionTarget.Rendering -= OnRendering;
        }

        private void OnRendering(object? sender, EventArgs e)
        {
            if (e is not RenderingEventArgs args) return;

            // WPF can raise Rendering twice for the same frame timestamp; skip duplicate ticks.
            if (_lastRenderTime == args.RenderingTime) return;

            var dt = _lastRenderTime == TimeSpan.Zero
                ? 1.0 / 60.0
                : Math.Clamp((args.RenderingTime - _lastRenderTime).TotalSeconds, 0.001, 0.05);
            _lastRenderTime = args.RenderingTime;

            // Smooth exponential glide (~9.5 damping gives a fluid, non-snappy deceleration)
            var factor = 1.0 - Math.Exp(-9.5 * dt);
            _currentOffset += (_targetOffset - _currentOffset) * factor;

            if (Math.Abs(_targetOffset - _currentOffset) < 0.25)
            {
                _currentOffset = _targetOffset;
                ApplyOffset(_currentOffset);
                StopAnimation();
                return;
            }

            ApplyOffset(_currentOffset);
        }

        private void ApplyOffset(double offset)
        {
            _isProgrammaticScroll = true;
            try
            {
                _sv.ScrollToVerticalOffset(offset);
            }
            finally
            {
                _isProgrammaticScroll = false;
            }
        }

        public void Dispose()
        {
            StopAnimation();
            _sv.ScrollChanged -= OnScrollChanged;
        }
    }
}
