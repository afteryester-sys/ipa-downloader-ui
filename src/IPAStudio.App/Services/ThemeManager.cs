using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using IPAStudio.Core.Localization;

namespace IPAStudio.App.Services;

/// <summary>Easing personality used for hover, press, and radial wave transitions.</summary>
public enum SkinMotionStyle
{
    Smooth,
    Fluid,
    Snappy,
    Bouncy,
    Taut,
}

/// <summary>Geometric, border, glow, and motion character for a skin.</summary>
public sealed record SkinCharacter(
    double CardRadius,
    double ControlRadius,
    double InputRadius,
    double BadgeRadius,
    double CardBorderThickness,
    double ControlBorderThickness,
    double GlowOpacity,
    double GlowBlurRadius,
    double HoverScale,
    double PressScale,
    int WaveDurationMs,
    int WaveRippleDurationMs,
    double WaveRippleLiftPx,
    byte WaveCrestAlphaDark,
    byte WaveCrestAlphaLight,
    int HoverDurationMs,
    SkinMotionStyle MotionStyle);

/// <summary>Complete color palette for a single theme mode (dark or light) of a skin.</summary>
public sealed record SkinPalette(
    string Background,
    string Surface,
    string SurfaceHover,
    string SurfaceActive,
    string Border,
    string Text,
    string TextMuted,
    string Accent,
    string AccentDim,
    string Success,
    string Danger,
    string Warning,
    string Firmware,
    string AccentSoft,
    string SuccessSoft,
    string SuccessOverlay,
    string DangerSoft,
    string WarningSoft,
    string FirmwareSoft,
    string Shadow,
    string Scrim);

/// <summary>Metadata, character, and paired Dark/Light palettes for a selectable UI skin.</summary>
public sealed record SkinDefinition(
    string Id,
    string NameKey,
    string DescKey,
    SkinPalette Dark,
    SkinPalette Light,
    SkinCharacter Character)
{
    public SkinPalette ForMode(bool isLight) => isLight ? Light : Dark;
}

/// <summary>
/// Manages live, restart-free theme (Dark / Light) and Skin switching with a smooth,
/// wave-like radial motion transition across the entire application.
/// </summary>
public static class ThemeManager
{
    public static IReadOnlyList<SkinDefinition> Skins { get; } = new[]
    {
        new SkinDefinition(
            Id: "default",
            NameKey: "L.Skin.Default.Name",
            DescKey: "L.Skin.Default.Desc",
            Dark: new SkinPalette(
                Background: "#101014", Surface: "#212129", SurfaceHover: "#2C2C38", SurfaceActive: "#353544",
                Border: "#3C3C4A", Text: "#EDEDF2", TextMuted: "#9A9AA6",
                Accent: "#0A84FF", AccentDim: "#0A84FF",
                Success: "#30D158", Danger: "#FF453A", Warning: "#FFD60A", Firmware: "#BF5AF2",
                AccentSoft: "#1F0A84FF", SuccessSoft: "#1F30D158", SuccessOverlay: "#CC30D158",
                DangerSoft: "#1FFF453A", WarningSoft: "#1FFFD60A", FirmwareSoft: "#25BF5AF2",
                Shadow: "#000000", Scrim: "#7F000000"),
            Light: new SkinPalette(
                Background: "#F2F2F7", Surface: "#FFFFFF", SurfaceHover: "#E9E9EF", SurfaceActive: "#DFDFE8",
                Border: "#C4C4D0", Text: "#1C1C1E", TextMuted: "#6C6C70",
                Accent: "#007AFF", AccentDim: "#007AFF",
                Success: "#248A3D", Danger: "#D70015", Warning: "#FF9500", Firmware: "#AF52DE",
                AccentSoft: "#22007AFF", SuccessSoft: "#2234C759", SuccessOverlay: "#CC248A3D",
                DangerSoft: "#22FF3B30", WarningSoft: "#22FF9500", FirmwareSoft: "#22AF52DE",
                Shadow: "#000000", Scrim: "#66000000"),
            Character: new SkinCharacter(
                CardRadius: 10, ControlRadius: 8, InputRadius: 8, BadgeRadius: 6,
                CardBorderThickness: 1.0, ControlBorderThickness: 1.0,
                GlowOpacity: 0.0, GlowBlurRadius: 0,
                HoverScale: 1.01, PressScale: 0.95,
                WaveDurationMs: 420, WaveRippleDurationMs: 220, WaveRippleLiftPx: 2.5,
                WaveCrestAlphaDark: 75, WaveCrestAlphaLight: 55,
                HoverDurationMs: 120, MotionStyle: SkinMotionStyle.Smooth)),

        new SkinDefinition(
            Id: "midnight",
            NameKey: "L.Skin.Midnight.Name",
            DescKey: "L.Skin.Midnight.Desc",
            Dark: new SkinPalette(
                Background: "#0D1020", Surface: "#171C33", SurfaceHover: "#202745", SurfaceActive: "#283155",
                Border: "#313B66", Text: "#ECF0FF", TextMuted: "#8F99C2",
                Accent: "#7C6BFF", AccentDim: "#6B57FF",
                Success: "#34D399", Danger: "#FB7185", Warning: "#FBBF24", Firmware: "#C084FC",
                AccentSoft: "#267C6BFF", SuccessSoft: "#2234D399", SuccessOverlay: "#CC34D399",
                DangerSoft: "#22FB7185", WarningSoft: "#22FBBF24", FirmwareSoft: "#28C084FC",
                Shadow: "#050711", Scrim: "#88070A16"),
            Light: new SkinPalette(
                Background: "#EFF1FA", Surface: "#FFFFFF", SurfaceHover: "#E4E8F6", SurfaceActive: "#D8DEEF",
                Border: "#C1C9E4", Text: "#1A1F36", TextMuted: "#5E678A",
                Accent: "#5B46F6", AccentDim: "#4E38E8",
                Success: "#059669", Danger: "#E11D48", Warning: "#D97706", Firmware: "#9333EA",
                AccentSoft: "#205B46F6", SuccessSoft: "#20059669", SuccessOverlay: "#CC059669",
                DangerSoft: "#20E11D48", WarningSoft: "#20D97706", FirmwareSoft: "#229333EA",
                Shadow: "#1A1F36", Scrim: "#660E1224"),
            Character: new SkinCharacter(
                CardRadius: 14, ControlRadius: 10, InputRadius: 10, BadgeRadius: 8,
                CardBorderThickness: 1.2, ControlBorderThickness: 1.2,
                GlowOpacity: 0.38, GlowBlurRadius: 14,
                HoverScale: 1.02, PressScale: 0.95,
                WaveDurationMs: 520, WaveRippleDurationMs: 280, WaveRippleLiftPx: 3.5,
                WaveCrestAlphaDark: 95, WaveCrestAlphaLight: 65,
                HoverDurationMs: 160, MotionStyle: SkinMotionStyle.Fluid)),

        new SkinDefinition(
            Id: "sakura",
            NameKey: "L.Skin.Sakura.Name",
            DescKey: "L.Skin.Sakura.Desc",
            Dark: new SkinPalette(
                Background: "#171117", Surface: "#251B25", SurfaceHover: "#312331", SurfaceActive: "#3D2B3D",
                Border: "#4B354B", Text: "#F9ECF3", TextMuted: "#B69AB0",
                Accent: "#FF6B9E", AccentDim: "#F2568E",
                Success: "#4ADE80", Danger: "#FF5C6C", Warning: "#FBBF24", Firmware: "#E879F9",
                AccentSoft: "#26FF6B9E", SuccessSoft: "#204ADE80", SuccessOverlay: "#CC4ADE80",
                DangerSoft: "#22FF5C6C", WarningSoft: "#20FBBF24", FirmwareSoft: "#26E879F9",
                Shadow: "#0A050A", Scrim: "#8010070F"),
            Light: new SkinPalette(
                Background: "#FBF1F5", Surface: "#FFFFFF", SurfaceHover: "#F5E4EC", SurfaceActive: "#ECD6E0",
                Border: "#DFBFD0", Text: "#2B1823", TextMuted: "#7E5B6E",
                Accent: "#DB3E78", AccentDim: "#C92D67",
                Success: "#15803D", Danger: "#DC2626", Warning: "#D97706", Firmware: "#C026D3",
                AccentSoft: "#1FDB3E78", SuccessSoft: "#2015803D", SuccessOverlay: "#CC15803D",
                DangerSoft: "#20DC2626", WarningSoft: "#20D97706", FirmwareSoft: "#20C026D3",
                Shadow: "#2B1823", Scrim: "#601E0D17"),
            Character: new SkinCharacter(
                CardRadius: 18, ControlRadius: 16, InputRadius: 14, BadgeRadius: 11,
                CardBorderThickness: 1.0, ControlBorderThickness: 1.0,
                GlowOpacity: 0.28, GlowBlurRadius: 12,
                HoverScale: 1.025, PressScale: 0.94,
                WaveDurationMs: 560, WaveRippleDurationMs: 300, WaveRippleLiftPx: 4.0,
                WaveCrestAlphaDark: 90, WaveCrestAlphaLight: 60,
                HoverDurationMs: 190, MotionStyle: SkinMotionStyle.Bouncy)),

        new SkinDefinition(
            Id: "emerald",
            NameKey: "L.Skin.Emerald.Name",
            DescKey: "L.Skin.Emerald.Desc",
            Dark: new SkinPalette(
                Background: "#0D1513", Surface: "#16231F", SurfaceHover: "#1E302A", SurfaceActive: "#263C35",
                Border: "#304C43", Text: "#E8F7F2", TextMuted: "#8BB0A4",
                Accent: "#10B981", AccentDim: "#0EA572",
                Success: "#34D399", Danger: "#F87171", Warning: "#FBBF24", Firmware: "#38BDF8",
                AccentSoft: "#2410B981", SuccessSoft: "#2234D399", SuccessOverlay: "#CC10B981",
                DangerSoft: "#22F87171", WarningSoft: "#22FBBF24", FirmwareSoft: "#2438BDF8",
                Shadow: "#040908", Scrim: "#80050E0C"),
            Light: new SkinPalette(
                Background: "#EEF6F3", Surface: "#FFFFFF", SurfaceHover: "#E1EFEA", SurfaceActive: "#D3E6DF",
                Border: "#B4D1C7", Text: "#11241E", TextMuted: "#4E7266",
                Accent: "#059669", AccentDim: "#047857",
                Success: "#15803D", Danger: "#DC2626", Warning: "#D97706", Firmware: "#0284C7",
                AccentSoft: "#20059669", SuccessSoft: "#2015803D", SuccessOverlay: "#CC059669",
                DangerSoft: "#20DC2626", WarningSoft: "#20D97706", FirmwareSoft: "#200284C7",
                Shadow: "#11241E", Scrim: "#60091A15"),
            Character: new SkinCharacter(
                CardRadius: 12, ControlRadius: 12, InputRadius: 10, BadgeRadius: 9,
                CardBorderThickness: 1.25, ControlBorderThickness: 1.25,
                GlowOpacity: 0.24, GlowBlurRadius: 10,
                HoverScale: 1.015, PressScale: 0.96,
                WaveDurationMs: 440, WaveRippleDurationMs: 240, WaveRippleLiftPx: 2.8,
                WaveCrestAlphaDark: 80, WaveCrestAlphaLight: 58,
                HoverDurationMs: 130, MotionStyle: SkinMotionStyle.Smooth)),

        new SkinDefinition(
            Id: "sunset",
            NameKey: "L.Skin.Sunset.Name",
            DescKey: "L.Skin.Sunset.Desc",
            Dark: new SkinPalette(
                Background: "#17110E", Surface: "#251C17", SurfaceHover: "#31251E", SurfaceActive: "#3D2E25",
                Border: "#4F3B2F", Text: "#FBF1EB", TextMuted: "#B89E8E",
                Accent: "#FF8A3D", AccentDim: "#F27727",
                Success: "#4ADE80", Danger: "#FF5A5F", Warning: "#FCD34D", Firmware: "#F472B6",
                AccentSoft: "#26FF8A3D", SuccessSoft: "#204ADE80", SuccessOverlay: "#CC4ADE80",
                DangerSoft: "#22FF5A5F", WarningSoft: "#22FCD34D", FirmwareSoft: "#26F472B6",
                Shadow: "#0B0603", Scrim: "#80120A06"),
            Light: new SkinPalette(
                Background: "#FBF3EC", Surface: "#FFFFFF", SurfaceHover: "#F4E6D9", SurfaceActive: "#ECD8C6",
                Border: "#DFC3AB", Text: "#2B1B11", TextMuted: "#7E624F",
                Accent: "#E0631B", AccentDim: "#C85310",
                Success: "#15803D", Danger: "#DC2626", Warning: "#B45309", Firmware: "#DB2777",
                AccentSoft: "#20E0631B", SuccessSoft: "#2015803D", SuccessOverlay: "#CC15803D",
                DangerSoft: "#20DC2626", WarningSoft: "#20B45309", FirmwareSoft: "#20DB2777",
                Shadow: "#2B1B11", Scrim: "#601C0E05"),
            Character: new SkinCharacter(
                CardRadius: 16, ControlRadius: 14, InputRadius: 12, BadgeRadius: 10,
                CardBorderThickness: 1.5, ControlBorderThickness: 1.5,
                GlowOpacity: 0.32, GlowBlurRadius: 14,
                HoverScale: 1.022, PressScale: 0.94,
                WaveDurationMs: 500, WaveRippleDurationMs: 270, WaveRippleLiftPx: 3.5,
                WaveCrestAlphaDark: 95, WaveCrestAlphaLight: 65,
                HoverDurationMs: 165, MotionStyle: SkinMotionStyle.Bouncy)),

        new SkinDefinition(
            Id: "nord",
            NameKey: "L.Skin.Nord.Name",
            DescKey: "L.Skin.Nord.Desc",
            Dark: new SkinPalette(
                Background: "#1C212A", Surface: "#262D3A", SurfaceHover: "#2F3848", SurfaceActive: "#384356",
                Border: "#445168", Text: "#ECEFF4", TextMuted: "#9DAAB8",
                Accent: "#78C2D6", AccentDim: "#5FB2C9",
                Success: "#A3BE8C", Danger: "#E06C75", Warning: "#EBCB8B", Firmware: "#B48EAD",
                AccentSoft: "#2678C2D6", SuccessSoft: "#24A3BE8C", SuccessOverlay: "#CCA3BE8C",
                DangerSoft: "#24E06C75", WarningSoft: "#24EBCB8B", FirmwareSoft: "#26B48EAD",
                Shadow: "#0B0F14", Scrim: "#8010141C"),
            Light: new SkinPalette(
                Background: "#EEF3F7", Surface: "#FFFFFF", SurfaceHover: "#E2EAF0", SurfaceActive: "#D6E0E8",
                Border: "#BCCBD7", Text: "#2E3440", TextMuted: "#5E6D7F",
                Accent: "#2A839E", AccentDim: "#1F6E87",
                Success: "#4D7C46", Danger: "#C04855", Warning: "#B7791F", Firmware: "#8E5B88",
                AccentSoft: "#202A839E", SuccessSoft: "#204D7C46", SuccessOverlay: "#CC4D7C46",
                DangerSoft: "#20C04855", WarningSoft: "#20B7791F", FirmwareSoft: "#208E5B88",
                Shadow: "#2E3440", Scrim: "#601E242E"),
            Character: new SkinCharacter(
                CardRadius: 6, ControlRadius: 4, InputRadius: 4, BadgeRadius: 3,
                CardBorderThickness: 1.2, ControlBorderThickness: 1.2,
                GlowOpacity: 0.0, GlowBlurRadius: 0,
                HoverScale: 1.008, PressScale: 0.97,
                WaveDurationMs: 380, WaveRippleDurationMs: 190, WaveRippleLiftPx: 1.8,
                WaveCrestAlphaDark: 60, WaveCrestAlphaLight: 45,
                HoverDurationMs: 110, MotionStyle: SkinMotionStyle.Taut)),

        new SkinDefinition(
            Id: "crimson",
            NameKey: "L.Skin.Crimson.Name",
            DescKey: "L.Skin.Crimson.Desc",
            Dark: new SkinPalette(
                Background: "#151013", Surface: "#231A1F", SurfaceHover: "#2F2229", SurfaceActive: "#3B2B33",
                Border: "#4B3640", Text: "#F9ECEF", TextMuted: "#B0969E",
                Accent: "#F43F5E", AccentDim: "#E11D48",
                Success: "#34D399", Danger: "#FF5C5C", Warning: "#FBBF24", Firmware: "#C084FC",
                AccentSoft: "#26F43F5E", SuccessSoft: "#2034D399", SuccessOverlay: "#CC34D399",
                DangerSoft: "#22FF5C5C", WarningSoft: "#22FBBF24", FirmwareSoft: "#26C084FC",
                Shadow: "#080406", Scrim: "#80100609"),
            Light: new SkinPalette(
                Background: "#FAF0F2", Surface: "#FFFFFF", SurfaceHover: "#F3E2E5", SurfaceActive: "#EBD3D7",
                Border: "#DCBAC0", Text: "#281519", TextMuted: "#7A555C",
                Accent: "#D11A42", AccentDim: "#B91337",
                Success: "#15803D", Danger: "#B91C1C", Warning: "#D97706", Firmware: "#9333EA",
                AccentSoft: "#1FD11A42", SuccessSoft: "#2015803D", SuccessOverlay: "#CC15803D",
                DangerSoft: "#20B91C1C", WarningSoft: "#20D97706", FirmwareSoft: "#209333EA",
                Shadow: "#281519", Scrim: "#601E0A0E"),
            Character: new SkinCharacter(
                CardRadius: 4, ControlRadius: 2, InputRadius: 2, BadgeRadius: 2,
                CardBorderThickness: 1.5, ControlBorderThickness: 1.5,
                GlowOpacity: 0.42, GlowBlurRadius: 16,
                HoverScale: 1.025, PressScale: 0.95,
                WaveDurationMs: 320, WaveRippleDurationMs: 170, WaveRippleLiftPx: 3.0,
                WaveCrestAlphaDark: 105, WaveCrestAlphaLight: 72,
                HoverDurationMs: 85, MotionStyle: SkinMotionStyle.Snappy)),

        new SkinDefinition(
            Id: "graphite",
            NameKey: "L.Skin.Graphite.Name",
            DescKey: "L.Skin.Graphite.Desc",
            Dark: new SkinPalette(
                Background: "#0A0A0C", Surface: "#18181B", SurfaceHover: "#232327", SurfaceActive: "#2E2E33",
                Border: "#3A3A40", Text: "#F4F4F5", TextMuted: "#A1A1AA",
                Accent: "#94A3B8", AccentDim: "#CBD5E1",
                Success: "#4ADE80", Danger: "#F87171", Warning: "#FACC15", Firmware: "#A78BFA",
                AccentSoft: "#2694A3B8", SuccessSoft: "#204ADE80", SuccessOverlay: "#CC4ADE80",
                DangerSoft: "#22F87171", WarningSoft: "#22FACC15", FirmwareSoft: "#26A78BFA",
                Shadow: "#000000", Scrim: "#88000000"),
            Light: new SkinPalette(
                Background: "#F4F4F5", Surface: "#FFFFFF", SurfaceHover: "#E4E4E7", SurfaceActive: "#D4D4D8",
                Border: "#BDBDC4", Text: "#18181B", TextMuted: "#52525B",
                Accent: "#3F4756", AccentDim: "#272C36",
                Success: "#15803D", Danger: "#DC2626", Warning: "#CA8A04", Firmware: "#7C3AED",
                AccentSoft: "#1F3F4756", SuccessSoft: "#2015803D", SuccessOverlay: "#CC15803D",
                DangerSoft: "#20DC2626", WarningSoft: "#20CA8A04", FirmwareSoft: "#207C3AED",
                Shadow: "#18181B", Scrim: "#60000000"),
            Character: new SkinCharacter(
                CardRadius: 2, ControlRadius: 2, InputRadius: 2, BadgeRadius: 1,
                CardBorderThickness: 1.5, ControlBorderThickness: 1.5,
                GlowOpacity: 0.0, GlowBlurRadius: 0,
                HoverScale: 1.005, PressScale: 0.98,
                WaveDurationMs: 290, WaveRippleDurationMs: 140, WaveRippleLiftPx: 1.2,
                WaveCrestAlphaDark: 55, WaveCrestAlphaLight: 40,
                HoverDurationMs: 80, MotionStyle: SkinMotionStyle.Taut)),
    };

    private static ResourceDictionary? _paletteDict;
    private static readonly Dictionary<string, SolidColorBrush> _brushes = new(StringComparer.Ordinal);
    private static Grid? _activeWaveHost;
    private static UIElement? _activeWaveOverlay;
    private static UIElement? _activeWaveCrest;
    private static DispatcherTimer? _waveCleanupTimer;

    public static string CurrentTheme { get; private set; } = "dark";
    public static string CurrentSkinId { get; private set; } = "default";
    public static bool IsLight => string.Equals(CurrentTheme, "light", StringComparison.OrdinalIgnoreCase);
    public static SkinCharacter CurrentCharacter => GetSkin(CurrentSkinId).Character;

    public static IEasingFunction CreateEasing(SkinMotionStyle style)
    {
        EasingFunctionBase ease = style switch
        {
            SkinMotionStyle.Fluid => new SineEase { EasingMode = EasingMode.EaseInOut },
            SkinMotionStyle.Snappy => new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 5.0 },
            SkinMotionStyle.Bouncy => new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.32 },
            SkinMotionStyle.Taut => new QuinticEase { EasingMode = EasingMode.EaseOut },
            _ => new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        ease.Freeze();
        return ease;
    }

    /// <summary>Raised whenever theme (dark/light) or skin changes live.</summary>
    public static event EventHandler? ThemeChanged;

    public static SkinDefinition GetSkin(string? skinId)
    {
        if (string.IsNullOrWhiteSpace(skinId)) return Skins[0];
        return Skins.FirstOrDefault(s => string.Equals(s.Id, skinId, StringComparison.OrdinalIgnoreCase)) ?? Skins[0];
    }

    public static string NormalizeTheme(string? theme) =>
        string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase) ? "light" : "dark";

    public static string NormalizeSkin(string? skinId) => GetSkin(skinId).Id;

    /// <summary>
    /// Initializes the application palette dictionary at startup with mutable (unfrozen)
    /// SolidColorBrush instances so future theme &amp; skin switches update both StaticResource
    /// and DynamicResource consumers instantaneously without restarting.
    /// </summary>
    public static void Initialize(Application app, string? theme, string? skinId)
    {
        CurrentTheme = NormalizeTheme(theme);
        CurrentSkinId = NormalizeSkin(skinId);

        var skin = GetSkin(CurrentSkinId);
        var palette = skin.ForMode(IsLight);
        _paletteDict = new ResourceDictionary();
        _brushes.Clear();

        ApplyPaletteToDictionary(palette, _paletteDict, createNewBrushes: true);
        ApplyCharacterToDictionary(skin.Character, palette, IsLight, _paletteDict);

        var styles = new ResourceDictionary
        {
            Source = new Uri("Resources/Theme.xaml", UriKind.Relative),
        };

        // Palette first (index 0), styles second (index 1).
        app.Resources.MergedDictionaries.Insert(0, _paletteDict);
        app.Resources.MergedDictionaries.Insert(1, styles);
    }

    /// <summary>
    /// Applies a new theme and/or skin immediately with no restart, running a smooth radial
    /// wave transition across the main window and a subtle staggered element ripple.
    /// </summary>
    public static void ApplyWithWave(string? theme, string? skinId, Point? originInWindow = null)
    {
        var nextTheme = NormalizeTheme(theme);
        var nextSkin = NormalizeSkin(skinId);

        if (string.Equals(CurrentTheme, nextTheme, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(CurrentSkinId, nextSkin, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var window = Application.Current?.MainWindow;
        Grid? rootGrid = window?.Content as Grid;

        // If no window is visible yet, just mutate resources directly.
        if (window is null || rootGrid is null || !window.IsVisible || window.ActualWidth <= 0 || window.ActualHeight <= 0)
        {
            ApplyImmediate(nextTheme, nextSkin);
            return;
        }

        // Remove any previous in-flight wave cleanly so rapid toggling never stacks overlays.
        CancelActiveWave();

        // 1. Capture a crisp DPI-aware snapshot of the current (OLD) window appearance.
        Image? snapshotOverlay = CaptureSnapshotOverlay(window, rootGrid);

        // 2. Immediately switch live palette brushes & Color keys underneath the snapshot.
        ApplyImmediate(nextTheme, nextSkin);

        // 3. Determine wave origin point in window coordinates.
        var w = Math.Max(1.0, rootGrid.ActualWidth);
        var h = Math.Max(1.0, rootGrid.ActualHeight);
        var origin = originInWindow ?? new Point(w * 0.85, Math.Min(90.0, h * 0.12));
        origin = new Point(Math.Clamp(origin.X, 0, w), Math.Clamp(origin.Y, 0, h));

        // 4. Play expanding radial feathered wave revealing the NEW theme/skin underneath.
        if (snapshotOverlay is not null)
        {
            var dx = Math.Max(origin.X, w - origin.X);
            var dy = Math.Max(origin.Y, h - origin.Y);
            var maxRadius = Math.Sqrt(dx * dx + dy * dy) + 180.0;

            // Inner transparent stop punches a soft growing circle through the old snapshot,
            // revealing the new theme/skin beneath as a flowing luminous wave.
            var mask = new RadialGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                Center = origin,
                GradientOrigin = origin,
                RadiusX = maxRadius,
                RadiusY = maxRadius,
            };

            var innerStop = new GradientStop(Colors.Transparent, -0.18);
            var outerStop = new GradientStop(Colors.Black, -0.02);
            mask.GradientStops.Add(innerStop);
            mask.GradientStops.Add(outerStop);
            snapshotOverlay.OpacityMask = mask;

            // Keep Panel.ZIndex high so the wave sweeps over every page element,
            // while remaining completely non-interactive.
            Panel.SetZIndex(snapshotOverlay, 9990);
            snapshotOverlay.IsHitTestVisible = false;
            rootGrid.Children.Add(snapshotOverlay);
            _activeWaveHost = rootGrid;
            _activeWaveOverlay = snapshotOverlay;

            var character = GetSkin(nextSkin).Character;
            var duration = TimeSpan.FromMilliseconds(character.WaveDurationMs);
            var ease = CreateEasing(character.MotionStyle);

            var innerAnim = new DoubleAnimation(-0.18, 1.05, duration) { EasingFunction = ease };
            var outerAnim = new DoubleAnimation(-0.02, 1.24, duration) { EasingFunction = ease };

            innerStop.BeginAnimation(GradientStop.OffsetProperty, innerAnim);
            outerStop.BeginAnimation(GradientStop.OffsetProperty, outerAnim);

            // Subtle luminous accent crest ring travelling along the reveal edge.
            var accentColor = ParseColor(GetSkin(nextSkin).ForMode(IsLight).Accent);
            var crestBrush = new RadialGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                Center = origin,
                GradientOrigin = origin,
                RadiusX = maxRadius,
                RadiusY = maxRadius,
            };
            var crestAlpha = IsLight ? character.WaveCrestAlphaLight : character.WaveCrestAlphaDark;
            var crestOuter = new GradientStop(Color.FromArgb(0, accentColor.R, accentColor.G, accentColor.B), -0.08);
            var crestPeak = new GradientStop(Color.FromArgb(crestAlpha, accentColor.R, accentColor.G, accentColor.B), -0.04);
            var crestInner = new GradientStop(Color.FromArgb(0, accentColor.R, accentColor.G, accentColor.B), 0.0);
            crestBrush.GradientStops.Add(crestOuter);
            crestBrush.GradientStops.Add(crestPeak);
            crestBrush.GradientStops.Add(crestInner);

            var crestRect = new System.Windows.Shapes.Rectangle
            {
                Fill = crestBrush,
                IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            Panel.SetZIndex(crestRect, 9991);
            rootGrid.Children.Add(crestRect);
            _activeWaveCrest = crestRect;

            crestOuter.BeginAnimation(GradientStop.OffsetProperty, new DoubleAnimation(-0.14, 1.05, duration) { EasingFunction = ease });
            crestPeak.BeginAnimation(GradientStop.OffsetProperty, new DoubleAnimation(-0.08, 1.13, duration) { EasingFunction = ease });
            crestInner.BeginAnimation(GradientStop.OffsetProperty, new DoubleAnimation(-0.02, 1.21, duration) { EasingFunction = ease });
            crestRect.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1.0, 0.0, duration) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } });

            // 5. Trigger subtle staggered element motion wave on visible cards/controls
            //    so each element feels like it gently settles as the wave passes over it.
            RunElementWaveRipple(rootGrid, origin, w, h, maxRadius);

            _waveCleanupTimer = new DispatcherTimer { Interval = duration + TimeSpan.FromMilliseconds(80) };
            _waveCleanupTimer.Tick += (_, _) => CancelActiveWave();
            _waveCleanupTimer.Start();
        }
    }

    /// <summary>Applies palette immediately without visual wave overlay.</summary>
    public static void ApplyImmediate(string? theme, string? skinId)
    {
        CurrentTheme = NormalizeTheme(theme);
        CurrentSkinId = NormalizeSkin(skinId);

        if (_paletteDict is not null)
        {
            var skin = GetSkin(CurrentSkinId);
            var palette = skin.ForMode(IsLight);
            ApplyPaletteToDictionary(palette, _paletteDict, createNewBrushes: false);
            ApplyCharacterToDictionary(skin.Character, palette, IsLight, _paletteDict);
        }

        // Update MainWindow background directly in case anything cached a reference.
        if (Application.Current?.MainWindow is Window win && _brushes.TryGetValue("Brush.Background", out var bgBrush))
        {
            win.Background = bgBrush;
        }

        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }

    private static void CancelActiveWave()
    {
        if (_waveCleanupTimer is not null)
        {
            _waveCleanupTimer.Stop();
            _waveCleanupTimer = null;
        }

        if (_activeWaveHost is not null)
        {
            if (_activeWaveOverlay is not null)
            {
                try { _activeWaveHost.Children.Remove(_activeWaveOverlay); } catch { /* safe cleanup */ }
            }
            if (_activeWaveCrest is not null)
            {
                try { _activeWaveHost.Children.Remove(_activeWaveCrest); } catch { /* safe cleanup */ }
            }
        }

        _activeWaveHost = null;
        _activeWaveOverlay = null;
        _activeWaveCrest = null;
    }

    private static Image? CaptureSnapshotOverlay(Window window, Grid rootGrid)
    {
        try
        {
            var dpi = VisualTreeHelper.GetDpi(window);
            var pixelWidth = Math.Max(1, (int)Math.Ceiling(rootGrid.ActualWidth * dpi.DpiScaleX));
            var pixelHeight = Math.Max(1, (int)Math.Ceiling(rootGrid.ActualHeight * dpi.DpiScaleY));

            var rtb = new RenderTargetBitmap(
                pixelWidth, pixelHeight,
                dpi.PixelsPerInchX, dpi.PixelsPerInchY,
                PixelFormats.Pbgra32);

            rtb.Render(rootGrid);
            rtb.Freeze();

            return new Image
            {
                Source = rtb,
                Stretch = Stretch.Fill,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                IsHitTestVisible = false,
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Walks visible card borders and section elements inside the current view and plays a
    /// gentle, staggered wave settle animation ordered by distance from the transition origin.
    /// </summary>
    private static void RunElementWaveRipple(Grid rootGrid, Point origin, double w, double h, double maxRadius)
    {
        var targets = new List<(FrameworkElement Element, double Distance)>();
        CollectWaveTargets(rootGrid, rootGrid, origin, w, h, targets, depth: 0);

        // Cap count so very large lists (e.g. hundreds of photos) stay silky at 60-144 FPS.
        if (targets.Count > 24)
        {
            targets = targets
                .OrderBy(t => t.Distance)
                .Take(24)
                .ToList();
        }

        var character = CurrentCharacter;
        var rippleMs = Math.Max(100, character.WaveRippleDurationMs);
        var peakMs = Math.Max(45, (int)(rippleMs * 0.4));
        var settleEase = CreateEasing(character.MotionStyle);

        foreach (var (el, dist) in targets)
        {
            if (el.RenderTransform is not null &&
                el.RenderTransform is not TranslateTransform &&
                el.RenderTransform != Transform.Identity)
            {
                continue; // Respect existing custom transforms (like PageHost, overlays, sliders).
            }

            if (el.RenderTransform is not TranslateTransform translate)
            {
                translate = new TranslateTransform();
                el.RenderTransform = translate;
            }

            var normDist = Math.Clamp(dist / Math.Max(1.0, maxRadius), 0.0, 1.0);
            var delayMs = normDist * Math.Min(180.0, character.WaveDurationMs * 0.36);

            var yAnim = new DoubleAnimationUsingKeyFrames
            {
                BeginTime = TimeSpan.FromMilliseconds(delayMs),
            };
            yAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            yAnim.KeyFrames.Add(new EasingDoubleKeyFrame(-character.WaveRippleLiftPx, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(peakMs)),
                new SineEase { EasingMode = EasingMode.EaseOut }));
            yAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(rippleMs)),
                settleEase));

            translate.BeginAnimation(TranslateTransform.YProperty, yAnim);
        }
    }

    private static void CollectWaveTargets(
        DependencyObject node,
        Grid rootGrid,
        Point origin,
        double w,
        double h,
        List<(FrameworkElement Element, double Distance)> results,
        int depth)
    {
        if (depth > 14 || results.Count >= 64) return;

        var count = VisualTreeHelper.GetChildrenCount(node);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is not FrameworkElement fe || !fe.IsVisible || fe.ActualWidth < 24 || fe.ActualHeight < 20)
                continue;

            // Never perturb overlays, wave snapshots, or snowfall layer.
            if (ReferenceEquals(fe, _activeWaveOverlay) ||
                ReferenceEquals(fe, _activeWaveCrest) ||
                fe is Controls.SnowfallOverlay)
                continue;

            if (fe is Border border && border.CornerRadius.TopLeft >= 6 &&
                border.ActualWidth >= 60 && border.ActualWidth <= w * 0.96 &&
                border.ActualHeight >= 28 && border.ActualHeight <= h * 0.75)
            {
                try
                {
                    var center = border.TranslatePoint(new Point(border.ActualWidth * 0.5, border.ActualHeight * 0.5), rootGrid);
                    if (center.X >= -40 && center.X <= w + 40 && center.Y >= -40 && center.Y <= h + 40)
                    {
                        var dx = center.X - origin.X;
                        var dy = center.Y - origin.Y;
                        results.Add((border, Math.Sqrt(dx * dx + dy * dy)));
                    }
                }
                catch { /* ignore off-tree element */ }

                // Don't recurse too densely inside a card we're already waving.
                continue;
            }

            CollectWaveTargets(child, rootGrid, origin, w, h, results, depth + 1);
        }
    }

    private static void ApplyPaletteToDictionary(SkinPalette p, ResourceDictionary dict, bool createNewBrushes)
    {
        SetColor(dict, "Color.Background", p.Background);
        SetColor(dict, "Color.Surface", p.Surface);
        SetColor(dict, "Color.SurfaceHover", p.SurfaceHover);
        SetColor(dict, "Color.SurfaceActive", p.SurfaceActive);
        SetColor(dict, "Color.Border", p.Border);
        SetColor(dict, "Color.Text", p.Text);
        SetColor(dict, "Color.TextMuted", p.TextMuted);
        SetColor(dict, "Color.Accent", p.Accent);
        SetColor(dict, "Color.AccentDim", p.AccentDim);
        SetColor(dict, "Color.Success", p.Success);
        SetColor(dict, "Color.Danger", p.Danger);
        SetColor(dict, "Color.Warning", p.Warning);
        SetColor(dict, "Color.Firmware", p.Firmware);
        SetColor(dict, "Color.Shadow", p.Shadow);

        SetBrush(dict, "Brush.Background", p.Background, createNewBrushes);
        SetBrush(dict, "Brush.Surface", p.Surface, createNewBrushes);
        SetBrush(dict, "Brush.SurfaceHover", p.SurfaceHover, createNewBrushes);
        SetBrush(dict, "Brush.SurfaceElevated", p.SurfaceHover, createNewBrushes);
        SetBrush(dict, "Brush.SurfaceActive", p.SurfaceActive, createNewBrushes);
        SetBrush(dict, "Brush.Hover", p.SurfaceHover, createNewBrushes);
        SetBrush(dict, "Brush.Border", p.Border, createNewBrushes);
        SetBrush(dict, "Brush.Text", p.Text, createNewBrushes);
        SetBrush(dict, "Brush.Text.Primary", p.Text, createNewBrushes);
        SetBrush(dict, "Brush.Text.Secondary", p.TextMuted, createNewBrushes);
        SetBrush(dict, "Brush.TextMuted", p.TextMuted, createNewBrushes);
        SetBrush(dict, "Brush.Accent", p.Accent, createNewBrushes);
        SetBrush(dict, "Brush.Success", p.Success, createNewBrushes);
        SetBrush(dict, "Brush.Danger", p.Danger, createNewBrushes);
        SetBrush(dict, "Brush.Warning", p.Warning, createNewBrushes);
        SetBrush(dict, "Brush.Firmware", p.Firmware, createNewBrushes);
        SetBrush(dict, "Brush.AccentSoft", p.AccentSoft, createNewBrushes);
        SetBrush(dict, "Brush.SuccessSoft", p.SuccessSoft, createNewBrushes);
        SetBrush(dict, "Brush.SuccessOverlay", p.SuccessOverlay, createNewBrushes);
        SetBrush(dict, "Brush.DangerSoft", p.DangerSoft, createNewBrushes);
        SetBrush(dict, "Brush.WarningSoft", p.WarningSoft, createNewBrushes);
        SetBrush(dict, "Brush.FirmwareSoft", p.FirmwareSoft, createNewBrushes);
        SetBrush(dict, "Brush.Scrim", p.Scrim, createNewBrushes);
    }

    private static void ApplyCharacterToDictionary(SkinCharacter c, SkinPalette p, bool isLight, ResourceDictionary dict)
    {
        dict["Radius.Card"] = new CornerRadius(c.CardRadius);
        dict["Radius.Control"] = new CornerRadius(c.ControlRadius);
        dict["Radius.Input"] = new CornerRadius(c.InputRadius);
        dict["Radius.Badge"] = new CornerRadius(c.BadgeRadius);
        dict["Border.CardThickness"] = new Thickness(c.CardBorderThickness);
        dict["Border.ControlThickness"] = new Thickness(c.ControlBorderThickness);
        dict["Glow.Accent.Opacity"] = c.GlowOpacity;
        dict["Glow.Accent.BlurRadius"] = c.GlowBlurRadius;
        dict["Skin.HoverScale"] = c.HoverScale;
        dict["Skin.PressScale"] = c.PressScale;
        dict["Skin.HoverDuration"] = new Duration(TimeSpan.FromMilliseconds(c.HoverDurationMs));
        dict["Skin.ButtonGlowEffect"] = CreateGlowEffect(p.Accent, c.GlowBlurRadius, isLight ? c.GlowOpacity * 0.72 : c.GlowOpacity);
    }

    public static Effect? CreateGlowEffect(string accentHex, double blurRadius, double opacity)
    {
        if (opacity <= 0.001 || blurRadius <= 0.001) return null;
        var effect = new DropShadowEffect
        {
            Color = ParseColor(accentHex),
            BlurRadius = blurRadius,
            ShadowDepth = 0,
            Opacity = Math.Clamp(opacity, 0.0, 1.0),
        };
        effect.Freeze();
        return effect;
    }

    private static void SetColor(ResourceDictionary dict, string key, string hex)
    {
        dict[key] = ParseColor(hex);
    }

    private static void SetBrush(ResourceDictionary dict, string key, string hex, bool createNew)
    {
        var color = ParseColor(hex);
        if (!createNew && _brushes.TryGetValue(key, out var existing) && !existing.IsFrozen)
        {
            existing.Color = color;
            return;
        }

        // Explicitly keep unfrozen so future theme/skin switches mutate in-place.
        var brush = new SolidColorBrush(color);
        _brushes[key] = brush;
        dict[key] = brush;
    }

    public static Color ParseColor(string hex) =>
        (Color)ColorConverter.ConvertFromString(hex);
}

/// <summary>View-friendly skin card item shown in the Settings → Skins gallery.</summary>
public sealed class SkinCardItem : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    public SkinDefinition Definition { get; }
    public string Id => Definition.Id;
    public string Name => Loc.Get(Definition.NameKey);
    public string Description => Loc.Get(Definition.DescKey);

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    private bool _previewLight;
    public bool PreviewLight
    {
        get => _previewLight;
        set
        {
            if (SetProperty(ref _previewLight, value))
            {
                OnPropertyChanged(nameof(BgBrush));
                OnPropertyChanged(nameof(SurfaceBrush));
                OnPropertyChanged(nameof(SurfaceHoverBrush));
                OnPropertyChanged(nameof(BorderBrush));
                OnPropertyChanged(nameof(TextBrush));
                OnPropertyChanged(nameof(TextMutedBrush));
                OnPropertyChanged(nameof(AccentBrush));
                OnPropertyChanged(nameof(AccentSoftBrush));
                OnPropertyChanged(nameof(SuccessBrush));
                OnPropertyChanged(nameof(FirmwareBrush));
                OnPropertyChanged(nameof(ButtonGlowEffect));
            }
        }
    }

    private SkinPalette P => Definition.ForMode(PreviewLight);
    private SkinCharacter C => Definition.Character;

    public Brush BgBrush => MakeBrush(P.Background);
    public Brush SurfaceBrush => MakeBrush(P.Surface);
    public Brush SurfaceHoverBrush => MakeBrush(P.SurfaceHover);
    public Brush BorderBrush => MakeBrush(P.Border);
    public Brush TextBrush => MakeBrush(P.Text);
    public Brush TextMutedBrush => MakeBrush(P.TextMuted);
    public Brush AccentBrush => MakeBrush(P.Accent);
    public Brush AccentSoftBrush => MakeBrush(P.AccentSoft);
    public Brush SuccessBrush => MakeBrush(P.Success);
    public Brush FirmwareBrush => MakeBrush(P.Firmware);

    public CornerRadius CardCornerRadius => new(Math.Clamp(C.CardRadius * 0.85, 2, 16));
    public CornerRadius PreviewCornerRadius => new(Math.Clamp(C.CardRadius * 0.65, 2, 12));
    public CornerRadius InnerCardCornerRadius => new(Math.Clamp(C.CardRadius * 0.48, 1.5, 9));
    public CornerRadius ButtonCornerRadius => new(Math.Clamp(C.ControlRadius * 0.56, 1.5, 8));
    public CornerRadius InputCornerRadius => new(Math.Clamp(C.InputRadius * 0.45, 1.5, 5.5));
    public Thickness PreviewBorderThickness => new(C.CardBorderThickness);
    public Effect? ButtonGlowEffect => ThemeManager.CreateGlowEffect(
        P.Accent,
        C.GlowBlurRadius * 0.72,
        PreviewLight ? C.GlowOpacity * 0.72 : C.GlowOpacity);

    public SkinCardItem(SkinDefinition definition, bool isSelected, bool previewLight)
    {
        Definition = definition;
        _isSelected = isSelected;
        _previewLight = previewLight;
    }

    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Description));
    }

    private static Brush MakeBrush(string hex)
    {
        var b = new SolidColorBrush(ThemeManager.ParseColor(hex));
        b.Freeze();
        return b;
    }
}
