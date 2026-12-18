using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IPAStudio.App.Services;
using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Localization;
using IPAStudio.Core.Models;
using IPAStudio.Core.Services;
using Microsoft.Win32;

namespace IPAStudio.App.ViewModels;

/// <summary>
/// View-model row for one custom ringtone currently installed on the selected iPhone.
/// </summary>
public sealed partial class DeviceRingtoneRow : ObservableObject
{
    public DeviceRingtone Model { get; }

    public DeviceRingtoneRow(DeviceRingtone model) => Model = model;

    public string Name => Model.Name;
    public string FileName => Model.FileName;

    public string DetailsText
    {
        get
        {
            var parts = new List<string>(2);
            if (Model.DurationSeconds > 0.1)
                parts.Add($"{Model.DurationSeconds:0.0} {Loc.Get("L.Ringtones.SecShort")}");
            if (Model.SizeBytes > 0)
                parts.Add(FormatSize(Model.SizeBytes));
            return parts.Count > 0 ? string.Join(" · ", parts) : FileName;
        }
    }

    [ObservableProperty]
    private bool _isDeleting;

    private static string FormatSize(long bytes)
    {
        if (bytes >= 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.1} MB";
        return $"{Math.Max(1, bytes / 1024)} KB";
    }
}

/// <summary>
/// Ringtones Studio: loads any audio or video file, renders its interactive waveform,
/// trims to 30s (Ringtone) or 5s (Alert) with Fade In / Fade Out / Volume Normalization,
/// previews live audio, exports .m4r, and pushes directly into an iPhone's Ringtones list.
/// </summary>
public sealed partial class RingtonesViewModel : ObservableObject, IPageAware
{
    private readonly RingtoneService _ringtones;
    private readonly RingtoneAudioEngine _audio;
    private readonly DeviceService _devices;
    private readonly OperationService _operations;

    private INavigator? _navigator;
    private readonly DispatcherTimer _playheadTimer;
    private CancellationTokenSource? _loadTrackCts;
    private CancellationTokenSource? _loadDeviceCts;
    private CancellationTokenSource? _installCts;
    private Operation? _activeInstallOp;
    private string? _lastTempWavPath;

    /// <summary>Raised whenever waveform peaks, trim selection, fade toggles, or playhead change.</summary>
    public event Action? WaveformVisualChanged;

    public ObservableCollection<Device> ConnectedDevices { get; } = new();
    public ObservableCollection<DeviceRingtoneRow> InstalledRingtones { get; } = new();

    public RingtonesViewModel(
        RingtoneService ringtones,
        RingtoneAudioEngine audio,
        DeviceService devices,
        OperationService operations,
        AppActivityTracker? activity = null)
    {
        _ringtones = ringtones;
        _audio = audio;
        _devices = devices;
        _operations = operations;
        activity?.RegisterBusyProbe("ringtones", () => IsInstalling || IsLoadingTrack || IsPlaying);

        _playheadTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _playheadTimer.Tick += (_, _) =>
        {
            if (!IsPlaying) return;
            var elapsed = _audio.GetPreviewElapsedSeconds();
            CursorSeconds = Math.Min(TrimEndSeconds, TrimStartSeconds + elapsed);
            WaveformVisualChanged?.Invoke();
        };

        _devices.DeviceConnected += (_, _) => RunOnUi(RefreshConnectedDevices);
        _devices.DeviceDisconnected += (_, _) => RunOnUi(RefreshConnectedDevices);
        _devices.DeviceUpdated += (_, _) => RunOnUi(RefreshConnectedDevices);
    }

    // ────────────────────────── Track & Trimmer State ──────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTrack))]
    [NotifyPropertyChangedFor(nameof(CanInstallToDevice))]
    [NotifyPropertyChangedFor(nameof(CanSaveM4r))]
    [NotifyCanExecuteChangedFor(nameof(InstallToDeviceCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveM4rCommand))]
    private LoadedAudioTrack? _loadedTrack;

    public bool HasTrack => LoadedTrack is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInstallToDevice))]
    [NotifyPropertyChangedFor(nameof(CanSaveM4r))]
    [NotifyCanExecuteChangedFor(nameof(InstallToDeviceCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveM4rCommand))]
    private bool _isLoadingTrack;

    [ObservableProperty]
    private string? _trackError;

    [ObservableProperty]
    private string _trackFileName = "";

    [ObservableProperty]
    private string _trackFormatBadge = "";

    [ObservableProperty]
    private string _ringtoneName = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRingtoneMode))]
    [NotifyPropertyChangedFor(nameof(IsAlertMode))]
    [NotifyPropertyChangedFor(nameof(MaxAllowedSeconds))]
    [NotifyPropertyChangedFor(nameof(AutoSnapLabel))]
    private int _toneKindIndex; // 0 = Ringtone (30s), 1 = Alert (5s)

    public bool IsRingtoneMode => ToneKindIndex == 0;
    public bool IsAlertMode => ToneKindIndex == 1;
    public double MaxAllowedSeconds => ToneKindIndex == 1 ? 5.0 : 30.0;
    public string AutoSnapLabel => ToneKindIndex == 1
        ? Loc.Get("L.Ringtones.Auto5s")
        : Loc.Get("L.Ringtones.Auto30s");

    partial void OnToneKindIndexChanged(int value)
    {
        if (LoadedTrack is not null && TrimEndSeconds - TrimStartSeconds > MaxAllowedSeconds)
        {
            TrimEndSeconds = Math.Min(LoadedTrack.DurationSeconds, TrimStartSeconds + MaxAllowedSeconds);
            NotifyTrimMetrics();
        }
    }

    [ObservableProperty]
    private double _trimStartSeconds;

    [ObservableProperty]
    private double _trimEndSeconds;

    [ObservableProperty]
    private double _cursorSeconds;

    public double TrackDurationSeconds => LoadedTrack?.DurationSeconds ?? 0.0;
    public double SelectedDurationSeconds => Math.Max(0.0, TrimEndSeconds - TrimStartSeconds);
    public string RangeDisplayText => $"{FormatClock(TrimStartSeconds)} — {FormatClock(TrimEndSeconds)}";
    public string DurationDisplayText => $"{SelectedDurationSeconds:0.0} {Loc.Get("L.Ringtones.SecShort")}";
    public string CursorDisplayText => FormatClock(CursorSeconds);

    [ObservableProperty]
    private bool _fadeIn = true;

    partial void OnFadeInChanged(bool value) => WaveformVisualChanged?.Invoke();

    [ObservableProperty]
    private bool _fadeOut = true;

    partial void OnFadeOutChanged(bool value) => WaveformVisualChanged?.Invoke();

    [ObservableProperty]
    private bool _normalizeVolume;

    partial void OnNormalizeVolumeChanged(bool value) => WaveformVisualChanged?.Invoke();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayButtonLabel))]
    private bool _isPlaying;

    public string PlayButtonLabel => IsPlaying
        ? Loc.Get("L.Ringtones.Stop")
        : Loc.Get("L.Ringtones.Preview");

    // ────────────────────────── Install & Device State ──────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedDevice))]
    [NotifyPropertyChangedFor(nameof(HasSingleDevice))]
    [NotifyPropertyChangedFor(nameof(HasMultipleDevices))]
    [NotifyPropertyChangedFor(nameof(CanInstallToDevice))]
    [NotifyCanExecuteChangedFor(nameof(InstallToDeviceCommand))]
    [NotifyPropertyChangedFor(nameof(SelectedDeviceName))]
    [NotifyPropertyChangedFor(nameof(SelectedDeviceSubtitle))]
    [NotifyPropertyChangedFor(nameof(SelectedDeviceLinkText))]
    private Device? _selectedDevice;

    public bool HasSelectedDevice => SelectedDevice is not null;
    public bool HasSingleDevice => ConnectedDevices.Count == 1 && SelectedDevice is not null;
    public bool HasMultipleDevices => ConnectedDevices.Count > 1;
    public string SelectedDeviceName => SelectedDevice?.Name ?? "";
    public string SelectedDeviceLinkText => SelectedDevice is null ? "" : (SelectedDevice.IsNetworkLink ? "Wi-Fi" : "USB");

    public string SelectedDeviceSubtitle => SelectedDevice is null
        ? Loc.Get("L.Ringtones.NoDeviceHint")
        : string.Join(" · ", new[] { SelectedDevice.Model, string.IsNullOrWhiteSpace(SelectedDevice.OsVersion) ? "" : $"iOS {SelectedDevice.OsVersion}" }.Where(s => !string.IsNullOrWhiteSpace(s)));

    partial void OnSelectedDeviceChanged(Device? value)
    {
        if (value is not null)
            _ = LoadInstalledRingtonesAsync(value.Udid);
        else
        {
            InstalledRingtones.Clear();
            OnPropertyChanged(nameof(InstalledCountText));
            OnPropertyChanged(nameof(HasInstalledRingtones));
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInstallToDevice))]
    [NotifyPropertyChangedFor(nameof(CanSaveM4r))]
    [NotifyCanExecuteChangedFor(nameof(InstallToDeviceCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveM4rCommand))]
    private bool _isInstalling;

    [ObservableProperty]
    private double _installProgress;

    [ObservableProperty]
    private string _installStageText = "";

    [ObservableProperty]
    private bool _isLoadingDeviceRingtones;

    public bool CanInstallToDevice => HasTrack && HasSelectedDevice && !IsInstalling && !IsLoadingTrack;
    public bool CanSaveM4r => HasTrack && !IsInstalling && !IsLoadingTrack;
    public bool HasInstalledRingtones => InstalledRingtones.Count > 0;
    public string InstalledCountText => Loc.Format("L.Ringtones.Count", InstalledRingtones.Count);

    // ────────────────────────── Navigation ──────────────────────────

    public void OnNavigatedTo(INavigator navigator)
    {
        _navigator = navigator;
        RefreshConnectedDevices();
        if (SelectedDevice is not null)
            _ = LoadInstalledRingtonesAsync(SelectedDevice.Udid);
        WaveformVisualChanged?.Invoke();
    }

    [RelayCommand]
    private void Back()
    {
        StopPreviewInternal();
        _navigator?.GoBack();
    }

    [RelayCommand]
    private void GoHome()
    {
        StopPreviewInternal();
        _navigator?.GoTo(Page.Devices);
    }

    [RelayCommand]
    private void SetToneKind(string? idxStr)
    {
        ToneKindIndex = string.Equals(idxStr, "1", StringComparison.Ordinal) ? 1 : 0;
    }

    // ────────────────────────── File Loading & Trimming ──────────────────────────

    [RelayCommand]
    private void PickFile()
    {
        var dlg = new OpenFileDialog
        {
            Title = Loc.Get("L.Ringtones.PickDialogTitle"),
            Filter = "Аудио и видео|*.mp3;*.m4a;*.m4r;*.wav;*.aac;*.flac;*.ogg;*.wma;*.mp4;*.mov;*.mkv;*.webm;*.m4v|Все файлы|*.*",
        };
        if (dlg.ShowDialog() == true)
            _ = LoadMediaFileAsync(dlg.FileName);
    }

    public async Task LoadMediaFileAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

        StopPreviewInternal();
        _loadTrackCts?.Cancel();
        _loadTrackCts?.Dispose();
        var cts = new CancellationTokenSource();
        _loadTrackCts = cts;

        IsLoadingTrack = true;
        TrackError = null;

        try
        {
            var track = await _audio.LoadTrackAsync(path, peakBars: 140, cts.Token).ConfigureAwait(true);
            if (cts.IsCancellationRequested || !ReferenceEquals(_loadTrackCts, cts))
            {
                TryDeleteTempWav(track.TempDecodedWavPath);
                return;
            }

            TryDeleteTempWav(_lastTempWavPath);
            _lastTempWavPath = track.TempDecodedWavPath;

            LoadedTrack = track;
            TrackFileName = track.FileName;
            TrackFormatBadge = track.FormatBadge;
            RingtoneName = Path.GetFileNameWithoutExtension(track.FileName);

            var targetLen = Math.Min(MaxAllowedSeconds, track.DurationSeconds);
            TrimStartSeconds = 0;
            TrimEndSeconds = targetLen;
            CursorSeconds = 0;
            NotifyTrimMetrics();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            TrackError = ex.Message;
            AppLog.Warn($"Ringtones: failed loading '{path}': {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_loadTrackCts, cts))
                IsLoadingTrack = false;
        }
    }

    public void UpdateTrimRange(double startSec, double endSec, double? cursorSec = null)
    {
        if (LoadedTrack is null) return;
        var dur = LoadedTrack.DurationSeconds;
        var clampedStart = Math.Clamp(startSec, 0, Math.Max(0, dur - 0.5));
        var clampedEnd = Math.Clamp(endSec, clampedStart + 0.5, dur);
        if (clampedEnd - clampedStart > MaxAllowedSeconds)
            clampedEnd = clampedStart + MaxAllowedSeconds;

        TrimStartSeconds = clampedStart;
        TrimEndSeconds = clampedEnd;
        if (cursorSec.HasValue)
            CursorSeconds = Math.Clamp(cursorSec.Value, 0, dur);
        NotifyTrimMetrics();
    }

    [RelayCommand]
    private void AutoSelectCenter()
    {
        if (LoadedTrack is null) return;
        StopPreviewInternal();
        var len = Math.Min(MaxAllowedSeconds, LoadedTrack.DurationSeconds);
        var start = Math.Max(0, (LoadedTrack.DurationSeconds - len) / 2.0);
        UpdateTrimRange(start, start + len, start);
    }

    [RelayCommand]
    private void ToggleFadeIn() => FadeIn = !FadeIn;

    [RelayCommand]
    private void ToggleFadeOut() => FadeOut = !FadeOut;

    [RelayCommand]
    private void ToggleNormalize() => NormalizeVolume = !NormalizeVolume;

    [RelayCommand]
    private void TogglePreview()
    {
        if (LoadedTrack is null) return;
        if (IsPlaying)
        {
            StopPreviewInternal();
            return;
        }

        try
        {
            var opts = BuildTrimOptions();
            CursorSeconds = TrimStartSeconds;
            IsPlaying = true;
            _audio.StartPreview(LoadedTrack, opts, () => RunOnUi(() =>
            {
                IsPlaying = false;
                _playheadTimer.Stop();
                CursorSeconds = TrimStartSeconds;
                WaveformVisualChanged?.Invoke();
            }));
            _playheadTimer.Start();
            WaveformVisualChanged?.Invoke();
        }
        catch (Exception ex)
        {
            IsPlaying = false;
            TrackError = ex.Message;
            AppLog.Warn($"Ringtones: preview failed: {ex.Message}");
        }
    }

    private void StopPreviewInternal()
    {
        _playheadTimer.Stop();
        _audio.StopPreview();
        if (IsPlaying)
        {
            IsPlaying = false;
            WaveformVisualChanged?.Invoke();
        }
    }

    // ────────────────────────── Save .m4r & Install to iPhone ──────────────────────────

    [RelayCommand(CanExecute = nameof(CanSaveM4r))]
    private async Task SaveM4rAsync()
    {
        if (LoadedTrack is null) return;
        StopPreviewInternal();

        var safeName = SanitizeFileName(string.IsNullOrWhiteSpace(RingtoneName) ? "Ringtone" : RingtoneName);
        var dlg = new SaveFileDialog
        {
            Title = Loc.Get("L.Ringtones.SaveM4r"),
            FileName = $"{safeName}.m4r",
            Filter = "iPhone Ringtone (*.m4r)|*.m4r",
            DefaultExt = ".m4r",
        };
        if (dlg.ShowDialog() != true) return;

        IsInstalling = true;
        InstallProgress = 25;
        InstallStageText = Loc.Get("L.Ringtones.StageEncode");
        TrackError = null;

        try
        {
            var opts = BuildTrimOptions();
            await _audio.EncodeTrimmedM4rAsync(LoadedTrack, opts, dlg.FileName).ConfigureAwait(true);
            InstallProgress = 100;
            InstallStageText = Loc.Format("L.Ringtones.SavedToPc", Path.GetFileName(dlg.FileName));
            ShowToast(Loc.Get("L.Tools.Ringtones"), InstallStageText, "✓");
        }
        catch (Exception ex)
        {
            TrackError = ex.Message;
            AppLog.Warn($"Ringtones: Save .m4r failed: {ex.Message}");
        }
        finally
        {
            IsInstalling = false;
        }
    }

    [RelayCommand]
    private void CancelInstall()
    {
        try { _installCts?.Cancel(); } catch { }
        var op = _activeInstallOp;
        if (op is not null && op.IsRunning)
            op.Finish(OperationState.Cancelled);
        IsInstalling = false;
        InstallProgress = 0;
        InstallStageText = "";
    }

    [RelayCommand(CanExecute = nameof(CanInstallToDevice))]
    private async Task InstallToDeviceAsync()
    {
        if (LoadedTrack is null || SelectedDevice is null) return;
        StopPreviewInternal();

        var device = SelectedDevice;
        var opts = BuildTrimOptions();
        var isAlert = IsAlertMode;
        var tempM4r = Path.Combine(Path.GetTempPath(), $"ipastudio_out_{Guid.NewGuid():N}.m4r");
        using var cts = new CancellationTokenSource();
        _installCts = cts;

        var op = _operations.Start(new Operation(
            OperationKind.Ringtone,
            Page.Ringtones,
            Loc.Get("L.Tools.Ringtones"),
            $"{opts.DisplayName} → {device.Name}",
            returnDevice: device,
            cancel: () => RunOnUi(CancelInstall)));
        _activeInstallOp = op;

        IsInstalling = true;
        InstallProgress = 15;
        InstallStageText = Loc.Get("L.Ringtones.StageEncode");
        op.Progress = 15;
        op.Detail = InstallStageText;
        TrackError = null;

        try
        {
            await _audio.EncodeTrimmedM4rAsync(LoadedTrack, opts, tempM4r, cts.Token).ConfigureAwait(true);

            var durationMs = (long)Math.Round(opts.EffectiveDurationSeconds * 1000.0);
            var progress = new Progress<RingtoneProgress>(p =>
            {
                if (cts.IsCancellationRequested) return;
                InstallProgress = p.Percent;
                InstallStageText = Loc.Get(p.StageKey);
                op.Progress = p.Percent;
                op.Detail = InstallStageText;
            });

            var result = await _ringtones
                .InstallRingtoneAsync(device.Udid, tempM4r, opts.DisplayName, durationMs, progress, cts.Token, isAlertTone: isAlert)
                .ConfigureAwait(true);

            if (cts.IsCancellationRequested)
            {
                if (op.IsRunning) op.Finish(OperationState.Cancelled);
                return;
            }

            if (result.Success && result.Installed is not null)
            {
                InstalledRingtones.Insert(0, new DeviceRingtoneRow(result.Installed));
                OnPropertyChanged(nameof(InstalledCountText));
                OnPropertyChanged(nameof(HasInstalledRingtones));
                op.Finish(OperationState.Done, Loc.Format("L.Ringtones.InstallSuccess", opts.DisplayName, device.Name));
                ShowToast(
                    Loc.Get("L.Tools.Ringtones"),
                    Loc.Format("L.Ringtones.InstallSuccess", opts.DisplayName, device.Name),
                    "✓");
            }
            else
            {
                TrackError = result.Error ?? Loc.Get("L.Ringtones.InstallFailed");
                op.Finish(OperationState.Failed, TrackError);
            }
        }
        catch (OperationCanceledException)
        {
            if (op.IsRunning) op.Finish(OperationState.Cancelled);
        }
        catch (Exception ex)
        {
            TrackError = ex.Message;
            if (op.IsRunning) op.Finish(OperationState.Failed, ex.Message);
            AppLog.Warn($"Ringtones: install to {device.Name} failed: {ex.Message}");
        }
        finally
        {
            try { if (File.Exists(tempM4r)) File.Delete(tempM4r); } catch { }
            if (ReferenceEquals(_installCts, cts))
                _installCts = null;
            if (ReferenceEquals(_activeInstallOp, op))
                _activeInstallOp = null;
            IsInstalling = false;
        }
    }

    [RelayCommand]
    private async Task RefreshDeviceRingtonesAsync()
    {
        if (SelectedDevice is null) return;
        await LoadInstalledRingtonesAsync(SelectedDevice.Udid).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task DeleteDeviceRingtoneAsync(DeviceRingtoneRow? row)
    {
        if (row is null || SelectedDevice is null || row.IsDeleting) return;
        row.IsDeleting = true;
        try
        {
            var ok = await _ringtones.DeleteRingtoneAsync(SelectedDevice.Udid, row.FileName).ConfigureAwait(true);
            if (ok)
            {
                InstalledRingtones.Remove(row);
                OnPropertyChanged(nameof(InstalledCountText));
                OnPropertyChanged(nameof(HasInstalledRingtones));
                ShowToast(Loc.Get("L.Tools.Ringtones"), Loc.Format("L.Ringtones.Deleted", row.Name), "✓");
            }
        }
        finally
        {
            row.IsDeleting = false;
        }
    }

    // ────────────────────────── Helpers ──────────────────────────

    private void RefreshConnectedDevices()
    {
        var currentUdid = SelectedDevice?.Udid;
        ConnectedDevices.Clear();
        foreach (var d in _devices.ConnectedDevices)
            ConnectedDevices.Add(d);

        SelectedDevice = ConnectedDevices.FirstOrDefault(d =>
            string.Equals(d.Udid, currentUdid, StringComparison.OrdinalIgnoreCase))
            ?? ConnectedDevices.FirstOrDefault();

        OnPropertyChanged(nameof(HasSelectedDevice));
        OnPropertyChanged(nameof(HasSingleDevice));
        OnPropertyChanged(nameof(HasMultipleDevices));
        OnPropertyChanged(nameof(SelectedDeviceName));
        OnPropertyChanged(nameof(SelectedDeviceSubtitle));
        OnPropertyChanged(nameof(SelectedDeviceLinkText));
        OnPropertyChanged(nameof(CanInstallToDevice));
        InstallToDeviceCommand.NotifyCanExecuteChanged();
        SaveM4rCommand.NotifyCanExecuteChanged();
    }

    private async Task LoadInstalledRingtonesAsync(string udid)
    {
        _loadDeviceCts?.Cancel();
        _loadDeviceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _loadDeviceCts = cts;

        IsLoadingDeviceRingtones = true;
        try
        {
            var list = await _ringtones.ListDeviceRingtonesAsync(udid, cts.Token).ConfigureAwait(true);
            if (cts.IsCancellationRequested || !ReferenceEquals(_loadDeviceCts, cts)) return;

            InstalledRingtones.Clear();
            foreach (var rt in list)
                InstalledRingtones.Add(new DeviceRingtoneRow(rt));

            OnPropertyChanged(nameof(InstalledCountText));
            OnPropertyChanged(nameof(HasInstalledRingtones));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Debug(() => $"Ringtones: list load skipped ({ex.Message})");
        }
        finally
        {
            if (ReferenceEquals(_loadDeviceCts, cts))
                IsLoadingDeviceRingtones = false;
        }
    }

    private RingtoneTrimOptions BuildTrimOptions() => new()
    {
        StartSeconds = TrimStartSeconds,
        EndSeconds = TrimEndSeconds,
        MaxDurationSeconds = MaxAllowedSeconds,
        FadeIn = FadeIn,
        FadeOut = FadeOut,
        NormalizeVolume = NormalizeVolume,
        DisplayName = string.IsNullOrWhiteSpace(RingtoneName) ? "Ringtone" : RingtoneName.Trim(),
    };

    private void NotifyTrimMetrics()
    {
        OnPropertyChanged(nameof(TrackDurationSeconds));
        OnPropertyChanged(nameof(SelectedDurationSeconds));
        OnPropertyChanged(nameof(RangeDisplayText));
        OnPropertyChanged(nameof(DurationDisplayText));
        OnPropertyChanged(nameof(CursorDisplayText));
        WaveformVisualChanged?.Invoke();
    }

    private static string FormatClock(double seconds)
    {
        var s = Math.Max(0, seconds);
        var m = (int)(s / 60);
        var rem = s % 60;
        return $"{m:00}:{rem:00.0}";
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = string.Concat(name.Select(c => invalid.Contains(c) ? '_' : c)).Trim();
        return string.IsNullOrWhiteSpace(clean) ? "Ringtone" : clean;
    }

    private static void TryDeleteTempWav(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void RunOnUi(Action action)
    {
        var d = Application.Current?.Dispatcher;
        if (d is null || d.CheckAccess()) action();
        else d.InvokeAsync(action);
    }

    private static void ShowToast(string title, string message, string icon)
    {
        if (Application.Current?.MainWindow?.DataContext is ShellViewModel shell)
            shell.ShowToast(title, message, icon);
    }
}
