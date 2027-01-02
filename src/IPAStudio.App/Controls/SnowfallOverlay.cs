using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using IPAStudio.App.Services;

namespace IPAStudio.App.Controls;

/// <summary>
/// Full-window interactive snowfall overlay with multi-layer depth parallax,
/// soft glow rendering, theme-adaptive crystal tints, and smooth cursor physics
/// (radial repulsion + velocity swirl wake). Completely non-interactive and
/// auto-pauses when disabled or minimized.
/// </summary>
public sealed class SnowfallOverlay : FrameworkElement
{
    public static readonly DependencyProperty IsSnowEnabledProperty =
        DependencyProperty.Register(
            nameof(IsSnowEnabled),
            typeof(bool),
            typeof(SnowfallOverlay),
            new FrameworkPropertyMetadata(false, OnIsSnowEnabledChanged));

    public bool IsSnowEnabled
    {
        get => (bool)GetValue(IsSnowEnabledProperty);
        set => SetValue(IsSnowEnabledProperty, value);
    }

    private struct Snowflake
    {
        public double X;
        public double Y;
        public double Vx;       // Extra velocity from cursor interaction / breeze
        public double Vy;
        public double BaseSpeedY;
        public double BaseDriftX;
        public double Radius;
        public double Opacity;
        public byte OpacityBucket; // 0..3 index into pre-baked frozen brushes
        public double SwayPhase;
        public double SwayFreq;
        public double SwayAmp;
        public double Angle;
        public double SpinSpeed;
        public int Layer;       // 0 = far, 1 = mid, 2 = near
        public bool IsCrystal;  // Draw delicate 6-ray star glint
        public bool UsesAccent; // Subtle skin-accent shimmer flake
    }

    private const int FlakeCount = 96;
    private const int OpacityBuckets = 4;
    private readonly Snowflake[] _flakes = new Snowflake[FlakeCount];
    private readonly Random _rng = new(2027);
    private readonly Stopwatch _clock = new();
    private TimeSpan _lastFrameTime;
    private bool _initialized;
    private bool _isRenderingHooked;
    private double _globalTime;
    private double _renderOpacity;

    // Cursor state (in this overlay's coordinates)
    private bool _cursorInside;
    private bool _hasCursorSample;
    private Point _cursorPos;
    private Point _lastCursorSamplePos;
    private Vector _cursorVel;
    private double _cursorIdleSeconds;

    // Theme-adaptive pre-baked brushes across 4 opacity buckets (zero per-frame PushOpacity / allocations)
    private readonly Brush[] _farBrushes = new Brush[OpacityBuckets];
    private readonly Brush[] _midBrushes = new Brush[OpacityBuckets];
    private readonly Brush[] _nearGlowBrushes = new Brush[OpacityBuckets];
    private readonly Brush[] _nearCoreBrushes = new Brush[OpacityBuckets];
    private readonly Brush[] _accentBrushes = new Brush[OpacityBuckets];
    private readonly Pen[] _crystalPens = new Pen[OpacityBuckets];
    private readonly Pen[] _crystalAccentPens = new Pen[OpacityBuckets];

    public SnowfallOverlay()
    {
        IsHitTestVisible = false;
        Focusable = false;
        Opacity = 0;
        Visibility = Visibility.Collapsed;

        RebuildThemeBrushes();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
    }

    private static void OnIsSnowEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SnowfallOverlay overlay)
            overlay.UpdateActiveState((bool)e.NewValue);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ThemeManager.ThemeChanged -= OnThemeChanged;
        ThemeManager.ThemeChanged += OnThemeChanged;
        RebuildThemeBrushes();
        if (Window.GetWindow(this) is Window win)
        {
            win.StateChanged -= OnWindowStateChanged;
            win.StateChanged += OnWindowStateChanged;
        }
        UpdateActiveState(IsSnowEnabled);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        StopRenderingLoop();
        ThemeManager.ThemeChanged -= OnThemeChanged;
        if (Window.GetWindow(this) is Window win)
            win.StateChanged -= OnWindowStateChanged;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        UpdateActiveState(IsSnowEnabled);
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        Dispatcher.InvokeAsync(RebuildThemeBrushes);
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;

        if (!_initialized)
        {
            SeedFlakes(ActualWidth, ActualHeight, randomY: true);
            _initialized = true;
        }
        else if (e.PreviousSize.Width > 0 && e.PreviousSize.Height > 0)
        {
            var sx = e.NewSize.Width / e.PreviousSize.Width;
            var sy = e.NewSize.Height / e.PreviousSize.Height;
            for (var i = 0; i < _flakes.Length; i++)
            {
                _flakes[i].X = Math.Clamp(_flakes[i].X * sx, -20, ActualWidth + 20);
                _flakes[i].Y = Math.Clamp(_flakes[i].Y * sy, -20, ActualHeight + 20);
            }
        }
    }

    /// <summary>Feeds pointer position in overlay coordinates for smooth snow reaction.</summary>
    public void UpdateCursor(Point position)
    {
        if (!_cursorInside)
        {
            _lastCursorSamplePos = position;
            _hasCursorSample = true;
            _cursorVel = new Vector(0, 0);
        }

        _cursorPos = position;
        _cursorInside = true;
        _cursorIdleSeconds = 0;
    }

    public void ClearCursor()
    {
        _cursorInside = false;
        _hasCursorSample = false;
        _cursorVel = new Vector(0, 0);
    }

    private void UpdateActiveState(bool enabled)
    {
        var window = Window.GetWindow(this);
        var isMinimized = window?.WindowState == WindowState.Minimized;

        if (enabled && !isMinimized)
        {
            if (!_initialized && ActualWidth > 0 && ActualHeight > 0)
            {
                SeedFlakes(ActualWidth, ActualHeight, randomY: true);
                _initialized = true;
            }

            Visibility = Visibility.Visible;
            StartRenderingLoop();

            var fadeIn = new DoubleAnimation(Opacity, 1.0, TimeSpan.FromMilliseconds(480))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            BeginAnimation(OpacityProperty, fadeIn);
        }
        else if (!enabled)
        {
            if (Visibility == Visibility.Visible)
            {
                var fadeOut = new DoubleAnimation(Opacity, 0.0, TimeSpan.FromMilliseconds(360))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
                };
                fadeOut.Completed += (_, _) =>
                {
                    if (!IsSnowEnabled)
                    {
                        Visibility = Visibility.Collapsed;
                        StopRenderingLoop();
                    }
                };
                BeginAnimation(OpacityProperty, fadeOut);
            }
            else
            {
                StopRenderingLoop();
            }
        }
        else
        {
            // Window minimized — pause rendering loop without resetting opacity.
            StopRenderingLoop();
        }
    }

    private void StartRenderingLoop()
    {
        if (_isRenderingHooked) return;
        _isRenderingHooked = true;
        _clock.Restart();
        _lastFrameTime = TimeSpan.Zero;
        CompositionTarget.Rendering += OnRendering;
    }

    private void StopRenderingLoop()
    {
        if (!_isRenderingHooked) return;
        _isRenderingHooked = false;
        CompositionTarget.Rendering -= OnRendering;
        _clock.Stop();
    }

    private void RebuildThemeBrushes()
    {
        var isLight = ThemeManager.IsLight;
        var accent = ThemeManager.ParseColor(ThemeManager.GetSkin(ThemeManager.CurrentSkinId).ForMode(isLight).Accent);

        // Pre-bake 4 opacity multipliers so OnRender never needs per-flake PushOpacity/Pop calls.
        double[] farAlpha = [0.28, 0.37, 0.45, 0.53];
        double[] midAlpha = [0.45, 0.55, 0.65, 0.75];
        double[] nearAlpha = [0.65, 0.75, 0.85, 0.95];

        if (isLight)
        {
            // Soft glacier-blue + crisp white core so flakes look dreamy on light surfaces.
            for (var i = 0; i < OpacityBuckets; i++)
            {
                _farBrushes[i] = FreezeBrush(ScaleAlpha(Color.FromArgb(145, 118, 152, 194), farAlpha[i]));
                _midBrushes[i] = FreezeBrush(ScaleAlpha(Color.FromArgb(185, 102, 140, 186), midAlpha[i]));
                _nearCoreBrushes[i] = FreezeBrush(ScaleAlpha(Color.FromArgb(230, 255, 255, 255), nearAlpha[i]));
                _nearGlowBrushes[i] = FreezeGlow(
                    ScaleAlpha(Color.FromArgb(135, 110, 154, 206), nearAlpha[i]),
                    Color.FromArgb(0, 110, 154, 206));
                _accentBrushes[i] = FreezeBrush(ScaleAlpha(Color.FromArgb(175, accent.R, accent.G, accent.B), nearAlpha[i]));
                _crystalPens[i] = FreezePen(ScaleAlpha(Color.FromArgb(150, 96, 134, 180), nearAlpha[i]), 0.9);
                _crystalAccentPens[i] = FreezePen(ScaleAlpha(Color.FromArgb(145, accent.R, accent.G, accent.B), nearAlpha[i]), 0.9);
            }
        }
        else
        {
            // Luminous icy white + subtle frost halo on dark themes.
            var accR = (byte)Math.Min(255, accent.R + 65);
            var accG = (byte)Math.Min(255, accent.G + 65);
            var accB = (byte)Math.Min(255, accent.B + 65);
            var cryR = (byte)Math.Min(255, accent.R + 55);
            var cryG = (byte)Math.Min(255, accent.G + 55);
            var cryB = (byte)Math.Min(255, accent.B + 55);

            for (var i = 0; i < OpacityBuckets; i++)
            {
                _farBrushes[i] = FreezeBrush(ScaleAlpha(Color.FromArgb(115, 215, 232, 255), farAlpha[i]));
                _midBrushes[i] = FreezeBrush(ScaleAlpha(Color.FromArgb(175, 235, 245, 255), midAlpha[i]));
                _nearCoreBrushes[i] = FreezeBrush(ScaleAlpha(Color.FromArgb(235, 250, 253, 255), nearAlpha[i]));
                _nearGlowBrushes[i] = FreezeGlow(
                    ScaleAlpha(Color.FromArgb(115, 198, 224, 255), nearAlpha[i]),
                    Color.FromArgb(0, 198, 224, 255));
                _accentBrushes[i] = FreezeBrush(ScaleAlpha(Color.FromArgb(185, accR, accG, accB), nearAlpha[i]));
                _crystalPens[i] = FreezePen(ScaleAlpha(Color.FromArgb(165, 232, 244, 255), nearAlpha[i]), 0.9);
                _crystalAccentPens[i] = FreezePen(ScaleAlpha(Color.FromArgb(150, cryR, cryG, cryB), nearAlpha[i]), 0.9);
            }
        }

        _renderOpacity = isLight ? 0.9 : 0.95;
        InvalidateVisual();
    }

    private static Color ScaleAlpha(Color c, double factor) =>
        Color.FromArgb((byte)Math.Clamp((int)Math.Round(c.A * factor), 0, 255), c.R, c.G, c.B);

    private void SeedFlakes(double width, double height, bool randomY)
    {
        for (var i = 0; i < _flakes.Length; i++)
        {
            _flakes[i] = CreateFlake(width, height, randomY);
        }
    }

    private Snowflake CreateFlake(double width, double height, bool randomY)
    {
        var roll = _rng.NextDouble();
        var layer = roll < 0.45 ? 0 : (roll < 0.80 ? 1 : 2);

        double radius, speedY, opacity, swayAmp, swayFreq;
        switch (layer)
        {
            case 0: // Far background dust
                radius = 1.1 + _rng.NextDouble() * 1.1;
                speedY = 16 + _rng.NextDouble() * 16;
                opacity = 0.28 + _rng.NextDouble() * 0.25;
                swayAmp = 8 + _rng.NextDouble() * 10;
                swayFreq = 0.55 + _rng.NextDouble() * 0.45;
                break;
            case 1: // Mid layer gentle flakes
                radius = 2.0 + _rng.NextDouble() * 1.5;
                speedY = 28 + _rng.NextDouble() * 24;
                opacity = 0.45 + _rng.NextDouble() * 0.30;
                swayAmp = 14 + _rng.NextDouble() * 14;
                swayFreq = 0.70 + _rng.NextDouble() * 0.55;
                break;
            default: // Near luminous flakes
                radius = 3.1 + _rng.NextDouble() * 2.2;
                speedY = 44 + _rng.NextDouble() * 32;
                opacity = 0.65 + _rng.NextDouble() * 0.30;
                swayAmp = 20 + _rng.NextDouble() * 20;
                swayFreq = 0.85 + _rng.NextDouble() * 0.60;
                break;
        }

        return new Snowflake
        {
            X = _rng.NextDouble() * (width + 40) - 20,
            Y = randomY ? _rng.NextDouble() * height : -12 - _rng.NextDouble() * 40,
            Vx = 0,
            Vy = 0,
            BaseSpeedY = speedY,
            BaseDriftX = (_rng.NextDouble() - 0.38) * 14.0, // Subtle natural breeze
            Radius = radius,
            Opacity = opacity,
            OpacityBucket = (byte)_rng.Next(OpacityBuckets),
            SwayPhase = _rng.NextDouble() * Math.PI * 2.0,
            SwayFreq = swayFreq,
            SwayAmp = swayAmp,
            Angle = _rng.NextDouble() * Math.PI * 2.0,
            SpinSpeed = (_rng.NextDouble() - 0.5) * 1.2,
            Layer = layer,
            IsCrystal = layer == 2 && _rng.NextDouble() < 0.38,
            UsesAccent = _rng.NextDouble() < 0.14,
        };
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0) return;

        if (!_initialized)
        {
            SeedFlakes(width, height, randomY: true);
            _initialized = true;
        }

        var now = _clock.Elapsed;
        var dt = (now - _lastFrameTime).TotalSeconds;
        _lastFrameTime = now;

        // Clamp delta-time so background stalls or sleep never launch flakes off-screen.
        if (dt <= 0) return;
        if (dt > 0.05) dt = 0.05;

        _globalTime += dt;
        _cursorIdleSeconds += dt;

        // Frame-rate-independent cursor velocity (px/frame normalized to 60Hz) so 1000Hz mice
        // and 60Hz trackpads create identical, silky snow swirl wakes.
        if (_cursorInside && _hasCursorSample)
        {
            var rawVx = (_cursorPos.X - _lastCursorSamplePos.X) / Math.Max(dt * 60.0, 0.25);
            var rawVy = (_cursorPos.Y - _lastCursorSamplePos.Y) / Math.Max(dt * 60.0, 0.25);
            _lastCursorSamplePos = _cursorPos;
            var blend = 1.0 - Math.Pow(0.08, dt);
            _cursorVel = new Vector(
                _cursorVel.X + (Math.Clamp(rawVx, -65, 65) - _cursorVel.X) * blend,
                _cursorVel.Y + (Math.Clamp(rawVy, -65, 65) - _cursorVel.Y) * blend);
        }
        else
        {
            var velDecay = Math.Pow(0.06, dt);
            _cursorVel *= velDecay;
        }

        var interactRadius = 185.0;
        var interactRadiusSq = interactRadius * interactRadius;
        var cursorSpeed = _cursorVel.Length;
        var windPulse = Math.Sin(_globalTime * 0.28) * 8.0; // Slow atmospheric breeze shift

        // Gentle air resistance so displaced flakes glide smoothly instead of snapping back.
        var dragFactor = Math.Pow(0.28, dt);
        const double maxExtraVel = 420.0;

        for (var i = 0; i < _flakes.Length; i++)
        {
            ref var f = ref _flakes[i];

            var swayX = Math.Sin(_globalTime * f.SwayFreq + f.SwayPhase) * f.SwayAmp;

            // Smooth interactive cursor repulsion + velocity wake + subtle swirl.
            if (_cursorInside && _cursorIdleSeconds < 8.0)
            {
                var dx = f.X - _cursorPos.X;
                var dy = f.Y - _cursorPos.Y;
                var distSq = dx * dx + dy * dy;

                if (distSq < interactRadiusSq && distSq > 0.25)
                {
                    var dist = Math.Sqrt(distSq);
                    var falloff = 1.0 - (dist / interactRadius);
                    // Smooth falloff that stays strong across the inner 60% of the aura
                    var smooth = falloff * (0.45 + 0.55 * falloff);
                    var depthFactor = f.Layer == 2 ? 1.2 : (f.Layer == 1 ? 0.92 : 0.6);
                    var idleFade = _cursorIdleSeconds <= 2.5 ? 1.0 : Math.Clamp(1.0 - ((_cursorIdleSeconds - 2.5) / 5.5), 0.0, 1.0);

                    // Radial push parting snowflakes cleanly around the cursor
                    var nx = dx / dist;
                    var ny = dy / dist;
                    var pushStrength = (380.0 + Math.Min(cursorSpeed * 18.0, 720.0)) * smooth * depthFactor * idleFade;
                    f.Vx += nx * pushStrength * dt;
                    f.Vy += ny * pushStrength * dt * 0.85;

                    // Velocity wake & gentle swirl following cursor movement direction
                    if (cursorSpeed > 0.35)
                    {
                        f.Vx += _cursorVel.X * smooth * 22.0 * depthFactor * dt;
                        f.Vy += _cursorVel.Y * smooth * 14.0 * depthFactor * dt;

                        // Subtle tangential curl so flakes arc gracefully around the pointer
                        var swirl = Math.Min(cursorSpeed * 6.5, 180.0) * smooth * depthFactor * dt;
                        f.Vx += -ny * swirl * (f.Layer == 1 ? -0.35 : 0.35);
                        f.Vy += nx * swirl * (f.Layer == 1 ? -0.35 : 0.35);
                    }
                }
            }

            // Air resistance smoothly returns flakes to natural drift.
            f.Vx = Math.Clamp(f.Vx * dragFactor, -maxExtraVel, maxExtraVel);
            f.Vy = Math.Clamp(f.Vy * dragFactor, -maxExtraVel, maxExtraVel);

            // Advance position.
            f.X += (f.BaseDriftX + windPulse * (0.4 + f.Layer * 0.3) + swayX * 0.6 + f.Vx) * dt;
            f.Y += (f.BaseSpeedY + f.Vy) * dt;
            f.Angle += (f.SpinSpeed + (Math.Abs(f.Vx) + Math.Abs(f.Vy)) * 0.012) * dt;

            // Wrap horizontally & respawn at top seamlessly.
            if (f.X < -24) f.X = width + 18;
            else if (f.X > width + 24) f.X = -18;

            if (f.Y > height + 24)
            {
                f = CreateFlake(width, height, randomY: false);
            }
            else if (f.Y < -60)
            {
                f.Y = height + 16;
            }
        }

        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (!_initialized || ActualWidth <= 0 || ActualHeight <= 0) return;

        dc.PushOpacity(_renderOpacity);

        for (var i = 0; i < _flakes.Length; i++)
        {
            ref readonly var f = ref _flakes[i];
            var center = new Point(f.X, f.Y);
            var b = f.OpacityBucket;

            if (f.IsCrystal)
            {
                DrawCrystal(dc, center, f.Radius * 1.55, f.Angle, f.UsesAccent ? _crystalAccentPens[b] : _crystalPens[b]);
            }
            else if (f.Layer == 2)
            {
                // Soft luminous halo + crisp core for foreground snow
                dc.DrawEllipse(_nearGlowBrushes[b], null, center, f.Radius * 2.1, f.Radius * 2.1);
                dc.DrawEllipse(f.UsesAccent ? _accentBrushes[b] : _nearCoreBrushes[b], null, center, f.Radius * 0.72, f.Radius * 0.72);
            }
            else if (f.Layer == 1)
            {
                dc.DrawEllipse(f.UsesAccent ? _accentBrushes[b] : _midBrushes[b], null, center, f.Radius, f.Radius);
            }
            else
            {
                dc.DrawEllipse(_farBrushes[b], null, center, f.Radius, f.Radius);
            }
        }

        dc.Pop();
    }

    private static void DrawCrystal(DrawingContext dc, Point center, double r, double angle, Pen pen)
    {
        for (var k = 0; k < 3; k++)
        {
            var a = angle + k * (Math.PI / 3.0);
            var dx = Math.Cos(a) * r;
            var dy = Math.Sin(a) * r;
            dc.DrawLine(pen, new Point(center.X - dx, center.Y - dy), new Point(center.X + dx, center.Y + dy));
        }
    }

    private static Brush FreezeBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    private static Brush FreezeGlow(Color inner, Color outer)
    {
        var g = new RadialGradientBrush(inner, outer);
        g.Freeze();
        return g;
    }

    private static Pen FreezePen(Color color, double thickness)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        var p = new Pen(b, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        p.Freeze();
        return p;
    }
}
