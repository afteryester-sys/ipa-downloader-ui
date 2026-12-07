using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace IPAStudio.App.Controls;

/// <summary>
/// Attached behavior for a <see cref="Grid"/> hosting a horizontal row of segmented buttons
/// (either directly in Grid columns or inside a single horizontal <see cref="StackPanel"/>).
/// Renders a background pill that smoothly slides and resizes to the active segment.
/// </summary>
public static class SegmentedSlider
{
    public static readonly DependencyProperty ActiveIndexProperty =
        DependencyProperty.RegisterAttached(
            "ActiveIndex",
            typeof(object),
            typeof(SegmentedSlider),
            new PropertyMetadata(-1, OnPropertyChanged));

    public static object GetActiveIndex(DependencyObject obj) => obj.GetValue(ActiveIndexProperty);
    public static void SetActiveIndex(DependencyObject obj, object value) => obj.SetValue(ActiveIndexProperty, value);

    public static readonly DependencyProperty IndicatorBrushProperty =
        DependencyProperty.RegisterAttached(
            "IndicatorBrush",
            typeof(Brush),
            typeof(SegmentedSlider),
            new PropertyMetadata(null, OnVisualPropertyChanged));

    public static Brush? GetIndicatorBrush(DependencyObject obj) => (Brush?)obj.GetValue(IndicatorBrushProperty);
    public static void SetIndicatorBrush(DependencyObject obj, Brush? value) => obj.SetValue(IndicatorBrushProperty, value);

    public static readonly DependencyProperty CornerRadiusProperty =
        DependencyProperty.RegisterAttached(
            "CornerRadius",
            typeof(CornerRadius),
            typeof(SegmentedSlider),
            new PropertyMetadata(new CornerRadius(8), OnVisualPropertyChanged));

    public static CornerRadius GetCornerRadius(DependencyObject obj) => (CornerRadius)obj.GetValue(CornerRadiusProperty);
    public static void SetCornerRadius(DependencyObject obj, CornerRadius value) => obj.SetValue(CornerRadiusProperty, value);

    public static readonly DependencyProperty HasShadowProperty =
        DependencyProperty.RegisterAttached(
            "HasShadow",
            typeof(bool),
            typeof(SegmentedSlider),
            new PropertyMetadata(false, OnVisualPropertyChanged));

    public static bool GetHasShadow(DependencyObject obj) => (bool)obj.GetValue(HasShadowProperty);
    public static void SetHasShadow(DependencyObject obj, bool value) => obj.SetValue(HasShadowProperty, value);

    private static readonly DependencyProperty StateProperty =
        DependencyProperty.RegisterAttached(
            "State",
            typeof(SliderState),
            typeof(SegmentedSlider),
            new PropertyMetadata(null));

    private static void OnPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Grid grid) return;
        var state = EnsureState(grid);
        state.UpdatePosition(animate: grid.IsLoaded && grid.IsVisible && state.HasInitialized);
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Grid grid) return;
        if (grid.GetValue(StateProperty) is SliderState state)
        {
            state.SyncVisuals();
        }
    }

    private static SliderState EnsureState(Grid grid)
    {
        if (grid.GetValue(StateProperty) is SliderState existing)
            return existing;

        var state = new SliderState(grid);
        grid.SetValue(StateProperty, state);
        return state;
    }

    private static int ToIndex(object? raw)
    {
        if (raw is null) return -1;
        try { return Convert.ToInt32(raw); }
        catch { return -1; }
    }

    private sealed class SliderState
    {
        private readonly Grid _grid;
        private readonly Border _pill;
        private readonly TranslateTransform _translate;

        public bool HasInitialized { get; private set; }

        public SliderState(Grid grid)
        {
            _grid = grid;
            _translate = new TranslateTransform(0, 0);
            _pill = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Stretch,
                IsHitTestVisible = false,
                RenderTransform = _translate,
                Width = 0,
                Opacity = 0,
            };

            Panel.SetZIndex(_pill, -1);
            Grid.SetColumnSpan(_pill, 99);
            Grid.SetRowSpan(_pill, 99);
            SyncVisuals();

            _grid.Children.Insert(0, _pill);
            _grid.Loaded += (_, _) => _grid.Dispatcher.BeginInvoke(() => UpdatePosition(animate: false));
            _grid.IsVisibleChanged += (_, _) =>
            {
                if (_grid.IsVisible)
                    _grid.Dispatcher.BeginInvoke(() => UpdatePosition(animate: false));
            };
            _grid.SizeChanged += (_, _) => UpdatePosition(animate: false);
        }

        public void SyncVisuals()
        {
            var brush = GetIndicatorBrush(_grid);
            if (brush is SolidColorBrush targetSolid)
            {
                if (_pill.Background is SolidColorBrush currentSolid && !currentSolid.IsFrozen && HasInitialized)
                {
                    currentSolid.BeginAnimation(
                        SolidColorBrush.ColorProperty,
                        new ColorAnimation(targetSolid.Color, TimeSpan.FromMilliseconds(280))
                        {
                            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
                        },
                        HandoffBehavior.SnapshotAndReplace);
                }
                else
                {
                    _pill.Background = new SolidColorBrush(targetSolid.Color);
                }
            }
            else
            {
                _pill.Background = brush ?? Brushes.Transparent;
            }

            _pill.CornerRadius = GetCornerRadius(_grid);
            _pill.Effect = GetHasShadow(_grid)
                ? new System.Windows.Media.Effects.DropShadowEffect
                {
                    Color = Colors.Black,
                    BlurRadius = 8,
                    ShadowDepth = 2,
                    Direction = 270,
                    Opacity = 0.22
                }
                : null;
        }

        public void UpdatePosition(bool animate)
        {
            var index = ToIndex(GetActiveIndex(_grid));
            var target = FindSegment(index);
            if (target is null || target.ActualWidth <= 0 || !_grid.IsVisible)
            {
                if (!HasInitialized)
                {
                    _pill.Opacity = 0;
                }
                return;
            }

            Point origin;
            try
            {
                origin = target.TranslatePoint(new Point(0, 0), _grid);
            }
            catch
            {
                return;
            }

            var targetX = origin.X;
            var targetWidth = target.ActualWidth;

            if (!animate || !HasInitialized)
            {
                _translate.BeginAnimation(TranslateTransform.XProperty, null);
                _pill.BeginAnimation(FrameworkElement.WidthProperty, null);
                _pill.BeginAnimation(UIElement.OpacityProperty, null);

                _translate.X = targetX;
                _pill.Width = targetWidth;
                _pill.Opacity = 1;
                HasInitialized = true;
                return;
            }

            var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
            var duration = TimeSpan.FromMilliseconds(280);

            var moveAnim = new DoubleAnimation(targetX, duration) { EasingFunction = ease };
            var widthAnim = new DoubleAnimation(targetWidth, duration) { EasingFunction = ease };

            _pill.Opacity = 1;
            _translate.BeginAnimation(TranslateTransform.XProperty, moveAnim, HandoffBehavior.SnapshotAndReplace);
            _pill.BeginAnimation(FrameworkElement.WidthProperty, widthAnim, HandoffBehavior.SnapshotAndReplace);
        }

        private FrameworkElement? FindSegment(int index)
        {
            if (index < 0) return null;

            // Case 1: Grid wraps a single horizontal StackPanel (e.g., StatisticsView)
            foreach (var child in _grid.Children)
            {
                if (ReferenceEquals(child, _pill)) continue;
                if (child is StackPanel stack)
                {
                    return index < stack.Children.Count
                        ? stack.Children[index] as FrameworkElement
                        : null;
                }
            }

            // Case 2: Segments are direct children of the Grid (e.g., DirectDownloadView)
            var current = 0;
            foreach (var child in _grid.Children)
            {
                if (ReferenceEquals(child, _pill)) continue;
                if (child is FrameworkElement fe)
                {
                    if (current == index) return fe;
                    current++;
                }
            }

            return null;
        }
    }
}
