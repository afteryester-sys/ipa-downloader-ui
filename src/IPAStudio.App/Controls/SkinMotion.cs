using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using IPAStudio.App.Services;

namespace IPAStudio.App.Controls;

/// <summary>
/// Attached behavior that drives skin-aware hover and press scale animations using
/// <see cref="ThemeManager.CurrentCharacter"/> so every skin immediately expresses its
/// own tactile speed, scale amplitude, and easing curve without rebuilding control templates.
/// </summary>
public static class SkinMotion
{
    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled",
            typeof(bool),
            typeof(SkinMotion),
            new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement fe) return;

        fe.MouseEnter -= OnMouseEnter;
        fe.MouseLeave -= OnMouseLeave;
        fe.PreviewMouseLeftButtonDown -= OnMouseDown;
        fe.PreviewMouseLeftButtonUp -= OnMouseUp;
        fe.IsEnabledChanged -= OnControlIsEnabledChanged;

        if (e.NewValue is true)
        {
            fe.MouseEnter += OnMouseEnter;
            fe.MouseLeave += OnMouseLeave;
            fe.PreviewMouseLeftButtonDown += OnMouseDown;
            fe.PreviewMouseLeftButtonUp += OnMouseUp;
            fe.IsEnabledChanged += OnControlIsEnabledChanged;
        }
    }

    private static void OnMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement fe || !fe.IsEnabled) return;
        var c = ThemeManager.CurrentCharacter;
        AnimateScale(fe, c.HoverScale, c.HoverDurationMs, c.MotionStyle);
    }

    private static void OnMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        var c = ThemeManager.CurrentCharacter;
        AnimateScale(fe, 1.0, Math.Max(90, c.HoverDurationMs + 20), c.MotionStyle);
    }

    private static void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || !fe.IsEnabled) return;
        var c = ThemeManager.CurrentCharacter;
        AnimateScale(fe, c.PressScale, Math.Max(45, c.HoverDurationMs / 2), SkinMotionStyle.Snappy);
    }

    private static void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        var c = ThemeManager.CurrentCharacter;
        var target = fe.IsEnabled && fe.IsMouseOver ? c.HoverScale : 1.0;
        AnimateScale(fe, target, Math.Max(80, c.HoverDurationMs), c.MotionStyle);
    }

    private static void OnControlIsEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        if (e.NewValue is false)
        {
            AnimateScale(fe, 1.0, 90, SkinMotionStyle.Smooth);
        }
    }

    private static void AnimateScale(FrameworkElement fe, double targetScale, int durationMs, SkinMotionStyle style)
    {
        // Respect any non-ScaleTransform already applied by a view.
        if (fe.RenderTransform is not null &&
            fe.RenderTransform is not ScaleTransform &&
            fe.RenderTransform != Transform.Identity)
        {
            return;
        }

        if (fe.RenderTransform is not ScaleTransform scale || scale.IsFrozen)
        {
            fe.RenderTransformOrigin = new Point(0.5, 0.5);
            scale = new ScaleTransform(1.0, 1.0);
            fe.RenderTransform = scale;
        }

        var anim = new DoubleAnimation(targetScale, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = ThemeManager.CreateEasing(style),
        };

        scale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }
}
