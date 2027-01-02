using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using IPAStudio.App.Services;
using IPAStudio.App.ViewModels;
using IPAStudio.Core.Localization;

namespace IPAStudio.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Title = BuildTitle();
        DataContextChanged += (_, _) => HookShell();
        ToolWheel.PageSelected += ToolWheel_PageSelected;
        ToolWheel.Closed += (_, _) => ToolsWheelButton.Tag = null;
        PreviewMouseMove += MainWindow_PreviewMouseMove;
        PreviewMouseLeftButtonUp += MainWindow_PreviewMouseLeftButtonUp;
        PreviewMouseMove += (_, e) =>
        {
            if (SnowOverlay is { IsSnowEnabled: true })
                SnowOverlay.UpdateCursor(e.GetPosition(SnowOverlay));
        };
        MouseMove += (_, e) =>
        {
            if (SnowOverlay is { IsSnowEnabled: true })
                SnowOverlay.UpdateCursor(e.GetPosition(SnowOverlay));
        };
        MouseLeave += (_, _) => SnowOverlay?.ClearCursor();
        ThemeManager.ThemeChanged += OnThemeChanged;
        PreviewMouseDown += (_, _) => RecordUserActivity(throttle: false);
        PreviewMouseMove += (_, _) => RecordUserActivity(throttle: true);
        PreviewMouseWheel += (_, _) => RecordUserActivity(throttle: true);
        PreviewKeyDown += (_, _) => RecordUserActivity(throttle: false);
        Activated += (_, _) => RecordUserActivity(throttle: false);
        Unloaded += (_, _) =>
        {
            StopSettingsLiquidAnimation();
            ThemeManager.ThemeChanged -= OnThemeChanged;
        };
    }

    private static void RecordUserActivity(bool throttle)
    {
        var tracker = App.Services?.GetService(typeof(AppActivityTracker)) as AppActivityTracker;
        tracker?.RecordActivity(throttle);
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        Dispatcher.InvokeAsync(() =>
        {
            var p = ThemeManager.GetSkin(ThemeManager.CurrentSkinId).ForMode(ThemeManager.IsLight);
            var muted = ThemeManager.ParseColor(p.TextMuted);
            var accent = ThemeManager.ParseColor(p.Accent);
            if (Shimmer1 is not null) Shimmer1.Color = muted;
            if (Shimmer2 is not null) Shimmer2.Color = accent;
            if (Shimmer3 is not null) Shimmer3.Color = muted;
        });
    }

    /// <summary>"IPA Studio 1.1.0" — app name plus the running assembly version.</summary>
    private static string BuildTitle()
    {
        var v = Assembly.GetEntryAssembly()?.GetName().Version;
        var version = v is null ? "" : $" {v.Major}.{v.Minor}.{v.Build}";
        return $"IPA Studio{version}";
    }

    private void HookShell()
    {
        if (DataContext is not ShellViewModel shell) return;

        shell.PropertyChanged += OnShellPropertyChanged;
        shell.OperationMinimized += (_, _) => PlayMinimizeAnimation();

        // The password box can't bind to RollbackPasswordInput (WPF keeps Password
        // non-bindable on purpose), so once the view model clears it — on a successful
        // unlock or an explicit lock — the box itself needs to be wiped by hand.
        shell.Updater.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ViewModels.UpdaterViewModel.RollbackPasswordInput)
                && shell.Updater.RollbackPasswordInput.Length == 0)
                RollbackPasswordBox.Password = "";
            else if (args.PropertyName == nameof(ViewModels.UpdaterViewModel.IsOpen))
            {
                if (shell.Updater.IsOpen)
                    Dispatcher.InvokeAsync(AnimateUpdaterMenuOpen);
                else
                    Dispatcher.InvokeAsync(AnimateUpdaterMenuClose);
            }
        };

        // Begin looking for updates on our own. Started from the window rather than the
        // view model's constructor so the timer belongs to the UI thread that will run its
        // ticks; the call is idempotent, which this hook needs since it can run again.
        shell.Updater.StartAutoCheck();

        // What's New modal notifications
        shell.WhatsNew.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ViewModels.WhatsNewViewModel.IsOpen))
            {
                if (shell.WhatsNew.IsOpen)
                    ShowWhatsNewAnimated();
                else
                    HideWhatsNewAnimated();
            }
        };

        // Shell property changes (Toast & Taskbar progress)
        shell.PropertyChanged += (_, args) =>
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (args.PropertyName == nameof(ViewModels.ShellViewModel.IsToastVisible))
                {
                    if (shell.IsToastVisible)
                        ShowToastAnimated();
                    else
                        HideToastAnimated();
                }
                else if (args.PropertyName is nameof(ViewModels.ShellViewModel.TaskbarProgressState) or nameof(ViewModels.ShellViewModel.TaskbarProgressValue))
                {
                    if (AppTaskbarInfo != null)
                    {
                        AppTaskbarInfo.ProgressState = shell.TaskbarProgressState;
                        AppTaskbarInfo.ProgressValue = shell.TaskbarProgressValue;
                    }
                }
            });
        };

        // When the window loads, check if we need to show the What's New modal for this version
        Loaded += (_, _) =>
        {
            Dispatcher.InvokeAsync(() => shell.WhatsNew.CheckOnStartup(), DispatcherPriority.Background);
        };

        PreviewKeyDown += (_, args) =>
        {
            if (args.Key == System.Windows.Input.Key.Escape && shell.WhatsNew.IsOpen)
            {
                shell.WhatsNew.CloseCommand.Execute(null);
                args.Handled = true;
            }
        };
    }

    /// <summary>
    /// Bounces the corner circle when an operation drops into it.
    ///
    /// The circle is what the operation collapses into, so drawing attention there is what
    /// tells the user where the work went — otherwise a minimise looks like the work was
    /// simply cancelled.
    /// </summary>
    private void PlayMinimizeAnimation()
    {
        var pop = new DoubleAnimationUsingKeyFrames();
        pop.KeyFrames.Add(new EasingDoubleKeyFrame(0.6, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        pop.KeyFrames.Add(new EasingDoubleKeyFrame(1.10, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(180)),
            new CubicEase { EasingMode = EasingMode.EaseOut }));
        pop.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(320)),
            new CubicEase { EasingMode = EasingMode.EaseOut }));

        OpsCircleScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, pop);
        OpsCircleScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, pop);
    }

    /// <summary>
    /// Confirms closing while operations are still running.
    ///
    /// Worth interrupting for: a minimised operation is out of sight by design, and closing
    /// the window part-way through an install onto a device is the worst moment to cut the
    /// work off.
    /// </summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        if (DataContext is ShellViewModel shell)
        {
            var unfinished = shell.Operations.Unfinished;
            if (unfinished.Count > 0)
            {
                var list = string.Join("\n", unfinished.Select(o => $"  • {o.Title} — {o.Subtitle}"));
                var body = $"{Loc.Get("L.Ops.ExitBody")}\n\n{list}";

                var confirmed = ModernDialog.Confirm(
                    body,
                    Loc.Get("L.Ops.ExitTitle"),
                    ModernDialogType.Warning,
                    owner: this,
                    confirmText: Loc.Get("L.Ops.ExitConfirm"),
                    cancelText: Loc.Get("L.Ops.ExitCancel"),
                    isDestructive: true);

                if (!confirmed)
                {
                    e.Cancel = true;
                    return;
                }

                // Confirmed: stop the work deliberately instead of letting process exit tear
                // it down mid-transfer.
                shell.Operations.CancelAll();
            }
        }

        base.OnClosing(e);
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ShellViewModel.CurrentViewModel)) return;

        // Fade + slide-up transition on every page change.
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(280))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        var slide = new DoubleAnimation(24, 0, TimeSpan.FromMilliseconds(320))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };

        PageHost.BeginAnimation(OpacityProperty, fade);
        PageTranslate.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, slide);
    }


    /// <summary>
    /// Feeds the rollback password box into the Updater view model. PasswordBox.Password is
    /// deliberately not bindable in WPF (so it can't be dumped to a binding trace or a
    /// crash log), so this is the standard code-behind bridge instead of a Binding.
    /// </summary>
    private void RollbackPasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.PasswordBox box)
        {
            RollbackPasswordPlaceholder.Visibility = box.Password.Length == 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            if (DataContext is ShellViewModel shell)
                shell.Updater.RollbackPasswordInput = box.Password;
        }
    }

    private void RollbackPasswordBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        if (DataContext is not ShellViewModel shell) return;
        if (shell.Updater.UnlockRollbackCommand.CanExecute(null))
        {
            shell.Updater.UnlockRollbackCommand.Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>
    /// Opens the settings page. A Click handler for the same reason as the two above: the
    /// flyout's DataContext is the Updater, not the shell that owns the navigator.
    ///
    /// DevicesViewModel.OpenSettings could already do this, but nothing was ever bound to
    /// it, so Page.Settings had no caller anywhere in the app and the page could not be
    /// opened. Routing it from the flyout instead of a per-page button keeps it reachable
    /// from every page, including the ones a user lands on before any device is connected.
    /// </summary>
    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ShellViewModel shell) return;
        shell.Updater.IsOpen = false;
        shell.GoTo(Page.Settings);
    }

    private void OpenBugReport_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is ShellViewModel shell)
        {
            shell.Updater.IsOpen = false;
        }

        var dialog = new Views.BugReportDialog
        {
            Owner = this
        };
        dialog.ShowDialog();
    }

    private void UpdateButton_PreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (DataContext is ShellViewModel shell && shell.Updater.IsOpen)
        {
            shell.Updater.IsOpen = false;
            e.Handled = true;
        }
    }

    private void UpdaterBackdrop_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (DataContext is ShellViewModel shell && shell.Updater.IsOpen)
            shell.Updater.IsOpen = false;
    }

    // ---- Apple Liquid Outflow & Retract for Settings Menu ----

    private bool _settingsLiquidActive;
    private bool _settingsLiquidOpening;
    private readonly Stopwatch _settingsLiquidClock = new();
    private Point _settingsBtnCenter;
    private Point _settingsMenuTarget;

    private Point GetElementCenterInWindow(FrameworkElement el)
    {
        try
        {
            return el.TranslatePoint(new Point(el.ActualWidth / 2.0, el.ActualHeight / 2.0), this);
        }
        catch
        {
            return new Point(Math.Max(100, ActualWidth - 49), 48);
        }
    }

    private void AnimateUpdaterMenuOpen()
    {
        if (ToolWheel.IsOpen) ToolWheel.Close(instant: true);

        UpdaterMenuOverlay.Visibility = Visibility.Visible;
        _settingsBtnCenter = GetElementCenterInWindow(UpdateButton);
        _settingsMenuTarget = new Point(_settingsBtnCenter.X - 110, _settingsBtnCenter.Y + 115);

        StartSettingsLiquidAnimation(opening: true);

        var spring = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.22 };
        var fadeEase = new CubicEase { EasingMode = EasingMode.EaseOut };

        UpdaterMenuCard.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(185))
        {
            BeginTime = TimeSpan.FromMilliseconds(30),
            EasingFunction = fadeEase,
        });
        UpdaterMenuScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, new DoubleAnimation(0.26, 1.0, TimeSpan.FromMilliseconds(360)) { EasingFunction = spring });
        UpdaterMenuScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(0.26, 1.0, TimeSpan.FromMilliseconds(360)) { EasingFunction = spring });
        UpdaterMenuSlide.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new DoubleAnimation(-14.0, 0.0, TimeSpan.FromMilliseconds(340)) { EasingFunction = spring });
    }

    private void AnimateUpdaterMenuClose()
    {
        if (UpdaterMenuOverlay.Visibility != Visibility.Visible) return;

        _settingsBtnCenter = GetElementCenterInWindow(UpdateButton);
        _settingsMenuTarget = new Point(_settingsBtnCenter.X - 110, _settingsBtnCenter.Y + 115);
        StartSettingsLiquidAnimation(opening: false);

        var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = easeIn };
        fadeOut.Completed += (_, _) =>
        {
            if (DataContext is ShellViewModel shell && !shell.Updater.IsOpen)
                UpdaterMenuOverlay.Visibility = Visibility.Collapsed;
        };

        UpdaterMenuCard.BeginAnimation(OpacityProperty, fadeOut);
        UpdaterMenuScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, new DoubleAnimation(0.26, TimeSpan.FromMilliseconds(180)) { EasingFunction = easeIn });
        UpdaterMenuScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(0.26, TimeSpan.FromMilliseconds(180)) { EasingFunction = easeIn });
        UpdaterMenuSlide.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new DoubleAnimation(-12.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = easeIn });
    }

    private void StartSettingsLiquidAnimation(bool opening)
    {
        StopSettingsLiquidAnimation();
        _settingsLiquidOpening = opening;
        _settingsLiquidActive = true;
        _settingsLiquidClock.Restart();
        SettingsLiquidCanvas.Opacity = 1;
        System.Windows.Media.CompositionTarget.Rendering += OnSettingsLiquidFrame;
    }

    private void StopSettingsLiquidAnimation()
    {
        if (!_settingsLiquidActive) return;
        _settingsLiquidActive = false;
        System.Windows.Media.CompositionTarget.Rendering -= OnSettingsLiquidFrame;
        SettingsLiquidCanvas.Opacity = 0;
    }

    private void OnSettingsLiquidFrame(object? sender, EventArgs e)
    {
        var dur = _settingsLiquidOpening ? 350.0 : 185.0;
        var raw = Math.Min(1.0, _settingsLiquidClock.Elapsed.TotalMilliseconds / dur);
        var c1 = 1.15;
        var c3 = c1 + 1.0;
        var p = _settingsLiquidOpening
            ? 1.0 + c3 * Math.Pow(raw - 1.0, 3) + c1 * Math.Pow(raw - 1.0, 2)
            : 1.0 - raw * raw;

        var bx = _settingsBtnCenter.X;
        var by = _settingsBtnCenter.Y;
        var tx = _settingsMenuTarget.X;
        var ty = _settingsMenuTarget.Y;

        var anchorR = _settingsLiquidOpening
            ? Math.Max(0, 17.0 * (1.0 - Math.Min(1.0, raw * 1.45)))
            : 16.0 * Math.Sin(raw * Math.PI);

        var neckT = _settingsLiquidOpening ? Math.Min(1.0, raw * 1.25) : 1.0 - raw;
        var neckX = bx + (tx - bx) * (neckT * 0.48);
        var neckY = by + (ty - by) * (neckT * 0.48);
        var neckR = _settingsLiquidOpening
            ? Math.Max(0, 24.0 * Math.Sin(Math.Min(1.0, raw * 1.3) * Math.PI))
            : Math.Max(0, 20.0 * Math.Sin(raw * Math.PI));

        var mainX = bx + (tx - bx) * Math.Min(1.03, p);
        var mainY = by + (ty - by) * Math.Min(1.03, p);
        var mainR = Math.Max(10.0, 14.0 + 96.0 * Math.Max(0.0, p));

        SetLiquidEllipse(SettingsLiquidAnchor, bx, by, anchorR);
        SetLiquidEllipse(SettingsLiquidNeck, neckX, neckY, neckR);
        SetLiquidEllipse(SettingsLiquidMain, mainX, mainY, mainR);

        var opacity = _settingsLiquidOpening
            ? (raw < 0.52 ? 0.90 : Math.Max(0.0, 0.90 * (1.0 - (raw - 0.52) / 0.48)))
            : (raw < 0.25 ? (raw / 0.25) * 0.78 : Math.Max(0.0, 0.78 * (1.0 - (raw - 0.25) / 0.75)));

        SettingsLiquidCanvas.Opacity = opacity;

        if (raw >= 1.0)
            StopSettingsLiquidAnimation();
    }

    private static void SetLiquidEllipse(System.Windows.Shapes.Ellipse el, double cx, double cy, double r)
    {
        el.Width = r * 2;
        el.Height = r * 2;
        System.Windows.Controls.Canvas.SetLeft(el, cx - r);
        System.Windows.Controls.Canvas.SetTop(el, cy - r);
    }

    // ---- Quick Radial Tool Wheel (Click + GTA Hold-Drag-Release + Tab) ----

    private bool _wheelPointerDown;
    private Point _wheelPressStart;
    private DispatcherTimer? _wheelHoldTimer;
    private readonly Stopwatch _tabHoldClock = new();
    private bool _tabHoldActive;

    private void ToolsWheelButton_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (DataContext is not ShellViewModel shell || !shell.ShowToolsWheelButton) return;
        e.Handled = true;

        if (ToolWheel.IsOpen && !ToolWheel.IsHoldMode)
        {
            ToolWheel.Close();
            return;
        }

        _wheelPointerDown = true;
        _wheelPressStart = e.GetPosition(this);

        _wheelHoldTimer?.Stop();
        _wheelHoldTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _wheelHoldTimer.Tick += (_, _) =>
        {
            _wheelHoldTimer.Stop();
            if (_wheelPointerDown && !ToolWheel.IsOpen)
                OpenToolWheel(holdMode: true);
        };
        _wheelHoldTimer.Start();
    }

    private void MainWindow_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        var pos = e.GetPosition(this);

        if (_wheelPointerDown && !ToolWheel.IsOpen)
        {
            var dist = (pos - _wheelPressStart).Length;
            if (dist > 7.0)
            {
                _wheelHoldTimer?.Stop();
                OpenToolWheel(holdMode: true);
            }
        }

        if (ToolWheel.IsOpen && ToolWheel.IsHoldMode)
        {
            if (_wheelPointerDown)
            {
                var dragged = (pos - _wheelPressStart).Length;
                if (dragged < 24.0)
                {
                    ToolWheel.ClearHover();
                    return;
                }
            }
            ToolWheel.UpdatePointer(pos);
        }
    }

    private void MainWindow_PreviewMouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_wheelPointerDown) return;
        _wheelPointerDown = false;
        _wheelHoldTimer?.Stop();

        if (!ToolWheel.IsOpen)
        {
            OpenToolWheel(holdMode: false);
        }
        else if (ToolWheel.IsHoldMode)
        {
            if (!ToolWheel.CommitHoveredSelection())
            {
                // Released over the button after holding briefly -> leave open in click mode
                ToolWheel.IsHoldMode = false;
            }
        }
    }

    private void OpenToolWheel(bool holdMode)
    {
        if (DataContext is not ShellViewModel shell || !shell.ShowToolsWheelButton) return;
        if (shell.Updater.IsOpen) shell.Updater.IsOpen = false;

        var btnCenter = GetElementCenterInWindow(ToolsWheelButton);
        var hostSize = new Size(
            Content is FrameworkElement fe && fe.ActualWidth > 0 ? fe.ActualWidth : ActualWidth,
            Content is FrameworkElement fe2 && fe2.ActualHeight > 0 ? fe2.ActualHeight : ActualHeight);

        ToolsWheelButton.Tag = "Open";
        var pinnedTools = (App.Services?.GetService(typeof(IPAStudio.Core.Services.SettingsService))
            as IPAStudio.Core.Services.SettingsService)?.Current.PinnedHomeTools;
        ToolWheel.Open(shell.Updater.ToolWheelIsLiquid, btnCenter, shell.CurrentPage, holdMode, hostSize, pinnedTools);
    }

    private void ToolWheel_PageSelected(object? sender, Page targetPage)
    {
        if (DataContext is not ShellViewModel shell) return;
        if (targetPage == Page.Devices)
            shell.GoHome();
        else
            shell.GoTo(targetPage);
    }

    private static bool IsTextInputFocused()
    {
        var focused = System.Windows.Input.Keyboard.FocusedElement;
        return focused is System.Windows.Controls.Primitives.TextBoxBase
            or System.Windows.Controls.PasswordBox
            or System.Windows.Controls.ComboBox;
    }

    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape)
        {
            if (ToolWheel.IsOpen)
            {
                ToolWheel.Close();
                e.Handled = true;
                return;
            }
            if (DataContext is ShellViewModel shellEsc && shellEsc.Updater.IsOpen)
            {
                shellEsc.Updater.IsOpen = false;
                e.Handled = true;
                return;
            }
        }

        if (e.Key == System.Windows.Input.Key.Tab && !e.IsRepeat && !IsTextInputFocused()
            && DataContext is ShellViewModel shellTab && shellTab.ShowToolsWheelButton)
        {
            e.Handled = true;
            if (ToolWheel.IsOpen && !ToolWheel.IsHoldMode)
            {
                ToolWheel.Close();
            }
            else if (!ToolWheel.IsOpen)
            {
                _tabHoldActive = true;
                _tabHoldClock.Restart();
                OpenToolWheel(holdMode: true);
            }
            return;
        }

        if (ToolWheel.IsOpen)
        {
            if (e.Key is >= System.Windows.Input.Key.D1 and <= System.Windows.Input.Key.D7)
            {
                ToolWheel.SelectIndex(e.Key - System.Windows.Input.Key.D1);
                e.Handled = true;
                return;
            }
            if (e.Key is System.Windows.Input.Key.D0 or System.Windows.Input.Key.H)
            {
                ToolWheel.SelectIndex(-2);
                e.Handled = true;
                return;
            }
        }

        base.OnPreviewKeyDown(e);
    }

    protected override void OnPreviewKeyUp(System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Tab && _tabHoldActive)
        {
            _tabHoldActive = false;
            if (ToolWheel.IsOpen && ToolWheel.IsHoldMode)
            {
                if (!ToolWheel.CommitHoveredSelection())
                {
                    if (_tabHoldClock.ElapsedMilliseconds < 220)
                        ToolWheel.IsHoldMode = false; // Quick tap keeps wheel open in Click mode
                    else
                        ToolWheel.Close();
                }
            }
            e.Handled = true;
            return;
        }
        base.OnPreviewKeyUp(e);
    }

    private void OpsButton_PreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (DataContext is ShellViewModel shell && shell.Operations.IsListOpen)
        {
            shell.Operations.IsListOpen = false;
            e.Handled = true;
        }
    }

    // ---- Developer credit popup ----

    private void CreditButton_Click(object sender, RoutedEventArgs e)
        => ContactPopup.IsOpen = !ContactPopup.IsOpen;

    private const string DeveloperEmail = "leq77751@gmail.com";

    /// <summary>
    /// Copies the address instead of launching it.
    ///
    /// This used to open "mailto:", which hands the address to whatever Windows has
    /// registered for the scheme. On a machine with no desktop mail client that is the
    /// browser, so clicking "write an email" appeared to do nothing but open a web page —
    /// the address itself never made it anywhere useful. Copying is the part the user
    /// actually wanted and behaves the same on every machine.
    ///
    /// The popup deliberately stays open: it is where the confirmation is shown, and
    /// closing it would hide the only evidence that the click did anything.
    /// </summary>
    private void ContactEmail_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(DeveloperEmail);
        }
        catch
        {
            // Another process can hold the clipboard open; the address is on screen to be
            // copied by hand, so there is nothing worth interrupting the user over.
            return;
        }

        ShowEmailCopied();
    }

    /// <summary>Swaps the caption to a confirmation, then puts the original back.</summary>
    private void ShowEmailCopied()
    {
        EmailCaption.SetResourceReference(System.Windows.Controls.TextBlock.TextProperty, "L.Contact.Copied");

        // A single timer instance is reused so that repeated clicks cannot stack several
        // pending restores, where the last one to fire could revert a newer confirmation.
        _emailCopiedReset ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _emailCopiedReset.Stop();
        _emailCopiedReset.Tick -= RestoreEmailCaption;
        _emailCopiedReset.Tick += RestoreEmailCaption;
        _emailCopiedReset.Start();
    }

    private DispatcherTimer? _emailCopiedReset;

    private void RestoreEmailCaption(object? sender, EventArgs e)
    {
        _emailCopiedReset?.Stop();
        EmailCaption.SetResourceReference(System.Windows.Controls.TextBlock.TextProperty, "L.Contact.Email");
    }

    private void ContactTelegram_Click(object sender, RoutedEventArgs e)
    {
        ContactPopup.IsOpen = false;
        OpenUrl("https://t.me/alfredyester");
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // Silently ignore — can't open browser.
        }
    }

    // ===== What's New modal handlers & fluid animations =====

    private void OpenWhatsNew_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ShellViewModel shell) return;
        shell.Updater.IsOpen = false;
        shell.WhatsNew.Open();
    }

    private void WhatsNewBackdrop_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (DataContext is ShellViewModel shell && shell.WhatsNew.IsOpen)
        {
            shell.WhatsNew.CloseCommand.Execute(null);
        }
    }

    private bool _isWhatsNewAnimatingOut;

    private void ShowWhatsNewAnimated()
    {
        _isWhatsNewAnimatingOut = false;
        WhatsNewOverlay.Visibility = Visibility.Visible;

        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };

        // Backdrop fade in
        var backdropFade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(240))
        {
            EasingFunction = easeOut
        };
        WhatsNewBackdrop.BeginAnimation(OpacityProperty, backdropFade);

        // Card host fade in
        var cardFade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260))
        {
            EasingFunction = easeOut
        };
        cardFade.Completed += (_, _) =>
        {
            if (!_isWhatsNewAnimatingOut)
            {
                WhatsNewCardHost.BeginAnimation(OpacityProperty, null);
                WhatsNewCardHost.Opacity = 1.0;
            }
        };
        WhatsNewCardHost.BeginAnimation(OpacityProperty, cardFade);

        // Card scale pop: 0.94 -> 1.0
        var cardScale = new DoubleAnimation(0.94, 1.0, TimeSpan.FromMilliseconds(280))
        {
            EasingFunction = easeOut
        };
        cardScale.Completed += (_, _) =>
        {
            if (!_isWhatsNewAnimatingOut)
            {
                WhatsNewCardScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, null);
                WhatsNewCardScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, null);
                WhatsNewCardTranslate.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, null);
                WhatsNewCardScale.ScaleX = 1.0;
                WhatsNewCardScale.ScaleY = 1.0;
                WhatsNewCardTranslate.Y = 0;
            }
        };
        WhatsNewCardScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, cardScale);
        WhatsNewCardScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, cardScale);

        // Card slide up: 16 -> 0
        var cardSlide = new DoubleAnimation(16, 0, TimeSpan.FromMilliseconds(280))
        {
            EasingFunction = easeOut
        };
        WhatsNewCardTranslate.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, cardSlide);
    }

    private void HideWhatsNewAnimated()
    {
        if (_isWhatsNewAnimatingOut) return;
        _isWhatsNewAnimatingOut = true;

        var duration = TimeSpan.FromMilliseconds(180);
        var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };

        var backdropFade = new DoubleAnimation(1, 0, duration) { EasingFunction = easeIn };
        var cardFade = new DoubleAnimation(1, 0, duration) { EasingFunction = easeIn };
        var cardScale = new DoubleAnimation(1.0, 0.96, duration) { EasingFunction = easeIn };

        backdropFade.Completed += (_, _) =>
        {
            WhatsNewOverlay.Visibility = Visibility.Collapsed;
            _isWhatsNewAnimatingOut = false;
        };

        WhatsNewBackdrop.BeginAnimation(OpacityProperty, backdropFade);
        WhatsNewCardHost.BeginAnimation(OpacityProperty, cardFade);
        WhatsNewCardScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, cardScale);
        WhatsNewCardScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, cardScale);
    }

    private void ShowToastAnimated()
    {
        ToastNotificationCard.Visibility = Visibility.Visible;

        var fadeIn = new DoubleAnimation
        {
            From = 0.0,
            To = 1.0,
            Duration = TimeSpan.FromMilliseconds(280),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        var slideDown = new DoubleAnimation
        {
            From = -35.0,
            To = 0.0,
            Duration = TimeSpan.FromMilliseconds(340),
            EasingFunction = new BackEase { Amplitude = 0.15, EasingMode = EasingMode.EaseOut }
        };

        ToastNotificationCard.BeginAnimation(OpacityProperty, fadeIn);
        ToastTransform.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, slideDown);
    }

    private void HideToastAnimated()
    {
        var fadeOut = new DoubleAnimation
        {
            To = 0.0,
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };

        var slideUp = new DoubleAnimation
        {
            To = -25.0,
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };

        fadeOut.Completed += (_, _) =>
        {
            if (DataContext is ShellViewModel shell && !shell.IsToastVisible)
            {
                ToastNotificationCard.Visibility = Visibility.Collapsed;
            }
        };

        ToastNotificationCard.BeginAnimation(OpacityProperty, fadeOut);
        ToastTransform.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, slideUp);
    }

    private void ToastNotificationCard_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
    }

    private void ToastNotificationCard_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
    }

    private void ToastNotificationCard_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not System.Windows.Controls.Button && DataContext is ShellViewModel shell)
        {
            shell.ToastClickCommand.Execute(null);
        }
    }

    private int _dimmerRefCount = 0;

    public void ShowDimmer()
    {
        if (DimmerOverlay == null) return;
        _dimmerRefCount++;
        if (_dimmerRefCount == 1)
        {
            DimmerOverlay.Visibility = Visibility.Visible;
            var anim = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180));
            DimmerOverlay.BeginAnimation(OpacityProperty, anim);
        }
    }

    public void HideDimmer()
    {
        if (DimmerOverlay == null) return;
        _dimmerRefCount = Math.Max(0, _dimmerRefCount - 1);
        if (_dimmerRefCount == 0)
        {
            var anim = new DoubleAnimation(DimmerOverlay.Opacity, 0, TimeSpan.FromMilliseconds(150));
            anim.Completed += (_, _) =>
            {
                if (_dimmerRefCount == 0)
                {
                    DimmerOverlay.Visibility = Visibility.Collapsed;
                }
            };
            DimmerOverlay.BeginAnimation(OpacityProperty, anim);
        }
    }
}
