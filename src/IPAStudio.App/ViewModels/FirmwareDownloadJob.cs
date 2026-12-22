using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IPAStudio.Core.Localization;
using IPAStudio.Core.Models;

namespace IPAStudio.App.ViewModels;

public enum FirmwareJobState
{
    Queued,
    Running,
    Reconnecting,
    Paused,
    WaitingSchedule,
    Done,
    Failed,
}

/// <summary>
/// One firmware download in the queue. Each job owns its own cancellation source so that
/// pausing or stopping a single row never touches the neighbours, which is what the old
/// single shared token got wrong.
/// </summary>
public sealed partial class FirmwareDownloadJob : ObservableObject
{
    public FirmwareDevice Device { get; }
    public FirmwareRelease Firmware { get; }
    public FirmwareRelease Release => Firmware;
    public string DestinationPath { get; }
    public bool IsSingleDownload { get; set; }

    /// <summary>True when the user explicitly paused this job so auto-resume and schedules leave it paused.</summary>
    public bool IsUserPaused { get; set; }

    /// <summary>True once the job has been permanently stopped/removed so late async tasks cannot restart it.</summary>
    public bool IsStopped { get; set; }

    /// <summary>True once obsolete firmwares for this job's device were already pruned when this download started.</summary>
    public bool ObsoletePrunedForThisRun { get; set; }

    /// <summary>Set by the queue runner; the job itself only exposes the request to stop.</summary>
    public CancellationTokenSource? Cts { get; set; }

    private readonly Action<FirmwareDownloadJob> _pause;
    private readonly Action<FirmwareDownloadJob> _resume;
    private readonly Action<FirmwareDownloadJob> _stop;
    private readonly Action<FirmwareDownloadJob>? _moveUp;
    private readonly Action<FirmwareDownloadJob>? _moveDown;

    public FirmwareDownloadJob(
        FirmwareDevice device,
        FirmwareRelease firmware,
        string destinationPath,
        Action<FirmwareDownloadJob> pause,
        Action<FirmwareDownloadJob> resume,
        Action<FirmwareDownloadJob> stop,
        bool isSingleDownload = false,
        Action<FirmwareDownloadJob>? moveUp = null,
        Action<FirmwareDownloadJob>? moveDown = null)
    {
        Device = device;
        Firmware = firmware;
        DestinationPath = destinationPath;
        IsSingleDownload = isSingleDownload;
        _pause = pause;
        _resume = resume;
        _stop = stop;
        _moveUp = moveUp;
        _moveDown = moveDown;
        Title = $"{device.Name} · iOS {firmware.Version}";
        Subtitle = $"{firmware.BuildId} · {device.Identifier}";
        StatusText = Loc.Get("L.Firmware.Job.Queued");
    }

    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _subtitle = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PercentText))]
    private double _progress;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string? _errorText;
    [ObservableProperty] private long _downloaded;
    [ObservableProperty] private long _total;
    [ObservableProperty] private double _bytesPerSecond;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActive))]
    [NotifyPropertyChangedFor(nameof(IsNetworkDownloading))]
    [NotifyPropertyChangedFor(nameof(CanPause))]
    [NotifyPropertyChangedFor(nameof(CanResume))]
    [NotifyPropertyChangedFor(nameof(IsFinished))]
    [NotifyPropertyChangedFor(nameof(IsScheduled))]
    private FirmwareJobState _state = FirmwareJobState.Queued;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNetworkDownloading))]
    private bool _isAssembling;

    public bool IsActive => State is FirmwareJobState.Running or FirmwareJobState.Reconnecting;
    public bool IsNetworkDownloading => IsActive && !IsAssembling;
    public bool CanPause => State is FirmwareJobState.Running or FirmwareJobState.Reconnecting or FirmwareJobState.Queued or FirmwareJobState.WaitingSchedule;
    public bool CanResume => State is FirmwareJobState.Paused or FirmwareJobState.Failed or FirmwareJobState.WaitingSchedule;
    public bool IsFinished => State is FirmwareJobState.Done;
    public bool IsScheduled => State is FirmwareJobState.WaitingSchedule;
    public string PercentText => $"{Progress:F0}%";

    /// <summary>Total is only known after the first HEAD, so fall back to the catalog size.</summary>
    public long ExpectedTotal => Total > 0 ? Total : Firmware.FileSize;

    public string SizeText => ExpectedTotal <= 0
        ? "—"
        : $"{Downloaded / 1024d / 1024d:F0} / {ExpectedTotal / 1024d / 1024d:F0} MB";

    public string SpeedText => BytesPerSecond <= 0 ? "" : $"{BytesPerSecond / 1024d / 1024d:F1} MB/s";

    partial void OnDownloadedChanged(long value)
    {
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(RemainingText));
    }

    partial void OnTotalChanged(long value) => OnPropertyChanged(nameof(SizeText));

    partial void OnBytesPerSecondChanged(double value)
    {
        OnPropertyChanged(nameof(SpeedText));
        OnPropertyChanged(nameof(RemainingText));
    }

    public string RemainingText
    {
        get
        {
            if (BytesPerSecond <= 0 || ExpectedTotal <= Downloaded) return "";
            var totalSec = (long)Math.Ceiling((ExpectedTotal - Downloaded) / BytesPerSecond);
            if (totalSec <= 0) return "";
            if (totalSec < 60)
            {
                var fmt = Loc.Get("L.Firmware.Job.LeftSeconds");
                return string.IsNullOrEmpty(fmt)
                    ? string.Format(Loc.Get("L.Firmware.Job.LeftMinutes"), 1)
                    : string.Format(fmt, totalSec);
            }
            if (totalSec >= 3600)
            {
                var hours = totalSec / 3600;
                var mins = (totalSec % 3600) / 60;
                return string.Format(Loc.Get("L.Firmware.Job.LeftHours"), hours, mins);
            }
            else
            {
                var mins = Math.Max(1, (long)Math.Round(totalSec / 60.0));
                return string.Format(Loc.Get("L.Firmware.Job.LeftMinutes"), mins);
            }
        }
    }

    [ObservableProperty] private bool _canMoveUp;
    [ObservableProperty] private bool _canMoveDown;

    [RelayCommand] private void Pause() => _pause(this);
    [RelayCommand] private void Resume() => _resume(this);
    [RelayCommand] private void Stop() => _stop(this);
    [RelayCommand] private void MoveUp() => _moveUp?.Invoke(this);
    [RelayCommand] private void MoveDown() => _moveDown?.Invoke(this);

    public string FileName => Path.GetFileName(DestinationPath);
}
