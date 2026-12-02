using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace IPAStudio.App.Controls;

/// <summary>
/// Attached behavior that adds 60/120fps eased smooth mouse-wheel scrolling
/// to any <see cref="ListBox"/> or <see cref="ScrollViewer"/>.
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
            element.Unloaded += OnElementUnloaded;
            if (element.IsLoaded) Attach(element);
        }
        else
        {
            element.Loaded -= OnElementLoaded;
            element.Unloaded -= OnElementUnloaded;
            Detach(element);
        }
    }

    private static void OnElementLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element) Attach(element);
    }

    private static void OnElementUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element) Detach(element);
    }

    private static void Attach(FrameworkElement element)
    {
        if (element.GetValue(StateProperty) is ScrollState) return;

        var sv = element as ScrollViewer ?? FindScrollViewer(element);
        if (sv is null) return;

        var state = new ScrollState(element, sv);
        element.SetValue(StateProperty, state);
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
        private readonly FrameworkElement _host;
        private readonly ScrollViewer _sv;
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        private double _targetOffset;
        private double _currentOffset;
        private double _lastFrameTime;
        private bool _isAnimating;
        private bool _isProgrammaticScroll;

        public ScrollState(FrameworkElement host, ScrollViewer sv)
        {
            _host = host;
            _sv = sv;
            _currentOffset = sv.VerticalOffset;
            _targetOffset = sv.VerticalOffset;

            _host.PreviewMouseWheel += OnPreviewMouseWheel;
            _sv.ScrollChanged += OnScrollChanged;
        }

        private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (_sv.ScrollableHeight <= 0 || e.Delta == 0) return;

            e.Handled = true;

            if (!_isAnimating)
            {
                _currentOffset = _sv.VerticalOffset;
                _targetOffset = _sv.VerticalOffset;
            }

            // ~102px per standard 120-delta notch, clamped to valid scroll bounds
            var step = e.Delta * 0.85;
            _targetOffset = Math.Clamp(_targetOffset - step, 0, _sv.ScrollableHeight);

            StartAnimation();
        }

        private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (_isProgrammaticScroll) return;

            // User dragged the scrollbar thumb or list size changed externally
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
            _lastFrameTime = _clock.Elapsed.TotalSeconds;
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
            var now = _clock.Elapsed.TotalSeconds;
            var dt = Math.Clamp(now - _lastFrameTime, 0.001, 0.05);
            _lastFrameTime = now;

            // Frame-rate independent exponential smoothing (silky on 60Hz, 120Hz, 144Hz+)
            var factor = 1.0 - Math.Exp(-14.0 * dt);
            _currentOffset += (_targetOffset - _currentOffset) * factor;

            if (Math.Abs(_targetOffset - _currentOffset) < 0.35)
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
            _host.PreviewMouseWheel -= OnPreviewMouseWheel;
            _sv.ScrollChanged -= OnScrollChanged;
        }
    }
}
