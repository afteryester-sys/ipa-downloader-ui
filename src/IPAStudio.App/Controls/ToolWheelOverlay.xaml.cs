using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using IPAStudio.App.Services;
using IPAStudio.App.ViewModels;
using IPAStudio.Core.Localization;
using AppPage = IPAStudio.App.ViewModels.Page;

namespace IPAStudio.App.Controls;

/// <summary>
/// Dual-mode 2-layer radial quick tool switcher:
///   1. Apple Liquid mode (default): compact 6-sector wheel (5 pinned primary tools + "More" folder)
///      that flows like a liquid droplet directly out of the top-right tools icon.
///   2. Fullscreen GTA mode (secondary): large centered radial wheel with subtle dimmed backdrop.
/// Clicking "More" smoothly switches to Layer 2 (Ringtones, Converter, Statistics, IPA Library);
/// clicking the center hub on Layer 2 returns to Layer 1.
/// </summary>
public partial class ToolWheelOverlay : UserControl
{
    private sealed record ToolSectorDef(
        AppPage TargetPage,
        string LabelKey,
        string Glyph,
        bool IsMoreLayer = false);

    private sealed class SectorVisual
    {
        public required ToolSectorDef Def { get; init; }
        public required Canvas Group { get; init; }
        public required Path Wedge { get; init; }
        public required TextBlock Icon { get; init; }
        public required TextBlock Label { get; init; }
        public required Ellipse ActiveDot { get; init; }
        public required TranslateTransform PopTransform { get; init; }
        public required double PopDx { get; init; }
        public required double PopDy { get; init; }
    }

    private const double Cx = 210.0;
    private const double Cy = 210.0;
    private const double OuterR = 178.0;
    private const double InnerR = 72.0;
    private const double GapDeg = 3.6;

    private List<ToolSectorDef> _activeSectors = new();
    private double _stepDeg = 60.0;
    private int _currentLayer; // 0 = Primary + More, 1 = Secondary tools
    private int _layerTransitionSeq;
    private IReadOnlyList<string>? _pinnedIds;

    private readonly List<SectorVisual> _visuals = new();

    private bool _isOpen;
    private bool _isLiquidMode = true;
    private bool _isHoldMode;
    private AppPage _currentPage = AppPage.Devices;
    private int _hoveredIndex = -1; // -1 = neutral, -2 = center Home, 0..6 = tool
    private Point _wheelCenter;
    private Point _buttonCenter;
    private double _currentArcAngle;
    private bool _liquidAnimating;
    private bool _liquidOpening;
    private readonly Stopwatch _liquidClock = new();

    public bool IsOpen => _isOpen;
    public bool IsLiquidMode => _isLiquidMode;
    public bool IsHoldMode
    {
        get => _isHoldMode;
        set => _isHoldMode = value;
    }

    public event EventHandler<AppPage>? PageSelected;
    public event EventHandler? Closed;

    public ToolWheelOverlay()
    {
        InitializeComponent();
        RebuildSectorsForLayer(layer: 0, animate: false);
        Unloaded += (_, _) => StopLiquidAnimation();
    }

    private void ResetLayerTransforms()
    {
        _layerTransitionSeq++;
        SectorsHost.BeginAnimation(OpacityProperty, null);
        SectorsHost.Opacity = 1.0;
        SectorsLayerScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        SectorsLayerScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        SectorsLayerScale.ScaleX = 1.0;
        SectorsLayerScale.ScaleY = 1.0;
        SectorsLayerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        SectorsLayerRotate.Angle = 0.0;
    }

    private void SwitchLayerSmoothly(int targetLayer)
    {
        if (targetLayer == _currentLayer) return;

        var seq = ++_layerTransitionSeq;
        var goingDeeper = targetLayer > _currentLayer;
        var exitAngle = goingDeeper ? -18.0 : 18.0;
        var enterAngle = goingDeeper ? 20.0 : -20.0;

        var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };
        var exitDur = TimeSpan.FromMilliseconds(125);

        PointerArc.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(90)));

        // Subtle tactile press on center hub during layer handoff
        HubScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.91, TimeSpan.FromMilliseconds(110)) { EasingFunction = easeIn });
        HubScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.91, TimeSpan.FromMilliseconds(110)) { EasingFunction = easeIn });

        SectorsLayerScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.87, exitDur) { EasingFunction = easeIn });
        SectorsLayerScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.87, exitDur) { EasingFunction = easeIn });
        SectorsLayerRotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(exitAngle, exitDur) { EasingFunction = easeIn });

        var fadeOut = new DoubleAnimation(0.0, exitDur) { EasingFunction = easeIn };
        fadeOut.Completed += (_, _) =>
        {
            if (seq != _layerTransitionSeq || !_isOpen) return;

            RebuildSectorsForLayer(targetLayer, animate: false);

            var enterRotEase = new CubicEase { EasingMode = EasingMode.EaseOut };
            var enterScaleEase = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.18 };
            var enterDur = TimeSpan.FromMilliseconds(260);
            var fadeDur = TimeSpan.FromMilliseconds(190);

            SectorsLayerRotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(enterAngle, 0.0, enterDur) { EasingFunction = enterRotEase });
            SectorsLayerScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.85, 1.0, enterDur) { EasingFunction = enterScaleEase });
            SectorsLayerScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.85, 1.0, enterDur) { EasingFunction = enterScaleEase });
            SectorsHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, fadeDur) { EasingFunction = enterRotEase });

            // Spring hub cleanly back to resting size with updated layer glyph/label
            var hubSpring = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.22 };
            HubScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.91, 1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = hubSpring });
            HubScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.91, 1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = hubSpring });
        };
        SectorsHost.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void RebuildSectorsForLayer(int layer, bool animate)
    {
        _currentLayer = layer;
        var (primary, secondary) = HomeToolsRegistry.ResolveSplit(_pinnedIds);

        _activeSectors = new List<ToolSectorDef>();
        if (layer == 0)
        {
            foreach (var t in primary)
                _activeSectors.Add(new ToolSectorDef(t.TargetPage, t.ShortTitleKey, t.Glyph));
            if (secondary.Count > 0)
                _activeSectors.Add(new ToolSectorDef(AppPage.Devices, "L.ToolWheel.Short.More", "\uF0E2", IsMoreLayer: true));
        }
        else
        {
            foreach (var t in secondary)
                _activeSectors.Add(new ToolSectorDef(t.TargetPage, t.ShortTitleKey, t.Glyph));
        }

        _stepDeg = _activeSectors.Count > 0 ? 360.0 / _activeSectors.Count : 60.0;
        _hoveredIndex = -1;
        BuildWheelGeometry();

        foreach (var v in _visuals)
        {
            v.Label.Text = v.Def.IsMoreLayer
                ? $"{Loc.Get(v.Def.LabelKey)} ({secondary.Count})"
                : Loc.Get(v.Def.LabelKey);
            v.ActiveDot.Opacity = !v.Def.IsMoreLayer && v.Def.TargetPage == _currentPage ? 1.0 : 0.0;
        }

        if (animate)
        {
            for (var i = 0; i < _visuals.Count; i++)
            {
                var g = _visuals[i].Group;
                g.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(160))
                {
                    BeginTime = TimeSpan.FromMilliseconds(16 * i),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                });
            }
        }

        ApplyHoverVisuals(-1);
    }

    private void BuildWheelGeometry()
    {
        SectorsHost.Children.Clear();
        _visuals.Clear();

        if (_activeSectors.Count == 0) return;

        // Build inner magnetic pointer arc at r = 64
        const double arcR = 64.0;
        var span = Math.Min(56.0, _stepDeg * 0.56);
        var p1 = Polar(arcR, -90 - span / 2);
        var p2 = Polar(arcR, -90 + span / 2);
        var arcGeo = new StreamGeometry();
        using (var ctx = arcGeo.Open())
        {
            ctx.BeginFigure(p1, isFilled: false, isClosed: false);
            ctx.ArcTo(p2, new Size(arcR, arcR), 0, isLargeArc: false, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: true);
        }
        arcGeo.Freeze();
        PointerArc.Data = arcGeo;

        for (var i = 0; i < _activeSectors.Count; i++)
        {
            var def = _activeSectors[i];
            var centerDeg = -90.0 + i * _stepDeg;
            var rad = centerDeg * Math.PI / 180.0;

            var pop = new TranslateTransform(0, 0);
            var group = new Canvas
            {
                Width = 420,
                Height = 420,
                Background = Brushes.Transparent,
                RenderTransform = pop,
                Cursor = Cursors.Hand,
                IsHitTestVisible = true,
            };

            var wedge = new Path
            {
                Data = BuildSectorGeometry(i),
                StrokeThickness = 1.25,
                StrokeLineJoin = PenLineJoin.Round,
                Cursor = Cursors.Hand,
            };
            wedge.SetResourceReference(Shape.FillProperty, "Brush.Surface");
            wedge.SetResourceReference(Shape.StrokeProperty, "Brush.Border");
            var capturedIndex = i;
            wedge.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                SelectIndex(capturedIndex);
            };
            group.Children.Add(wedge);

            // Icon + label inside wedge
            var iconPos = Polar(128.0, centerDeg);
            var icon = new TextBlock
            {
                Text = def.Glyph,
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 20,
                Width = 36,
                TextAlignment = TextAlignment.Center,
                IsHitTestVisible = false,
            };
            icon.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
            Canvas.SetLeft(icon, iconPos.X - 18);
            Canvas.SetTop(icon, iconPos.Y - 22);
            group.Children.Add(icon);

            var label = new TextBlock
            {
                Text = Loc.Get(def.LabelKey),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Width = 92,
                TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsHitTestVisible = false,
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextMuted");
            Canvas.SetLeft(label, iconPos.X - 46);
            Canvas.SetTop(label, iconPos.Y + 4);
            group.Children.Add(label);

            // Active page dot on outer rim
            var dotPos = Polar(165.0, centerDeg);
            var dot = new Ellipse
            {
                Width = 6.5,
                Height = 6.5,
                Opacity = 0,
                IsHitTestVisible = false,
            };
            dot.SetResourceReference(Shape.FillProperty, "Brush.Accent");
            Canvas.SetLeft(dot, dotPos.X - 3.25);
            Canvas.SetTop(dot, dotPos.Y - 3.25);
            group.Children.Add(dot);

            SectorsHost.Children.Add(group);
            _visuals.Add(new SectorVisual
            {
                Def = def,
                Group = group,
                Wedge = wedge,
                Icon = icon,
                Label = label,
                ActiveDot = dot,
                PopTransform = pop,
                PopDx = Math.Cos(rad) * 7.5,
                PopDy = Math.Sin(rad) * 7.5,
            });
        }
    }

    private Geometry BuildSectorGeometry(int index)
    {
        var centerDeg = -90.0 + index * _stepDeg;
        var half = _stepDeg / 2.0;
        var startOuter = centerDeg - half + GapDeg / 2.0;
        var endOuter = centerDeg + half - GapDeg / 2.0;
        var innerGap = GapDeg * (OuterR / InnerR) * 0.52;
        var startInner = centerDeg - half + innerGap / 2.0;
        var endInner = centerDeg + half - innerGap / 2.0;

        var p1 = Polar(OuterR, startOuter);
        var p2 = Polar(OuterR, endOuter);
        var p3 = Polar(InnerR, endInner);
        var p4 = Polar(InnerR, startInner);
        var isLargeArc = (endOuter - startOuter) > 180.0;

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(p1, isFilled: true, isClosed: true);
            ctx.ArcTo(p2, new Size(OuterR, OuterR), 0, isLargeArc: isLargeArc, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: true);
            ctx.LineTo(p3, isStroked: true, isSmoothJoin: true);
            ctx.ArcTo(p4, new Size(InnerR, InnerR), 0, isLargeArc: isLargeArc, SweepDirection.Counterclockwise, isStroked: true, isSmoothJoin: true);
        }
        geo.Freeze();
        return geo;
    }

    private static Point Polar(double r, double deg)
    {
        var rad = deg * Math.PI / 180.0;
        return new Point(Cx + r * Math.Cos(rad), Cy + r * Math.Sin(rad));
    }

    /// <summary>Opens the radial wheel in either Apple Liquid mode or Fullscreen GTA mode.</summary>
    public void Open(bool isLiquidMode, Point buttonCenter, AppPage currentPage, bool holdMode, Size hostSize, IReadOnlyList<string>? pinnedHomeTools = null)
    {
        _isLiquidMode = isLiquidMode;
        _isHoldMode = holdMode;
        _currentPage = currentPage;
        _buttonCenter = buttonCenter;
        _pinnedIds = pinnedHomeTools;
        _isOpen = true;
        _hoveredIndex = -1;

        ResetLayerTransforms();
        RebuildSectorsForLayer(layer: 0, animate: false);

        Visibility = Visibility.Visible;

        var hostW = hostSize.Width > 100 ? hostSize.Width : 1120;
        var hostH = hostSize.Height > 100 ? hostSize.Height : 760;

        if (_isLiquidMode)
        {
            const double size = 336.0;
            WheelStage.Width = size;
            WheelStage.Height = size;
            WheelHub.Width = 94;
            WheelHub.Height = 94;
            WheelHub.CornerRadius = new CornerRadius(47);
            LiquidHalo.Visibility = Visibility.Visible;
            GtaHintPill.Visibility = Visibility.Collapsed;
            BackdropBorder.Background = Brushes.Transparent;
            BackdropBorder.Opacity = 0;

            var cx = Math.Min(hostW - (size / 2 + 18), Math.Max(size / 2 + 18, buttonCenter.X - 84));
            var cy = Math.Min(hostH - (size / 2 + 18), buttonCenter.Y + 176);
            _wheelCenter = new Point(cx, cy);

            var stageLeft = cx - size / 2;
            var stageTop = cy - size / 2;
            Canvas.SetLeft(WheelStage, stageLeft);
            Canvas.SetTop(WheelStage, stageTop);

            // Origin points straight back to the Tools button so the wheel flows out of it!
            var ox = (buttonCenter.X - stageLeft) / size;
            var oy = (buttonCenter.Y - stageTop) / size;
            WheelStage.RenderTransformOrigin = new Point(ox, oy);

            StartLiquidAnimation(opening: true);

            var spring = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.24 };
            var fadeEase = new CubicEase { EasingMode = EasingMode.EaseOut };
            WheelScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.24, 1.0, TimeSpan.FromMilliseconds(360)) { EasingFunction = spring });
            WheelScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.24, 1.0, TimeSpan.FromMilliseconds(360)) { EasingFunction = spring });
            WheelStage.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(180)) { BeginTime = TimeSpan.FromMilliseconds(35), EasingFunction = fadeEase });
        }
        else
        {
            const double size = 420.0;
            WheelStage.Width = size;
            WheelStage.Height = size;
            WheelHub.Width = 116;
            WheelHub.Height = 116;
            WheelHub.CornerRadius = new CornerRadius(58);
            LiquidHalo.Visibility = Visibility.Collapsed;
            GtaHintPill.Visibility = Visibility.Visible;
            GtaHintText.Text = holdMode ? Loc.Get("L.ToolWheel.GtaHoldHint") : Loc.Get("L.ToolWheel.GtaHint");

            var isDark = IsDarkTheme();
            BackdropBorder.Background = new SolidColorBrush(isDark
                ? Color.FromArgb(0x88, 0x06, 0x08, 0x0C)
                : Color.FromArgb(0x42, 0x0F, 0x17, 0x2A));
            BackdropBorder.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));

            _wheelCenter = new Point(hostW / 2.0, hostH / 2.0);
            Canvas.SetLeft(WheelStage, _wheelCenter.X - size / 2);
            Canvas.SetTop(WheelStage, _wheelCenter.Y - size / 2);
            WheelStage.RenderTransformOrigin = new Point(0.5, 0.5);

            var spring = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.20 };
            var fadeEase = new CubicEase { EasingMode = EasingMode.EaseOut };
            WheelScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.86, 1.0, TimeSpan.FromMilliseconds(260)) { EasingFunction = spring });
            WheelScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.86, 1.0, TimeSpan.FromMilliseconds(260)) { EasingFunction = spring });
            WheelStage.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = fadeEase });
            GtaHintPill.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = fadeEase });
        }

        // Subtle crisp staggered sector reveal
        for (var i = 0; i < _visuals.Count; i++)
        {
            var g = _visuals[i].Group;
            var delay = TimeSpan.FromMilliseconds((_isLiquidMode ? 45 : 0) + 18 * i);
            g.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(170))
            {
                BeginTime = delay,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
        }

        ApplyHoverVisuals(-1);
    }

    public void Close(bool instant = false)
    {
        if (!_isOpen) return;
        _isOpen = false;
        _isHoldMode = false;

        if (instant)
        {
            ResetLayerTransforms();
            StopLiquidAnimation();
            Visibility = Visibility.Collapsed;
            ApplyHoverVisuals(-1);
            Closed?.Invoke(this, EventArgs.Empty);
            return;
        }

        var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };
        if (_isLiquidMode)
        {
            StartLiquidAnimation(opening: false);
            var scaleOut = new DoubleAnimation(0.24, TimeSpan.FromMilliseconds(180)) { EasingFunction = easeIn };
            var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = easeIn };
            fadeOut.Completed += (_, _) =>
            {
                if (!_isOpen) Visibility = Visibility.Collapsed;
            };
            WheelScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleOut);
            WheelScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleOut);
            WheelStage.BeginAnimation(OpacityProperty, fadeOut);
        }
        else
        {
            var scaleOut = new DoubleAnimation(0.88, TimeSpan.FromMilliseconds(150)) { EasingFunction = easeIn };
            var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(140)) { EasingFunction = easeIn };
            fadeOut.Completed += (_, _) =>
            {
                if (!_isOpen) Visibility = Visibility.Collapsed;
            };
            WheelScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleOut);
            WheelScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleOut);
            WheelStage.BeginAnimation(OpacityProperty, fadeOut);
            BackdropBorder.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(140)));
            GtaHintPill.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(120)));
        }

        ApplyHoverVisuals(-1);
        Closed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Updates magnetic polar sector selection from a window-space pointer position.</summary>
    public void UpdatePointer(Point windowPoint)
    {
        if (!_isOpen) return;

        var dx = windowPoint.X - _wheelCenter.X;
        var dy = windowPoint.Y - _wheelCenter.Y;
        var dist = Math.Sqrt(dx * dx + dy * dy);

        var hubRadius = _isLiquidMode ? 48.0 : 60.0;
        var maxRadius = _isLiquidMode ? 195.0 : 250.0;

        if (dist <= hubRadius)
        {
            ApplyHoverVisuals(-2);
            return;
        }

        if (!_isHoldMode && dist > maxRadius)
        {
            ApplyHoverVisuals(-1);
            return;
        }

        if (_activeSectors.Count == 0) return;
        var angle = Math.Atan2(dy, dx) * 180.0 / Math.PI + 90.0;
        if (angle < 0) angle += 360.0;
        var shifted = (angle + _stepDeg / 2.0) % 360.0;
        var idx = (int)Math.Floor(shifted / _stepDeg) % _activeSectors.Count;
        ApplyHoverVisuals(idx);
    }

    public void ClearHover() => ApplyHoverVisuals(-1);

    /// <summary>Activates whatever sector is currently highlighted (or returns false if neutral).</summary>
    public bool CommitHoveredSelection()
    {
        if (_hoveredIndex == -2 || (_hoveredIndex >= 0 && _hoveredIndex < _activeSectors.Count))
        {
            SelectIndex(_hoveredIndex);
            return true;
        }
        return false;
    }

    public void SelectIndex(int index)
    {
        if (index == -2)
        {
            if (_currentLayer == 1)
            {
                _isHoldMode = false;
                SwitchLayerSmoothly(0);
                return;
            }
            Close();
            PageSelected?.Invoke(this, AppPage.Devices);
            return;
        }

        if (index >= 0 && index < _activeSectors.Count)
        {
            var sector = _activeSectors[index];
            if (sector.IsMoreLayer)
            {
                _isHoldMode = false;
                SwitchLayerSmoothly(1);
                return;
            }

            var page = sector.TargetPage;
            Close();
            PageSelected?.Invoke(this, page);
            return;
        }

        Close();
    }

    private void ApplyHoverVisuals(int idx)
    {
        if (_hoveredIndex == idx && idx != -1) return;
        var previous = _hoveredIndex;
        _hoveredIndex = idx;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var popDur = TimeSpan.FromMilliseconds(170);

        for (var i = 0; i < _visuals.Count; i++)
        {
            var v = _visuals[i];
            var isHovered = i == idx;

            if (isHovered)
            {
                v.Wedge.SetResourceReference(Shape.FillProperty, "Brush.Accent");
                v.Wedge.Stroke = new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF));
                v.Icon.Foreground = Brushes.White;
                v.Label.Foreground = Brushes.White;
                v.ActiveDot.Fill = Brushes.White;
                v.PopTransform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(v.PopDx, popDur) { EasingFunction = ease });
                v.PopTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(v.PopDy, popDur) { EasingFunction = ease });
            }
            else if (i == previous || previous == -1)
            {
                v.Wedge.SetResourceReference(Shape.FillProperty, "Brush.Surface");
                v.Wedge.SetResourceReference(Shape.StrokeProperty, "Brush.Border");
                v.Icon.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
                v.Label.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextMuted");
                v.ActiveDot.SetResourceReference(Shape.FillProperty, "Brush.Accent");
                v.PopTransform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, popDur) { EasingFunction = ease });
                v.PopTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, popDur) { EasingFunction = ease });
            }
        }

        if (idx >= 0 && idx < _activeSectors.Count)
        {
            var def = _activeSectors[idx];
            var targetAngle = idx * _stepDeg;
            // Shortest rotational path so arc never spins 300° backwards across 0°
            var delta = ((targetAngle - _currentArcAngle + 540.0) % 360.0) - 180.0;
            var destAngle = _currentArcAngle + delta;
            _currentArcAngle = destAngle;

            PointerArc.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(130)));
            PointerArcRotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(destAngle, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease });

            SetHubStyle(homeHovered: false);
            HubGlyph.Text = def.Glyph;
            HubTitle.Text = Loc.Get(def.LabelKey);
            HubSub.Text = def.IsMoreLayer
                ? Loc.Get("L.ToolWheel.LayerMore")
                : string.Format(Loc.Get("L.ToolWheel.Go"), idx + 1);
        }
        else if (idx == -2)
        {
            PointerArc.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(120)));
            SetHubStyle(homeHovered: true);
            if (_currentLayer == 1)
            {
                HubGlyph.Text = "\uE72B";
                HubTitle.Text = Loc.Get("L.ToolWheel.LayerBack");
                HubSub.Text = Loc.Get("L.ToolWheel.LayerPrimary");
            }
            else
            {
                HubGlyph.Text = "\uE80F";
                HubTitle.Text = Loc.Get("L.ToolWheel.Home");
                HubSub.Text = Loc.Get("L.ToolWheel.Devices");
            }
        }
        else
        {
            PointerArc.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(120)));
            SetHubStyle(homeHovered: false);
            if (_currentLayer == 1)
            {
                HubGlyph.Text = "\uE72B";
                HubTitle.Text = Loc.Get("L.ToolWheel.LayerBack");
                HubSub.Text = Loc.Get("L.ToolWheel.LayerPrimary");
            }
            else
            {
                HubGlyph.Text = "\uE80F";
                HubTitle.Text = Loc.Get("L.ToolWheel.Home");
                HubSub.Text = _currentPage == AppPage.Devices ? Loc.Get("L.ToolWheel.Here") : Loc.Get("L.ToolWheel.Devices");
            }
        }
    }

    private void SetHubStyle(bool homeHovered)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        if (homeHovered)
        {
            WheelHub.SetResourceReference(Border.BackgroundProperty, "Brush.Accent");
            WheelHub.BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF));
            HubGlyph.Foreground = Brushes.White;
            HubTitle.Foreground = Brushes.White;
            HubSub.Foreground = new SolidColorBrush(Color.FromArgb(0xDD, 0xFF, 0xFF, 0xFF));
            HubScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.06, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
            HubScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.06, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
        }
        else
        {
            WheelHub.SetResourceReference(Border.BackgroundProperty, "Brush.Surface");
            WheelHub.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
            HubGlyph.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Accent");
            HubTitle.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
            HubSub.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextMuted");
            HubScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
            HubScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
        }
    }

    // ---- Liquid droplet bridge frame-loop (runs only ~360ms on open / ~190ms on close) ----

    private void StartLiquidAnimation(bool opening)
    {
        StopLiquidAnimation();
        _liquidOpening = opening;
        _liquidAnimating = true;
        _liquidClock.Restart();
        LiquidBridgeCanvas.Opacity = 1;
        CompositionTarget.Rendering += OnLiquidFrame;
    }

    private void StopLiquidAnimation()
    {
        if (!_liquidAnimating) return;
        _liquidAnimating = false;
        CompositionTarget.Rendering -= OnLiquidFrame;
        LiquidBridgeCanvas.Opacity = 0;
    }

    private void OnLiquidFrame(object? sender, EventArgs e)
    {
        var dur = _liquidOpening ? 360.0 : 190.0;
        var raw = Math.Min(1.0, _liquidClock.Elapsed.TotalMilliseconds / dur);
        var p = _liquidOpening ? EaseOutBackSoft(raw) : 1.0 - raw * raw;

        var bx = _buttonCenter.X;
        var by = _buttonCenter.Y;
        var wx = _wheelCenter.X;
        var wy = _wheelCenter.Y;

        var anchorR = _liquidOpening
            ? Math.Max(0, 17.0 * (1.0 - Math.Min(1.0, raw * 1.45)))
            : 16.0 * Math.Sin(raw * Math.PI);

        var neckT = _liquidOpening ? Math.Min(1.0, raw * 1.25) : 1.0 - raw;
        var neckX = bx + (wx - bx) * (neckT * 0.56);
        var neckY = by + (wy - by) * (neckT * 0.56);
        var neckR = _liquidOpening
            ? Math.Max(0, 26.0 * Math.Sin(Math.Min(1.0, raw * 1.3) * Math.PI))
            : Math.Max(0, 22.0 * Math.Sin(raw * Math.PI));

        var mainX = bx + (wx - bx) * Math.Min(1.04, p);
        var mainY = by + (wy - by) * Math.Min(1.04, p);
        var mainR = Math.Max(10.0, 14.0 + 138.0 * Math.Max(0.0, p));

        SetCircle(LiquidAnchor, bx, by, anchorR);
        SetCircle(LiquidNeck, neckX, neckY, neckR);
        SetCircle(LiquidMain, mainX, mainY, mainR);

        var opacity = _liquidOpening
            ? (raw < 0.55 ? 0.92 : Math.Max(0.0, 0.92 * (1.0 - (raw - 0.55) / 0.45)))
            : (raw < 0.25 ? (raw / 0.25) * 0.80 : Math.Max(0.0, 0.80 * (1.0 - (raw - 0.25) / 0.75)));

        LiquidBridgeCanvas.Opacity = opacity;

        if (raw >= 1.0)
            StopLiquidAnimation();
    }

    private static void SetCircle(Ellipse ellipse, double cx, double cy, double r)
    {
        ellipse.Width = r * 2;
        ellipse.Height = r * 2;
        Canvas.SetLeft(ellipse, cx - r);
        Canvas.SetTop(ellipse, cy - r);
    }

    private static double EaseOutBackSoft(double t)
    {
        const double c1 = 1.15;
        const double c3 = c1 + 1.0;
        return 1.0 + c3 * Math.Pow(t - 1.0, 3) + c1 * Math.Pow(t - 1.0, 2);
    }

    private bool IsDarkTheme()
    {
        if (TryFindResource("Brush.Background") is SolidColorBrush b)
            return (b.Color.R * 0.299 + b.Color.G * 0.587 + b.Color.B * 0.114) < 128;
        return false;
    }

    // ---- Pointer Handlers ----

    private void RootGrid_MouseMove(object sender, MouseEventArgs e)
    {
        if (_isOpen)
            UpdatePointer(e.GetPosition(RootGrid));
    }

    private void RootGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_isOpen) return;
        e.Handled = true;
        // Clicking the backdrop dismisses the wheel
        if (_hoveredIndex == -1)
            Close();
        else
            SelectIndex(_hoveredIndex);
    }

    private void WheelHub_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        SelectIndex(-2);
    }
}
