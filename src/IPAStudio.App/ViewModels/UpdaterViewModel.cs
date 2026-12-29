using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IPAStudio.App.Services;
using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Localization;
using IPAStudio.Core.Services;

namespace IPAStudio.App.ViewModels;

/// <summary>
/// Compact updater used by the corner "update" flyout that is available on every
/// screen (including the login screen, before the user has signed in). Wraps the
/// shared <see cref="UpdateService"/> and exposes bindable state for the popup.
/// </summary>
public sealed partial class UpdaterViewModel : ObservableObject
{
    private readonly UpdateService _updates;
    private readonly SettingsService _settings;

    // Asked whether any work is in flight, which is a question about all operations rather
    // than one queue: with multitasking on there can be several queues at once, and the old
    // single QueueService reference would only have seen one of them.
    private readonly OperationService _operations;
    private readonly CleanupService _cleanup;
    private readonly AppActivityTracker _activity;

    /// <summary>Raised whenever an automatic or manual update check identifies a newer release.</summary>
    public event Action<Version>? UpdateFound;

    /// <summary>Raised whenever an update finishes downloading and is ready to install.</summary>
    public event Action? UpdateDownloaded;

    /// <summary>Raised when automatic installation is scheduled or deferred until active tasks finish.</summary>
    public event Action<string>? AutoInstallNotice;

    /// <summary>Raised every second during the auto-install countdown so the active toast updates in place.</summary>
    public event Action<string>? AutoInstallCountdownTick;

    /// <summary>
    /// Last measurement. Reused by "Clear cache" so the amount shown in the
    /// confirmation is exactly what gets deleted, and dropped afterwards.
    /// </summary>
    private CleanupReport? _lastScan;

    [ObservableProperty]
    private bool _isOpen;

    /// <summary>Human-readable status shown under the "Clear cache" button.</summary>
    [ObservableProperty]
    private string _cacheStatusText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCacheBusy))]
    private bool _isClearingCache;

    /// <summary>True while measuring. Drives an indeterminate bar: a scan has no total.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCacheBusy))]
    private bool _isScanningCache;

    /// <summary>Delete progress, 0..1. Meaningless while scanning.</summary>
    [ObservableProperty]
    private double _cacheProgress;

    /// <summary>Per-group breakdown from the last check; empty until one has run.</summary>
    public ObservableCollection<CacheGroupRow> CacheGroups { get; } = new();

    public bool HasCacheGroups => CacheGroups.Count > 0;

    /// <summary>Total from the last check, e.g. "2.7 GB in 143 files".</summary>
    [ObservableProperty]
    private string _cacheTotalText = "";

    public bool IsCacheBusy => IsClearingCache || IsScanningCache;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VersionDisplayText))]
    private string _versionText = "";

    public string VersionDisplayText => string.IsNullOrWhiteSpace(VersionText) ? "" : $"v{VersionText}";

    [ObservableProperty]
    private string _statusText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    private bool _isChecking;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    private bool _isDownloading;

    [ObservableProperty]
    private bool _updateAvailable;

    [ObservableProperty]
    private bool _updateReady;

    [ObservableProperty]
    private double _progress;

    public bool IsBusy => IsChecking || IsDownloading || IsRollingBack;

    // ---- Rollback (password-gated) -----------------------------------------
    // Hidden behind a password so it isn't a stray button next to "Check for updates":
    // rolling back reinstalls an older build over the current one, which is not something
    // to trigger by accident.

    private const string RollbackPassword = "SEREGA";

    [ObservableProperty]
    private bool _rollbackUnlocked;

    [ObservableProperty]
    private bool _isRollbackExpanded;

    [RelayCommand]
    private void ToggleRollback() => IsRollbackExpanded = !IsRollbackExpanded;

    [ObservableProperty]
    private string _rollbackPasswordInput = "";

    [ObservableProperty]
    private string _rollbackPasswordError = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRollbackBusy))]
    [NotifyPropertyChangedFor(nameof(CanApplyRollback))]
    private bool _isLoadingReleases;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyPropertyChangedFor(nameof(IsRollbackBusy))]
    [NotifyPropertyChangedFor(nameof(CanApplyRollback))]
    private bool _isRollingBack;

    [ObservableProperty]
    private string _rollbackStatusText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanApplyRollback))]
    private ReleaseSummary? _selectedRollbackRelease;

    public ObservableCollection<ReleaseSummary> RollbackReleases { get; } = new();

    public bool HasRollbackReleases => RollbackReleases.Count > 0;
    public bool IsRollbackBusy => IsLoadingReleases || IsRollingBack;
    public bool CanApplyRollback => HasRollbackReleases && SelectedRollbackRelease is not null && !IsBusy;

    public UpdaterViewModel(UpdateService updates, SettingsService settings,
                            OperationService operations, CleanupService cleanup,
                            AppActivityTracker? activity = null)
    {
        _updates = updates;
        _settings = settings;
        _operations = operations;
        _cleanup = cleanup;
        _activity = activity ?? new AppActivityTracker();
        var v = _updates.CurrentVersion;
        VersionText = $"{v.Major}.{v.Minor}.{v.Build}";

        _activity.ActivityRecorded += () =>
        {
            if (_autoInstallCountdownTimer is null) return;
            var d = Application.Current?.Dispatcher;
            if (d is null || d.CheckAccess())
                AbortCountdownOnActivity();
            else
                d.InvokeAsync(AbortCountdownOnActivity);
        };

        _settings.Changed += (_, _) =>
        {
            OnPropertyChanged(nameof(AutoInstallUpdates));
            if (_settings.Current.AutoInstallUpdates)
            {
                if (UpdateReady) ScheduleAutoInstallIfEnabled();
                else if (UpdateAvailable && !IsBusy && !_activity.HasActiveWork) _ = DownloadAsync();
                else if (UpdateAvailable && !IsBusy) EnsureIdleWatcherRunning();
            }
            else
            {
                CancelScheduledAutoInstall();
            }
        };

        RollbackReleases.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasRollbackReleases));
            OnPropertyChanged(nameof(CanApplyRollback));
        };
        CacheGroups.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasCacheGroups));
            NotifyCacheSelectionChanged();
        };
    }

    public long SelectedCacheBytes => CacheGroups.Where(g => g.IsSelected).Sum(g => g.Group.Bytes);

    public int SelectedCacheFiles => CacheGroups.Where(g => g.IsSelected).Sum(g => g.Group.FileCount);

    public bool HasSelectedCacheGroups => CacheGroups.Any(g => g.IsSelected);

    public bool CanClearCache => !IsCacheBusy && (!HasCacheGroups || HasSelectedCacheGroups);

    public string ClearCacheButtonText => HasCacheGroups && HasSelectedCacheGroups
        ? string.Format(Str("L.Cache.ClearSelected"), FormatSize(SelectedCacheBytes))
        : Str("L.Menu.ClearCache");

    private void NotifyCacheSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedCacheBytes));
        OnPropertyChanged(nameof(SelectedCacheFiles));
        OnPropertyChanged(nameof(HasSelectedCacheGroups));
        OnPropertyChanged(nameof(CanClearCache));
        OnPropertyChanged(nameof(ClearCacheButtonText));
    }

    [RelayCommand]
    private void SelectAllCacheGroups()
    {
        foreach (var row in CacheGroups)
            row.IsSelected = true;
        NotifyCacheSelectionChanged();
    }

    [RelayCommand]
    private void DeselectAllCacheGroups()
    {
        foreach (var row in CacheGroups)
            row.IsSelected = false;
        NotifyCacheSelectionChanged();
    }

    private DateTime _lastClosedTime;

    partial void OnIsOpenChanged(bool value)
    {
        if (!value)
        {
            _lastClosedTime = DateTime.UtcNow;
        }
        else if (UpdateAvailable && !UpdateReady && !IsBusy &&
                 (_settings.Current.AutoInstallUpdates || _settings.Current.AutoDownloadUpdates))
        {
            _ = DownloadAsync();
        }
    }

    [RelayCommand]
    private void Toggle()
    {
        if (IsOpen)
        {
            IsOpen = false;
            return;
        }

        if ((DateTime.UtcNow - _lastClosedTime).TotalMilliseconds < 280)
            return;

        IsOpen = true;
    }

    // ---- Automatic checking -------------------------------------------------
    // Nothing checked on its own before: the dot beside the gear only appeared after the
    // user opened the menu and pressed "Check", so a release could sit unnoticed for as
    // long as nobody thought to look. The timer runs the same check quietly instead.

    private System.Windows.Threading.DispatcherTimer? _autoCheckTimer;
    private System.Windows.Threading.DispatcherTimer? _autoInstallCountdownTimer;
    private System.Windows.Threading.DispatcherTimer? _autoInstallIdlePollTimer;
    private int _autoInstallSecondsLeft;
    private bool _notifiedWaitingForIdle;

    public bool AutoInstallUpdates
    {
        get => _settings.Current.AutoInstallUpdates;
        set
        {
            if (_settings.Current.AutoInstallUpdates == value) return;
            _settings.Current.AutoInstallUpdates = value;
            if (value) _settings.Current.AutoDownloadUpdates = true;
            _settings.Save();
            OnPropertyChanged();
            if (value)
            {
                if (UpdateReady) ScheduleAutoInstallIfEnabled();
                else if (UpdateAvailable && !IsBusy) _ = DownloadAsync();
            }
            else
            {
                CancelScheduledAutoInstall();
            }
        }
    }

    /// <summary>Every 5 minutes so newly published releases are discovered promptly (12 req/hr, well under GitHub's 60 req/hr limit).</summary>
    private static readonly TimeSpan AutoCheckInterval = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Delay before the first look. Gives the UI and devices time to settle before checking for updates.
    /// </summary>
    private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromSeconds(6);

    /// <summary>
    /// Starts checking in the background. Safe to call again — a running timer is left
    /// alone, which matters because the window re-hooks its view model on every
    /// DataContext change.
    /// </summary>
    public void StartAutoCheck()
    {
        if (_autoCheckTimer is not null) return;

        // Background priority: this must never take a slice from rendering or input.
        _autoCheckTimer = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.Background)
        {
            Interval = FirstCheckDelay,
        };
        _autoCheckTimer.Tick += async (_, _) =>
        {
            var checkSucceeded = await AutoCheckAsync().ConfigureAwait(true);
            if (_autoCheckTimer is { } timer)
            {
                // If successful (or already updated), check hourly. If failed (e.g. WiFi reconnecting at boot), retry after 2 minutes.
                timer.Interval = checkSucceeded ? AutoCheckInterval : TimeSpan.FromMinutes(2);
            }
        };
        _autoCheckTimer.Start();
    }

    /// <summary>
    /// The quiet counterpart of <see cref="CheckAsync"/>: it may only ever turn the dot on.
    ///
    /// Deliberately does not touch <see cref="StatusText"/> on failure and does not clear
    /// <see cref="UpdateAvailable"/> the way the manual check does. An hourly background
    /// task that reports "no connection" into the menu, or blanks the dot for the duration
    /// of its own request, would be reporting on itself rather than on updates.
    /// </summary>
    private async Task<bool> AutoCheckAsync()
    {
        // Anything the user started owns the status text; an already-downloaded update is
        // waiting to be installed, and the dot has nothing left to say.
        if (IsBusy || UpdateReady) return true;

        if (UpdateAvailable)
        {
            if (_settings.Current.AutoInstallUpdates || _settings.Current.AutoDownloadUpdates)
                _ = DownloadAsync();
            return true;
        }

        // Skip quiet checks while the menu is open only if auto-install is off (when auto-install
        // is on, discovering and starting the download immediately is expected even if open).
        if (IsOpen && !_settings.Current.AutoInstallUpdates) return true;

        try
        {
            var hasUpdate = await _updates.CheckForUpdatesAsync().ConfigureAwait(true);
            if (_updates.State is not (UpdateState.Available or UpdateState.UpToDate))
            {
                return false;
            }

            if (!hasUpdate || _updates.LatestVersion is not { } latest) return true;

            UpdateAvailable = true;
            StatusText = string.Format(Str("L.Update.Available"),
                $"{latest.Major}.{latest.Minor}.{latest.Build}");
            AppLog.Info($"Automatic check found update {latest.Major}.{latest.Minor}.{latest.Build}.");
            UpdateFound?.Invoke(latest);

            if ((_settings.Current.AutoInstallUpdates || _settings.Current.AutoDownloadUpdates) && !IsBusy && !UpdateReady)
            {
                if (_activity.HasActiveWork)
                {
                    AppLog.Info($"Auto-update: deferring background download while '{_activity.GetBusyReason()}' is active.");
                    EnsureIdleWatcherRunning();
                }
                else
                {
                    _ = DownloadAsync();
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            // Logged, never shown: an unreachable network is the normal case here, and the
            // next attempt is retried shortly.
            AppLog.Info($"Automatic update check failed, will retry later ({ex.Message}).");
            return false;
        }
    }

    // ---- Appearance (color theme) ------------------------------------------
    // Segmented capsule slider in the menu popup binds to ThemeIndex / SetTheme.
    // Selecting a different theme saves the setting, animates the slider, and
    // restarts the app so the palette re-applies cleanly.

    public int ThemeIndex => ThemeIsLight ? 0 : 1;

    // ---- Quick Tool Wheel Style (Apple Liquid vs Fullscreen GTA) -----------

    public bool ToolWheelIsLiquid => !string.Equals(_settings.Current.ToolWheelStyle, "gta", StringComparison.OrdinalIgnoreCase);

    public bool ToolWheelIsGta => !ToolWheelIsLiquid;

    public int ToolWheelStyleIndex => ToolWheelIsLiquid ? 0 : 1;

    [RelayCommand]
    private void SetToolWheelStyle(string? indexStr)
    {
        var next = string.Equals(indexStr, "1", StringComparison.Ordinal) ? "gta" : "liquid";
        if (string.Equals(_settings.Current.ToolWheelStyle, next, StringComparison.OrdinalIgnoreCase))
            return;

        _settings.Current.ToolWheelStyle = next;
        _settings.Save();
        OnPropertyChanged(nameof(ToolWheelIsLiquid));
        OnPropertyChanged(nameof(ToolWheelIsGta));
        OnPropertyChanged(nameof(ToolWheelStyleIndex));
    }

    public bool ThemeIsDark
    {
        get => !string.Equals(_settings.Current.Theme, "light", StringComparison.OrdinalIgnoreCase);
        set { if (value) ApplyTheme("dark"); }
    }

    public bool ThemeIsLight
    {
        get => string.Equals(_settings.Current.Theme, "light", StringComparison.OrdinalIgnoreCase);
        set { if (value) ApplyTheme("light"); }
    }

    [RelayCommand]
    private void SetTheme(string? indexStr)
    {
        if (string.Equals(indexStr, "0", StringComparison.Ordinal))
            ApplyTheme("light");
        else if (string.Equals(indexStr, "1", StringComparison.Ordinal))
            ApplyTheme("dark");
    }

    private void ApplyTheme(string theme)
    {
        if (string.Equals(_settings.Current.Theme, theme, StringComparison.OrdinalIgnoreCase))
            return;

        _settings.Current.Theme = theme;
        _settings.Save();
        OnPropertyChanged(nameof(ThemeIsDark));
        OnPropertyChanged(nameof(ThemeIsLight));
        OnPropertyChanged(nameof(ThemeIndex));

        // Let the segmented slider complete its glide transition before restarting.
        var restartTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(260)
        };
        restartTimer.Tick += (_, _) =>
        {
            restartTimer.Stop();
            try
            {
                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exePath))
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exePath) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Theme change relaunch failed: {ex.Message}");
            }
            Application.Current.Shutdown();
        };
        restartTimer.Start();
    }

    [RelayCommand]
    private async Task CheckAsync()
    {
        if (IsBusy) return;
        IsChecking = true;
        UpdateAvailable = false;
        UpdateReady = false;
        StatusText = Str("L.Update.Checking");
        var shouldAutoDownload = false;
        try
        {
            var hasUpdate = await _updates.CheckForUpdatesAsync();
            if (hasUpdate && _updates.LatestVersion is { } latest)
            {
                UpdateAvailable = true;
                StatusText = string.Format(Str("L.Update.Available"),
                    $"{latest.Major}.{latest.Minor}.{latest.Build}");
                UpdateFound?.Invoke(latest);
                if ((_settings.Current.AutoInstallUpdates || _settings.Current.AutoDownloadUpdates) && !UpdateReady)
                    shouldAutoDownload = true;
            }
            else if (_updates.State == UpdateState.UpToDate)
            {
                var v = _updates.CurrentVersion;
                StatusText = string.Format(Str("L.Update.UpToDateVer"),
                    $"{v.Major}.{v.Minor}.{v.Build}");
            }
            else
            {
                // Precise, actionable reason instead of a generic message.
                StatusText = _updates.FailureReason switch
                {
                    UpdateFailureReason.NoReleases  => Str("L.Update.NoReleases"),
                    UpdateFailureReason.Network     => Str("L.Update.NoConnection"),
                    UpdateFailureReason.Timeout     => Str("L.Update.Timeout"),
                    UpdateFailureReason.ServerError => string.Format(Str("L.Update.ServerError"),
                                                          _updates.LastErrorDetail),
                    UpdateFailureReason.BadResponse => Str("L.Update.BadResponse"),
                    _                               => Str("L.Update.Failed"),
                };
            }
        }
        catch
        {
            StatusText = Str("L.Update.Failed");
        }
        finally
        {
            IsChecking = false;
        }

        // Trigger auto-download AFTER IsChecking is cleared so DownloadAsync() does not
        // bail out on its `if (IsBusy) return;` guard.
        if (shouldAutoDownload)
            await DownloadAsync();
    }

    [RelayCommand]
    private async Task DownloadAsync()
    {
        if (IsBusy) return;
        IsDownloading = true;
        Progress = 0;
        StatusText = Str("L.Update.Downloading");
        try
        {
            var progress = new Progress<double>(f => Progress = f);
            var ok = await _updates.DownloadUpdateAsync(progress);
            if (ok)
            {
                UpdateReady = true;
                UpdateAvailable = false;
                StatusText = Str("L.Update.Ready");
                if (_settings.Current.AutoInstallUpdates)
                    ScheduleAutoInstallIfEnabled();
                else
                    UpdateDownloaded?.Invoke();
            }
            else if (_updates.State == UpdateState.Failed)
            {
                // Map FailureReason to a user-readable string (same as CheckAsync).
                StatusText = _updates.FailureReason switch
                {
                    UpdateFailureReason.Timeout     => Str("L.Update.Timeout"),
                    UpdateFailureReason.Network     => Str("L.Update.NoConnection"),
                    UpdateFailureReason.ServerError => string.Format(Str("L.Update.ServerError"),
                                                          _updates.LastErrorDetail),
                    _                               => Str("L.Update.Failed"),
                };
                AppLog.Error($"Update download failed: {_updates.FailureReason} — {_updates.LastErrorDetail}");
            }
            else
            {
                // DownloadUrl was absent — the releases page was opened instead.
                StatusText = Str("L.Update.OpenedBrowser");
            }
        }
        catch (OperationCanceledException)
        {
            StatusText = Str("L.Update.Timeout");
        }
        catch (Exception ex)
        {
            StatusText = Str("L.Update.Failed");
            AppLog.Error($"DownloadAsync unhandled exception: {ex.Message}", ex);
        }
        finally
        {
            IsDownloading = false;
        }
    }

    [RelayCommand]
    private void Install()
    {
        CancelScheduledAutoInstall();
        if (_updates.LaunchInstaller())
            Application.Current.Shutdown();
        else
            _updates.OpenReleasesPage();
    }

    private void AbortCountdownOnActivity()
    {
        if (_autoInstallCountdownTimer is null) return;
        _autoInstallCountdownTimer.Stop();
        _autoInstallCountdownTimer = null;
        _autoInstallSecondsLeft = 0;
        AppLog.Info("Auto-update: user/app activity detected during countdown — deferring for another 30 min idle.");
        ScheduleAutoInstallIfEnabled();
    }

    private void EnsureIdleWatcherRunning()
    {
        if (_autoInstallIdlePollTimer is not null) return;

        _autoInstallIdlePollTimer = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(5),
        };
        _autoInstallIdlePollTimer.Tick += (_, _) =>
        {
            if (!_settings.Current.AutoInstallUpdates && !_settings.Current.AutoDownloadUpdates)
            {
                CancelScheduledAutoInstall();
                return;
            }

            // Deferred background download once active tasks settle.
            if (UpdateAvailable && !UpdateReady && !IsBusy)
            {
                if (!_activity.HasActiveWork)
                {
                    _ = DownloadAsync();
                }
                return;
            }

            if (!_settings.Current.AutoInstallUpdates || !UpdateReady)
            {
                CancelScheduledAutoInstall();
                return;
            }

            var eval = _activity.EvaluateAutoUpdate(_settings.Current.AutoInstallUpdates, UpdateReady, ConfiguredIdleThreshold);
            if (eval.State == AutoUpdateGateState.ReadyToInstall)
            {
                _autoInstallIdlePollTimer?.Stop();
                _autoInstallIdlePollTimer = null;
                ScheduleAutoInstallIfEnabled();
            }
            else if (eval.State == AutoUpdateGateState.BusyWithWork)
            {
                StatusText = Str("L.Update.WaitingForIdle");
            }
            else if (eval.State == AutoUpdateGateState.WaitingForIdle)
            {
                StatusText = FormatWaitingForInactivity(eval.RemainingIdle);
            }
        };
        _autoInstallIdlePollTimer.Start();
    }

    private void ScheduleAutoInstallIfEnabled()
    {
        if (!_settings.Current.AutoInstallUpdates || !UpdateReady || _autoInstallCountdownTimer is not null)
            return;

        var eval = _activity.EvaluateAutoUpdate(_settings.Current.AutoInstallUpdates, UpdateReady, ConfiguredIdleThreshold);
        if (eval.State == AutoUpdateGateState.BusyWithWork)
        {
            StatusText = Str("L.Update.WaitingForIdle");
            if (!_notifiedWaitingForIdle)
            {
                _notifiedWaitingForIdle = true;
                AppLog.Info($"Auto-update: deferred because '{eval.BusyReason}' is active.");
                AutoInstallNotice?.Invoke(StatusText);
            }
            EnsureIdleWatcherRunning();
            return;
        }

        if (eval.State == AutoUpdateGateState.WaitingForIdle)
        {
            StatusText = FormatWaitingForInactivity(eval.RemainingIdle);
            if (!_notifiedWaitingForIdle)
            {
                _notifiedWaitingForIdle = true;
                AppLog.Info($"Auto-update: update ready; waiting for {(int)ConfiguredIdleThreshold.TotalMinutes} min idle ({SmartAutoUpdatePolicy.RemainingWholeMinutes(eval.RemainingIdle)} min remaining).");
                AutoInstallNotice?.Invoke(StatusText);
            }
            EnsureIdleWatcherRunning();
            return;
        }

        if (eval.State != AutoUpdateGateState.ReadyToInstall)
            return;

        _autoInstallIdlePollTimer?.Stop();
        _autoInstallIdlePollTimer = null;
        _notifiedWaitingForIdle = false;

        _autoInstallSecondsLeft = 5;
        StatusText = FormatAutoInstallCountdown(_autoInstallSecondsLeft);
        AutoInstallNotice?.Invoke(StatusText);

        _autoInstallCountdownTimer = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _autoInstallCountdownTimer.Tick += (_, _) =>
        {
            if (!_settings.Current.AutoInstallUpdates || !UpdateReady)
            {
                CancelScheduledAutoInstall();
                return;
            }

            var liveEval = _activity.EvaluateAutoUpdate(_settings.Current.AutoInstallUpdates, UpdateReady, ConfiguredIdleThreshold);
            if (liveEval.State != AutoUpdateGateState.ReadyToInstall)
            {
                _autoInstallCountdownTimer?.Stop();
                _autoInstallCountdownTimer = null;
                ScheduleAutoInstallIfEnabled();
                return;
            }

            _autoInstallSecondsLeft--;
            if (_autoInstallSecondsLeft > 0)
            {
                StatusText = FormatAutoInstallCountdown(_autoInstallSecondsLeft);
                AutoInstallCountdownTick?.Invoke(StatusText);
                return;
            }

            _autoInstallCountdownTimer?.Stop();
            _autoInstallCountdownTimer = null;
            StatusText = Str("L.Update.AutoInstallingNow");
            AutoInstallCountdownTick?.Invoke(StatusText);
            InstallSilent();
        };
        _autoInstallCountdownTimer.Start();
    }

    private TimeSpan ConfiguredIdleThreshold =>
        TimeSpan.FromMinutes(Math.Clamp(_settings.Current.AutoUpdateIdleMinutes, 1, 240));

    private static string FormatWaitingForInactivity(TimeSpan remaining)
    {
        var mins = SmartAutoUpdatePolicy.RemainingWholeMinutes(remaining);
        var fmt = Str("L.Update.WaitingForInactivity");
        if (string.IsNullOrEmpty(fmt) || fmt == "L.Update.WaitingForInactivity")
            return Str("L.Update.WaitingForIdle");
        return string.Format(fmt, mins);
    }

    private static string FormatAutoInstallCountdown(int seconds)
    {
        var fmt = Str("L.Update.AutoInstallingCountdown");
        if (string.IsNullOrEmpty(fmt) || fmt == "L.Update.AutoInstallingCountdown")
            return Str("L.Update.AutoInstallingSoon");
        return string.Format(fmt, seconds);
    }

    private void CancelScheduledAutoInstall()
    {
        _autoInstallCountdownTimer?.Stop();
        _autoInstallCountdownTimer = null;
        _autoInstallIdlePollTimer?.Stop();
        _autoInstallIdlePollTimer = null;
        _autoInstallSecondsLeft = 0;
        _notifiedWaitingForIdle = false;
        if (UpdateReady)
            StatusText = Str("L.Update.Ready");
    }

    private void InstallSilent()
    {
        // Final safety gate immediately before launching the silent installer.
        var finalEval = _activity.EvaluateAutoUpdate(_settings.Current.AutoInstallUpdates, UpdateReady, ConfiguredIdleThreshold);
        if (finalEval.State != AutoUpdateGateState.ReadyToInstall)
        {
            AppLog.Info($"Auto-update: final gate deferred install ({finalEval.State}, busy='{finalEval.BusyReason ?? "none"}').");
            ScheduleAutoInstallIfEnabled();
            return;
        }

        if (_updates.LaunchInstaller(silent: true))
        {
            AppLog.Info("Auto-update: launched silent installer after 30+ min idle, shutting down app.");
            Application.Current.Shutdown();
        }
        else
        {
            AppLog.Warn("Auto-update: silent installer launch declined or unsupported (falling back to manual Install button).");
            StatusText = Str("L.Update.Ready");
        }
    }

    /// <summary>
    /// Measures what can be freed — downloaded IPA files including half-finished ones,
    /// cached icons, the catalog cache, leftover temporary files and logs from previous
    /// days — and lists it per group. Nothing is deleted here, so this is safe to press
    /// out of curiosity; the numbers are what "Clear cache" would remove.
    /// </summary>
    [RelayCommand]
    private async Task CheckCacheAsync()
    {
        if (IsCacheBusy) return;

        IsScanningCache = true;
        CacheProgress = 0;
        CacheGroups.Clear();
        CacheTotalText = "";
        CacheStatusText = Str("L.Cache.Scanning");
        try
        {
            // Name the group being walked: on a large Apps folder this is the only
            // sign that the scan is moving rather than stuck.
            var onGroup = new Progress<string>(key =>
                CacheStatusText = string.Format(Str("L.Cache.ScanningGroup"), Str(key)));

            _lastScan = await _cleanup.ScanAsync(onGroup);
            ShowScan(_lastScan);
        }
        catch (Exception ex)
        {
            AppLog.Error("Cache scan failed.", ex);
            _lastScan = null;
            CacheStatusText = Str("L.Cache.ScanFailed");
        }
        finally
        {
            IsScanningCache = false;
            NotifyCacheSelectionChanged();
        }
    }

    /// <summary>
    /// Deletes the selected cache categories after confirmation, reporting real progress.
    /// Leaves unselected categories, settings, the signed-in session and the user's own
    /// catalog entries untouched.
    /// </summary>
    [RelayCommand]
    private async Task ClearCacheAsync()
    {
        if (IsCacheBusy) return;

        // Refuse while transfers are in flight: the queue writes into AppsFolder, and
        // deleting a file mid-download would fail the transfer with a confusing I/O
        // error rather than anything that points back to this button.
        if (_operations.HasRunning)
        {
            CacheStatusText = Str("L.Cache.BusyDownloading");
            return;
        }

        // Measure first if the user went straight for the button, so the user sees the
        // categories and the figure in the confirmation is real rather than a guess.
        var report = _lastScan;
        if (report is null)
        {
            await CheckCacheAsync();
            report = _lastScan;
            if (report is null) return;
        }

        if (report.IsEmpty)
        {
            CacheStatusText = Str("L.Cache.AlreadyEmpty");
            return;
        }

        var selectedRows = CacheGroups.Where(g => g.IsSelected).ToList();
        if (selectedRows.Count == 0)
        {
            CacheStatusText = Str("L.Cache.NothingSelected");
            return;
        }

        var selectedReport = new CleanupReport
        {
            Groups = selectedRows.Select(r => r.Group).ToList(),
        };

        var confirm = ModernDialog.Confirm(
            string.Format(Str("L.Cache.ConfirmBody"), FormatSize(selectedReport.TotalBytes)),
            Str("L.Cache.ConfirmTitle"),
            ModernDialogType.Question,
            isDestructive: true);
        if (!confirm) return;

        IsClearingCache = true;
        NotifyCacheSelectionChanged();
        CacheProgress = 0;
        CacheStatusText = Str("L.Cache.Clearing");
        try
        {
            var progress = new Progress<CleanupProgress>(p =>
            {
                CacheProgress = p.Fraction;
                CacheStatusText = string.Format(Str("L.Cache.ClearingProgress"),
                                                FormatSize(p.BytesDone),
                                                FormatSize(p.BytesTotal));
            });

            var result = await _cleanup.CleanAsync(selectedReport, progress);

            CacheProgress = 1;
            var remainingGroups = CacheGroups
                .Where(g => !g.IsSelected)
                .Select(g => g.Group)
                .ToList();

            if (remainingGroups.Count > 0)
            {
                _lastScan = new CleanupReport { Groups = remainingGroups };
                ShowScan(_lastScan, forceUnselected: true);
            }
            else
            {
                CacheGroups.Clear();
                CacheTotalText = "";
                _lastScan = null;
            }

            CacheStatusText = result.SkippedFiles > 0
                ? string.Format(Str("L.Cache.DonePartial"), FormatSize(result.FreedBytes), result.SkippedFiles)
                : string.Format(Str("L.Cache.Done"), FormatSize(result.FreedBytes));
        }
        catch (Exception ex)
        {
            AppLog.Error("Clear cache failed.", ex);
            _lastScan = null;
            CacheStatusText = Str("L.Cache.Failed");
        }
        finally
        {
            IsClearingCache = false;
            NotifyCacheSelectionChanged();
        }
    }

    private void ShowScan(CleanupReport report, bool forceUnselected = false)
    {
        CacheGroups.Clear();
        if (report.IsEmpty)
        {
            CacheTotalText = "";
            CacheStatusText = Str("L.Cache.AlreadyEmpty");
            NotifyCacheSelectionChanged();
            return;
        }

        string[] segmentColors = ["#007AFF", "#AF52DE", "#34C759", "#FF9500", "#5AC8FA", "#8E8E93"];
        var nonEmpty = report.NonEmptyGroups.ToList();
        const double totalBarWidth = 252.0;
        var totalBytes = Math.Max(1.0, report.TotalBytes);

        // Allocate proportional bar widths while keeping every non-empty segment visible (>= 4px).
        var rawWidths = nonEmpty.Select(g => Math.Max(4.0, (g.Bytes / totalBytes) * totalBarWidth)).ToArray();
        var widthSum = rawWidths.Sum();
        var scale = widthSum > 0 ? totalBarWidth / widthSum : 1.0;

        for (var i = 0; i < nonEmpty.Count; i++)
        {
            var group = nonEmpty[i];
            var barWidth = Math.Max(2.0, rawWidths[i] * scale);
            var colorHex = segmentColors[i % segmentColors.Length];
            var brush = CreateFrozenBrush(colorHex);
            var row = new CacheGroupRow(
                group,
                Str(group.Key),
                FormatSize(group.Bytes),
                group.Path,
                barWidth,
                brush,
                isSelected: !forceUnselected && group.DefaultSelected);
            row.SelectionChanged += NotifyCacheSelectionChanged;
            CacheGroups.Add(row);
        }

        CacheTotalText = string.Format(Str("L.Cache.ScanTotal"),
                                       FormatSize(report.TotalBytes), report.TotalFiles);
        CacheStatusText = Str("L.Cache.ScanDone");
        NotifyCacheSelectionChanged();
    }

    private static System.Windows.Media.SolidColorBrush CreateFrozenBrush(string hex)
    {
        var color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
        var brush = new System.Windows.Media.SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        double size = bytes;
        var u = 0;
        while (size >= 1024 && u < units.Length - 1) { size /= 1024; u++; }
        return $"{size:0.#} {units[u]}";
    }

    /// <summary>Opens the detailed log viewer (used to copy errors for support).</summary>
    [RelayCommand]
    private void ShowLogs()
    {
        IsOpen = false;

        // Reuse an already-open log window instead of stacking duplicates.
        foreach (var w in Application.Current.Windows)
        {
            if (w is Views.LogWindow existing)
            {
                existing.Activate();
                return;
            }
        }

        var win = new Views.LogWindow
        {
            Owner = Application.Current.MainWindow,
        };
        win.Show();
    }

    private static string Str(string key) =>
        Application.Current.TryFindResource(key) as string ?? key;

    // ---- Rollback (password-gated) -----------------------------------------

    /// <summary>Checks the typed password and, if correct, loads the release list.</summary>
    [RelayCommand]
    private async Task UnlockRollbackAsync()
    {
        if (RollbackPasswordInput != RollbackPassword)
        {
            RollbackPasswordError = Str("L.Rollback.WrongPassword");
            return;
        }

        RollbackPasswordError = "";
        RollbackUnlocked = true;
        RollbackPasswordInput = "";
        await LoadRollbackReleasesAsync();
    }

    /// <summary>Re-locks the tool and drops whatever was loaded, so leaving the menu open
    /// unattended doesn't leave rollback armed for the next person to use the PC.</summary>
    [RelayCommand]
    private void LockRollback()
    {
        RollbackUnlocked = false;
        RollbackPasswordInput = "";
        RollbackPasswordError = "";
        RollbackStatusText = "";
        SelectedRollbackRelease = null;
        RollbackReleases.Clear();
    }

    private async Task LoadRollbackReleasesAsync()
    {
        IsLoadingReleases = true;
        RollbackStatusText = Str("L.Rollback.Loading");
        try
        {
            var releases = await _updates.ListReleasesAsync();
            RollbackReleases.Clear();
            // The current build has nothing to roll back to itself, so it is excluded —
            // whatever remains is strictly older or, for a pre-release channel, unreleased.
            foreach (var r in releases.Where(r => r.Version is null || r.Version != _updates.CurrentVersion))
                RollbackReleases.Add(r);

            SelectedRollbackRelease = RollbackReleases.FirstOrDefault();

            RollbackStatusText = RollbackReleases.Count > 0
                ? "" : Str("L.Rollback.NoReleases");
        }
        catch (Exception ex)
        {
            AppLog.Error("LoadRollbackReleasesAsync failed.", ex);
            RollbackStatusText = Str("L.Rollback.LoadFailed");
        }
        finally
        {
            IsLoadingReleases = false;
        }
    }

    /// <summary>Downloads the selected release's installer and hands off to it, exactly like
    /// a normal update install — the app closes so the installer can replace its files.</summary>
    [RelayCommand]
    private async Task RollbackAsync()
    {
        if (IsBusy || SelectedRollbackRelease is not { } release) return;

        var confirm = ModernDialog.Confirm(
            string.Format(Str("L.Rollback.ConfirmBody"), release.DisplayVersion),
            Str("L.Rollback.ConfirmTitle"),
            ModernDialogType.Warning,
            isDestructive: true);
        if (!confirm) return;

        IsRollingBack = true;
        Progress = 0;
        RollbackStatusText = Str("L.Rollback.Downloading");
        try
        {
            var progress = new Progress<double>(f => Progress = f);
            var ok = await _updates.DownloadReleaseAsync(release.Tag, progress);
            if (!ok)
            {
                RollbackStatusText = Str("L.Rollback.Failed");
                AppLog.Error($"Rollback download failed for tag '{release.Tag}'.");
                return;
            }

            AppLog.Info($"Rollback: launching installer for '{release.Tag}'.");
            if (_updates.LaunchInstaller())
                Application.Current.Shutdown();
            else
                RollbackStatusText = Str("L.Rollback.Failed");
        }
        catch (Exception ex)
        {
            AppLog.Error("RollbackAsync failed.", ex);
            RollbackStatusText = Str("L.Rollback.Failed");
        }
        finally
        {
            IsRollingBack = false;
        }
    }
}

/// <summary>One selectable line of the cache breakdown: category, size, path, bar width/brush, and checkbox state.</summary>
public sealed partial class CacheGroupRow : ObservableObject
{
    public CleanupGroup Group { get; }
    public string Label { get; }
    public string SizeText { get; }
    public string Path { get; }
    public double BarWidth { get; }
    public System.Windows.Media.Brush? AccentBrush { get; }

    [ObservableProperty]
    private bool _isSelected;

    public event Action? SelectionChanged;

    public CacheGroupRow(
        CleanupGroup group,
        string label,
        string sizeText,
        string path,
        double barWidth = 0,
        System.Windows.Media.Brush? accentBrush = null,
        bool isSelected = true)
    {
        Group = group;
        Label = label;
        SizeText = sizeText;
        Path = path;
        BarWidth = barWidth;
        AccentBrush = accentBrush;
        _isSelected = isSelected;
    }

    partial void OnIsSelectedChanged(bool value) => SelectionChanged?.Invoke();
}
