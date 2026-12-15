using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IPAStudio.App.Services;
using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Localization;
using IPAStudio.Core.Models;
using IPAStudio.Core.Services;
using Microsoft.Win32;

namespace IPAStudio.App.ViewModels;

public sealed partial class FirmwareViewModel : ObservableObject, IPageAware
{
    private readonly FirmwareCatalogService _catalog;
    private readonly FirmwareDownloadService _downloads;
    private readonly SettingsService _settings;
    private readonly OperationService _operations;
    private readonly StatisticsService _stats;
    private INavigator? _navigator;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _firmwaresCts;
    private System.Threading.Timer? _scheduleTimer;
    private List<FirmwareDevice> _allDevices = new();
    private List<FirmwareRelease> _deviceFirmwares = new();
    private readonly Dictionary<FirmwareDownloadJob, Operation> _jobOperations = new();
    private readonly Dictionary<FirmwareDownloadJob, Task> _runningJobs = new();
    private readonly SemaphoreSlim _diskAssemblyGate = new(1, 1);
    private readonly string _jobsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "IPAStudio", "firmware-jobs.json");
    private bool _startupResumeAsked;

    public static int[] AvailableHours { get; } = Enumerable.Range(0, 24).ToArray();

    public IReadOnlyList<FirmwareDevice> AllDevices => _allDevices;

    public ObservableCollection<FirmwareDevice> CatalogDevices { get; } = new();
    public ObservableCollection<FirmwareDevice> MyDevices { get; } = new();
    public ObservableCollection<FirmwareReleaseItem> Firmwares { get; } = new();

    /// <summary>Live download queue: one row per firmware, each independently controllable.</summary>
    public ObservableCollection<FirmwareDownloadJob> Jobs { get; } = new();

    /// <summary>
    /// Asked by the view when interrupted downloads are found at startup. Returning true
    /// resumes them. Kept as a hook so the ViewModel never talks to MessageBox directly.
    /// </summary>
    public Func<IReadOnlyList<FirmwarePendingDownload>, bool>? ConfirmResumePending { get; set; }

    public FirmwareViewModel(FirmwareCatalogService catalog, FirmwareDownloadService downloads,
        SettingsService settings, OperationService operations, StatisticsService stats)
    {
        _catalog = catalog;
        _downloads = downloads;
        _settings = settings;
        _operations = operations;
        _stats = stats;
        DestinationFolder = string.IsNullOrWhiteSpace(settings.Current.FirmwareFolder)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "IPA Studio", "Firmwares")
            : settings.Current.FirmwareFolder;
        SegmentCount = Math.Clamp(settings.Current.FirmwareDownloadThreads, 1, 16);
        AutoCheckIntervalIsMinutes = settings.Current.FirmwareCheckIntervalIsMinutes;
        var totalMin = settings.Current.FirmwareCheckIntervalMinutes > 0
            ? settings.Current.FirmwareCheckIntervalMinutes
            : settings.Current.FirmwareCheckIntervalHours * 60;
        AutoCheckIntervalValue = AutoCheckIntervalIsMinutes
            ? Math.Clamp(totalMin, 1, 120)
            : Math.Clamp(totalMin / 60, 1, 72);

        System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged += (_, e) =>
        {
            if (e.IsAvailable)
            {
                System.Windows.Application.Current?.Dispatcher?.InvokeAsync(() =>
                {
                    AddActivityLog("🌐", Loc.Get("L.Firmware.NetworkRestored"));
                    RecomputeAggregate();
                });
            }
        };
        IsAutoCheckEnabled = settings.Current.FirmwareAutoCheckEnabled;
        VerifyHash = settings.Current.FirmwareVerifyHash;
        _isScheduleEnabled = settings.Current.FirmwareScheduleEnabled;
        _scheduleStartHour = Math.Clamp(settings.Current.FirmwareScheduleStartHour, 0, 23);
        _scheduleEndHour = Math.Clamp(settings.Current.FirmwareScheduleEndHour, 0, 23);
        IsSequentialDownload = settings.Current.FirmwareDownloadSequential;
        IsAutoStartOnLaunchEnabled = settings.Current.FirmwareAutoStartOnLaunch;
        IsAutoDismissHistoryEnabled = settings.Current.FirmwareAutoDismissHistory;
        IsAutoDeleteObsoleteEnabled = settings.Current.FirmwareAutoDeleteObsolete;
        IsAutoResumePendingEnabled = settings.Current.FirmwareAutoResumePending;
        Jobs.CollectionChanged += OnJobsChanged;
        MyDevices.CollectionChanged += (_, _) => UpdateDeviceActionLabels();
        RestoreMyDevices();
        UpdateDeviceActionLabels();
        LoadPersistedJobs();
        RefreshAutoUpdateTimestamps();
        _scheduleTimer = new System.Threading.Timer(_ =>
        {
            EvaluateSchedule();
            CheckAutoTssInterval();
        }, null, TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15));

        if (IsAutoStartOnLaunchEnabled)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(2000);
                await System.Windows.Application.Current.Dispatcher.InvokeAsync(async () =>
                {
                    if (MyDevices.Count > 0 && !IsChecking)
                    {
                        await StartFirmwareWorkflowAsync();
                    }
                });
            });
        }
    }

    [ObservableProperty] private bool _isSingleDownloadMode;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ServiceStatusBadgeText))]
    private bool _isAutoCheckEnabled = true;

    partial void OnIsAutoCheckEnabledChanged(bool value)
    {
        _settings.Current.FirmwareAutoCheckEnabled = value;
        _settings.Save();
        OnPropertyChanged(nameof(ServiceStatusBadgeText));
    }
    [ObservableProperty] private bool _isScheduleEnabled;
    [ObservableProperty] private int _scheduleStartHour;
    [ObservableProperty] private int _scheduleEndHour = 6;
    [ObservableProperty] private FirmwareDevice? _selectedSingleDevice;
    [ObservableProperty] private string _directUrlInput = "";
    [ObservableProperty] private bool _isSettingsOpen;
    [ObservableProperty] private int _settingsTab;
    [ObservableProperty] private bool _verifyHash = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ServiceStatusBadgeText))]
    private bool _isSequentialDownload;

    [ObservableProperty] private bool _isAutoStartOnLaunchEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ServiceStatusBadgeText))]
    [NotifyPropertyChangedFor(nameof(IsServiceActive))]
    [NotifyPropertyChangedFor(nameof(IsWorkflowRunning))]
    [NotifyPropertyChangedFor(nameof(WorkflowButtonText))]
    [NotifyPropertyChangedFor(nameof(WorkflowButtonIcon))]
    [NotifyPropertyChangedFor(nameof(WorkflowButtonTooltip))]
    private bool _isWorkflowActive;

    public bool IsWorkflowRunning => IsWorkflowActive || HasActiveJobs || IsChecking;
    public string WorkflowButtonText => IsWorkflowRunning ? Loc.Get("L.Firmware.StopWorkflow") : Loc.Get("L.Firmware.StartWorkflow");
    public string WorkflowButtonIcon => IsWorkflowRunning ? "\uE71A" : "\uE768";
    public string WorkflowButtonTooltip => IsWorkflowRunning ? Loc.Get("L.Firmware.StopWorkflowTooltip") : Loc.Get("L.Firmware.StartWorkflowTooltip");

    public void NotifyWorkflowStateChanged()
    {
        OnPropertyChanged(nameof(IsWorkflowRunning));
        OnPropertyChanged(nameof(WorkflowButtonText));
        OnPropertyChanged(nameof(WorkflowButtonIcon));
        OnPropertyChanged(nameof(WorkflowButtonTooltip));
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ServiceStatusBadgeText))]
    [NotifyPropertyChangedFor(nameof(IsServiceActive))]
    private bool _isServicePaused;

    public bool IsServiceActive => IsChecking || IsWorkflowActive || HasActiveJobs || Jobs.Any(j => j.State == FirmwareJobState.Queued);

    public string ServiceStatusBadgeText
    {
        get
        {
            if (IsChecking) return Loc.Get("L.Firmware.Service.Checking");
            if (IsServicePaused) return Loc.Get("L.Firmware.ServicePaused");
            if (HasActiveJobs)
            {
                var active = Jobs.FirstOrDefault(j => j.IsActive);
                return active is not null
                    ? $"{active.Device.Name} · {active.Progress:F0}%"
                    : string.Format(Loc.Get("L.Firmware.Service.Downloading"), ActiveCount);
            }
            if (Jobs.Any(j => j.State == FirmwareJobState.Queued)) return Loc.Get("L.Firmware.ServiceQueuePending");
            if (IsAutoCheckEnabled)
            {
                return HasTssCheckInfo ? LastTssCheckText : Loc.Get("L.Firmware.Service.Active");
            }
            return Loc.Get("L.Firmware.Service.Disabled");
        }
    }

    partial void OnIsSequentialDownloadChanged(bool value)
    {
        _settings.Current.FirmwareDownloadSequential = value;
        _settings.Save();
        if (!value)
        {
            StartAllQueuedJobs();
        }
        else
        {
            ProcessNextQueuedJob();
        }
    }

    partial void OnIsAutoStartOnLaunchEnabledChanged(bool value)
    {
        _settings.Current.FirmwareAutoStartOnLaunch = value;
        _settings.Save();
    }

    public ObservableCollection<FirmwareReleaseItem> SingleFirmwares { get; } = new();
    public FirmwareDownloadJob? ActiveJob => Jobs.FirstOrDefault(j => j.IsActive) ?? Jobs.LastOrDefault();

    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private FirmwareDevice? _selectedCatalogDevice;
    [ObservableProperty] private FirmwareDevice? _selectedDevice;
    [ObservableProperty] private FirmwareReleaseItem? _selectedFirmware;
    [ObservableProperty] private string _destinationFolder = "";
    partial void OnDestinationFolderChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            _settings.Current.FirmwareFolder = value;
            _settings.Save();
        }
    }
    [ObservableProperty] private int _segmentCount = 4;
    partial void OnSegmentCountChanged(int value)
    {
        _settings.Current.FirmwareDownloadThreads = value;
        _settings.Save();
    }
    [ObservableProperty] private bool _signedOnly = true;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ServiceStatusBadgeText))]
    [NotifyPropertyChangedFor(nameof(IsServiceActive))]
    [NotifyPropertyChangedFor(nameof(IsWorkflowRunning))]
    [NotifyPropertyChangedFor(nameof(WorkflowButtonText))]
    [NotifyPropertyChangedFor(nameof(WorkflowButtonIcon))]
    [NotifyPropertyChangedFor(nameof(WorkflowButtonTooltip))]
    private bool _isChecking;
    [ObservableProperty] private int _selectedFirmwareCount;
    [ObservableProperty] private string _batchButtonText = "";
    [ObservableProperty] private bool _areAllSignedSelected;
    [ObservableProperty] private string _checkAllButtonText = "";
    [ObservableProperty] private string _downloadAllButtonText = "";
    public bool HasBatchSelection => SelectedFirmwareCount > 0;
    public bool HasMultipleDevices => MyDevices.Count > 1;
    public bool HasDevices => MyDevices.Count > 0;

    partial void OnSelectedFirmwareCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasBatchSelection));
        UpdateBatchButtonText();
    }

    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string? _errorText;
    [ObservableProperty] private bool _autoUpdateSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutoCheckIntervalBadgeText))]
    [NotifyPropertyChangedFor(nameof(AutoCheckIntervalSliderMin))]
    [NotifyPropertyChangedFor(nameof(AutoCheckIntervalSliderMax))]
    [NotifyPropertyChangedFor(nameof(AutoCheckIntervalSliderTick))]
    private bool _autoCheckIntervalIsMinutes;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutoCheckIntervalBadgeText))]
    [NotifyPropertyChangedFor(nameof(AutoCheckIntervalHours))]
    private int _autoCheckIntervalValue = 6;

    public int AutoCheckIntervalHours => AutoCheckIntervalIsMinutes
        ? Math.Max(1, AutoCheckIntervalValue / 60)
        : AutoCheckIntervalValue;

    public double AutoCheckIntervalSliderMin => 1;
    public double AutoCheckIntervalSliderMax => AutoCheckIntervalIsMinutes ? 120 : 72;
    public double AutoCheckIntervalSliderTick => 1;

    public string AutoCheckIntervalBadgeText => AutoCheckIntervalIsMinutes
        ? $"{AutoCheckIntervalValue} {Loc.Get("L.Units.MinutesShort")}"
        : $"{AutoCheckIntervalValue} {Loc.Get("L.Units.HoursShort")}";

    [RelayCommand]
    private void SetCheckIntervalUnit(string unit)
    {
        var isMin = string.Equals(unit, "min", StringComparison.OrdinalIgnoreCase);
        if (AutoCheckIntervalIsMinutes == isMin) return;

        if (isMin)
        {
            AutoCheckIntervalIsMinutes = true;
            AutoCheckIntervalValue = Math.Clamp(AutoCheckIntervalValue * 60, 1, 120);
        }
        else
        {
            AutoCheckIntervalIsMinutes = false;
            AutoCheckIntervalValue = Math.Clamp((int)Math.Round(AutoCheckIntervalValue / 60.0), 1, 72);
        }
        _lastPeriodicAutoCheck = DateTime.UtcNow;
        PersistDownloadSettings();
    }

    partial void OnAutoCheckIntervalValueChanged(int value)
    {
        PersistDownloadSettings();
    }

    // Aggregate state for the right-hand overall panel.
    [ObservableProperty] private double _overallProgress;
    [ObservableProperty] private string _overallSizeText = "";
    [ObservableProperty] private string _overallSpeedText = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ServiceStatusBadgeText))]
    [NotifyPropertyChangedFor(nameof(IsServiceActive))]
    private int _activeCount;
    [ObservableProperty] private int _finishedCount;
    private int _previousActiveCount;
    [ObservableProperty] private string _lastCheckText = "—";
    [ObservableProperty] private string _lastDownloadText = "—";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ServiceStatusBadgeText))]
    private string _lastTssCheckText = "";
    [ObservableProperty] private bool _isHistoryOpen;
    [ObservableProperty] private ObservableCollection<FirmwareLogEntry> _activityLogs = new();
    [ObservableProperty] private ObservableCollection<FirmwareLogEntry> _filteredActivityLogs = new();
    [ObservableProperty] private string _historyFilter = "All"; // "All", "Error", "Download"
    [ObservableProperty] private int _errorLogCount;
    public bool HasErrors => ErrorLogCount > 0;
    [ObservableProperty] private bool _isAutoDismissHistoryEnabled;
    [ObservableProperty] private bool _isAutoDeleteObsoleteEnabled;
    [ObservableProperty] private bool _isAutoResumePendingEnabled = true;

    partial void OnIsAutoDeleteObsoleteEnabledChanged(bool value)
    {
        _settings.Current.FirmwareAutoDeleteObsolete = value;
        _settings.Save();
    }

    partial void OnIsAutoResumePendingEnabledChanged(bool value)
    {
        _settings.Current.FirmwareAutoResumePending = value;
        _settings.Save();
    }

    partial void OnIsAutoDismissHistoryEnabledChanged(bool value)
    {
        _settings.Current.FirmwareAutoDismissHistory = value;
        _settings.Save();
    }

    private CancellationTokenSource? _autoDismissCts;
    partial void OnIsHistoryOpenChanged(bool value)
    {
        _autoDismissCts?.Cancel();
        _autoDismissCts?.Dispose();
        _autoDismissCts = null;

        if (value && IsAutoDismissHistoryEnabled)
        {
            _autoDismissCts = new CancellationTokenSource();
            var token = _autoDismissCts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(5000, token);
                    if (!token.IsCancellationRequested)
                    {
                        await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                        {
                            if (IsHistoryOpen) IsHistoryOpen = false;
                        });
                    }
                }
                catch (OperationCanceledException) { }
            }, token);
        }
    }

    [RelayCommand] private void CloseHistory() => IsHistoryOpen = false;

    [RelayCommand]
    private void SetHistoryFilter(string filter)
    {
        HistoryFilter = filter ?? "All";
    }

    partial void OnHistoryFilterChanged(string value) => ApplyHistoryFilter();

    private void ApplyHistoryFilter()
    {
        System.Windows.Application.Current?.Dispatcher?.InvokeAsync(() =>
        {
            FilteredActivityLogs.Clear();
            IEnumerable<FirmwareLogEntry> source = ActivityLogs;
            if (string.Equals(HistoryFilter, "Error", StringComparison.OrdinalIgnoreCase))
            {
                source = source.Where(e => e.IsError);
            }
            else if (string.Equals(HistoryFilter, "Download", StringComparison.OrdinalIgnoreCase))
            {
                source = source.Where(e => string.Equals(e.Category, "Download", StringComparison.OrdinalIgnoreCase));
            }
            foreach (var item in source)
            {
                FilteredActivityLogs.Add(item);
            }
        });
    }

    public bool HasTssCheckInfo => !string.IsNullOrEmpty(LastTssCheckText);
    partial void OnLastTssCheckTextChanged(string value) => OnPropertyChanged(nameof(HasTssCheckInfo));

    public bool HasJobs => Jobs.Count > 0;
    public bool HasActiveJobs => ActiveCount > 0;
    public bool HasResumableJobs => Jobs.Any(j => j.CanResume);
    public bool HasFinishedJobs => Jobs.Any(j => j.State == FirmwareJobState.Done);

    public void AddActivityLog(string icon, string message, string category = "All")
    {
        if (category == "All")
        {
            if (icon == "❌" || icon == "⚠️") category = "Error";
            else if (icon == "⬇️" || icon == "✅" || icon == "▶️" || icon == "⏸️" || icon == "⏳") category = "Download";
        }
        var entry = new FirmwareLogEntry
        {
            Icon = icon,
            Message = message,
            Timestamp = DateTime.Now,
            Category = category
        };
        System.Windows.Application.Current?.Dispatcher?.InvokeAsync(() =>
        {
            ActivityLogs.Insert(0, entry);
            while (ActivityLogs.Count > 100) ActivityLogs.RemoveAt(ActivityLogs.Count - 1);
            if (entry.IsError)
            {
                ErrorLogCount++;
                OnPropertyChanged(nameof(HasErrors));
            }
            ApplyHistoryFilter();
        });
    }

    [RelayCommand] private void ToggleHistory() => IsHistoryOpen = !IsHistoryOpen;

    [RelayCommand]
    private void ClearHistory()
    {
        ActivityLogs.Clear();
        FilteredActivityLogs.Clear();
        ErrorLogCount = 0;
        OnPropertyChanged(nameof(HasErrors));
    }

    partial void OnActiveCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasActiveJobs));
        NotifyWorkflowStateChanged();
    }

    partial void OnSearchTextChanged(string value) => ApplyDeviceFilter();

    partial void OnSignedOnlyChanged(bool value)
    {
        ApplyFirmwareFilter();
        if (SelectedSingleDevice is not null)
            _ = LoadSingleFirmwaresAsync(SelectedSingleDevice);
    }

    partial void OnSelectedSingleDeviceChanged(FirmwareDevice? value)
    {
        _ = LoadSingleFirmwaresAsync(value);
    }

    partial void OnVerifyHashChanged(bool value)
    {
        _settings.Current.FirmwareVerifyHash = value;
        _settings.Save();
    }

    partial void OnIsScheduleEnabledChanged(bool value)
    {
        _settings.Current.FirmwareScheduleEnabled = value;
        _settings.Save();
        EvaluateSchedule();
    }

    partial void OnScheduleStartHourChanged(int value)
    {
        _settings.Current.FirmwareScheduleStartHour = Math.Clamp(value, 0, 23);
        _settings.Save();
        EvaluateSchedule();
    }

    partial void OnScheduleEndHourChanged(int value)
    {
        _settings.Current.FirmwareScheduleEndHour = Math.Clamp(value, 0, 23);
        _settings.Save();
        EvaluateSchedule();
    }

    private bool IsBlockedBySchedule() => IsScheduleEnabled && !IsCurrentTimeInSchedule();

    public bool IsCurrentTimeInSchedule()
    {
        if (!IsScheduleEnabled) return true;
        var now = DateTime.Now.Hour;
        if (ScheduleStartHour == ScheduleEndHour) return true;
        if (ScheduleStartHour < ScheduleEndHour)
            return now >= ScheduleStartHour && now < ScheduleEndHour;
        else
            return now >= ScheduleStartHour || now < ScheduleEndHour;
    }

    private void EvaluateSchedule()
    {
        System.Windows.Application.Current?.Dispatcher?.InvokeAsync(() =>
        {
            // Prune completed jobs whose files were deleted externally from destination folder
            // and remove any accidental duplicate jobs with identical destination path
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = Jobs.Count - 1; i >= 0; i--)
            {
                var j = Jobs[i];
                if (j.State == FirmwareJobState.Done && !File.Exists(j.DestinationPath))
                {
                    Jobs.RemoveAt(i);
                    continue;
                }
                if (!seenPaths.Add(j.DestinationPath))
                {
                    Jobs.RemoveAt(i);
                }
            }

            if (!IsScheduleEnabled)
            {
                RecomputeAggregate();
                return;
            }

            var inSchedule = IsCurrentTimeInSchedule();
            if (!inSchedule)
            {
                var scheduledText = string.Format(Loc.Get("L.Firmware.Job.Scheduled"), ScheduleStartHour, ScheduleEndHour);
                foreach (var job in Jobs.Where(j => j.IsActive || j.State == FirmwareJobState.Queued || j.State == FirmwareJobState.WaitingSchedule).ToList())
                {
                    job.IsAssembling = false;
                    job.State = FirmwareJobState.WaitingSchedule;
                    job.StatusText = scheduledText;
                    job.BytesPerSecond = 0;
                    job.Cts?.Cancel();
                }
            }
            else
            {
                foreach (var job in Jobs.Where(j => j.IsScheduled).ToList())
                {
                    ResumeJob(job);
                }
                ProcessNextQueuedJob();
            }
            RecomputeAggregate();
        });
    }

    private DateTime _lastPeriodicAutoCheck = DateTime.UtcNow;

    private void CheckAutoTssInterval()
    {
        if (!IsAutoCheckEnabled || MyDevices.Count == 0 || IsChecking) return;
        var interval = AutoCheckIntervalIsMinutes
            ? TimeSpan.FromMinutes(Math.Clamp(AutoCheckIntervalValue, 1, 120))
            : TimeSpan.FromHours(Math.Clamp(AutoCheckIntervalValue, 1, 72));
        if (DateTime.UtcNow - _lastPeriodicAutoCheck >= interval)
        {
            _lastPeriodicAutoCheck = DateTime.UtcNow;
            System.Windows.Application.Current?.Dispatcher?.InvokeAsync(async () =>
            {
                await StartFirmwareWorkflowAsync();
            });
        }
    }

    private List<FirmwareDevice> _selectedWorkflowDevices = new();

    public void UpdateSelectedWorkflowDevices(IEnumerable<FirmwareDevice> devices)
    {
        _selectedWorkflowDevices = devices.ToList();
    }

    partial void OnSelectedFirmwareChanged(FirmwareReleaseItem? value) => EnqueueDownloadCommand.NotifyCanExecuteChanged();

    public void UpdateBatchSelectionSummary()
    {
        var selected = Firmwares.Count(f => f.IsSelected);
        SelectedFirmwareCount = selected;
        var signed = Firmwares.Where(f => f.Signed).ToList();
        AreAllSignedSelected = signed.Count > 0 && signed.All(f => f.IsSelected);
        UpdateBatchButtonText();
    }

    private void UpdateBatchButtonText()
    {
        if (SelectedFirmwareCount > 0)
            BatchButtonText = string.Format(Loc.Get("L.Firmware.DownloadSelected"), SelectedFirmwareCount);
        else
            BatchButtonText = Loc.Get("L.Firmware.DownloadAllSigned");
    }

    public void UpdateDeviceActionLabels()
    {
        var count = MyDevices.Count;
        CheckAllButtonText = count > 0
            ? string.Format(Loc.Get("L.Firmware.CheckAllDevicesBatch"), count)
            : Loc.Get("L.Firmware.CheckAll");
        DownloadAllButtonText = count > 0
            ? string.Format(Loc.Get("L.Firmware.DownloadAllDevicesBatch"), count)
            : Loc.Get("L.Firmware.DownloadAllSigned");
        OnPropertyChanged(nameof(HasMultipleDevices));
        OnPropertyChanged(nameof(HasDevices));
    }

    [RelayCommand]
    private void ToggleSelectAllSigned()
    {
        var signedItems = Firmwares.Where(f => f.Signed).ToList();
        if (signedItems.Count == 0) return;

        bool targetState = !AreAllSignedSelected;
        foreach (var item in signedItems)
        {
            item.IsSelected = targetState;
        }
        UpdateBatchSelectionSummary();
    }

    [RelayCommand]
    private async Task CheckFirmwaresAsync()
    {
        if (IsChecking) return;
        IsChecking = true;
        StatusText = Loc.Get("L.Firmware.Checking");

        try
        {
            if (IsSingleDownloadMode)
            {
                if (SelectedSingleDevice is not null)
                {
                    await LoadSingleFirmwaresAsync(SelectedSingleDevice);
                    StatusText = Loc.Get("L.Firmware.CheckCompleted");
                    LastTssCheckText = string.Format(Loc.Get("L.Firmware.LastChecked"), DateTime.Now.ToString("dd.MM.yyyy HH:mm:ss"));
                    AddActivityLog("🔄", string.Format(Loc.Get("L.Firmware.Log.CheckedTss"), SelectedSingleDevice.Name));
                }
            }
            else
            {
                if (SelectedDevice is not null)
                {
                    await LoadFirmwaresAsync(SelectedDevice);
                    StatusText = Loc.Get("L.Firmware.CheckCompleted");
                    LastTssCheckText = string.Format(Loc.Get("L.Firmware.LastChecked"), DateTime.Now.ToString("dd.MM.yyyy HH:mm:ss"));
                    AddActivityLog("🔄", string.Format(Loc.Get("L.Firmware.Log.CheckedTss"), SelectedDevice.Name));
                }
                else if (MyDevices.Count > 0)
                {
                    await CheckAllDevicesCoreAsync();
                }
            }
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
        }
        finally
        {
            IsChecking = false;
        }
    }

    [RelayCommand]
    private async Task CheckAllDevicesAsync()
    {
        if (IsChecking) return;
        IsChecking = true;
        StatusText = Loc.Get("L.Firmware.CheckingAll");

        try
        {
            await CheckAllDevicesCoreAsync();
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
        }
        finally
        {
            IsChecking = false;
        }
    }

    private async Task CheckAllDevicesCoreAsync()
    {
        var count = 0;
        foreach (var dev in MyDevices.ToList())
        {
            try
            {
                await _catalog.GetDeviceAsync(dev.Identifier);
                TouchLastCheck(dev.Identifier);
                count++;
            }
            catch { }
        }

        if (SelectedDevice is not null)
        {
            var cached = _catalog.GetCachedDevice(SelectedDevice.Identifier);
            if (cached is not null)
            {
                _deviceFirmwares = cached.Firmwares.OrderByDescending(f => f.ReleaseDate ?? f.UploadDate).ToList();
                ApplyFirmwareFilter();
            }
        }

        RefreshAutoUpdateTimestamps();
        LastTssCheckText = string.Format(Loc.Get("L.Firmware.LastChecked"), DateTime.Now.ToString("dd.MM.yyyy HH:mm:ss"));
        StatusText = string.Format(Loc.Get("L.Firmware.CheckAllCompleted"), count);
        AddActivityLog("🔄", string.Format(Loc.Get("L.Firmware.Log.CheckedAllTss"), count));
    }

    [RelayCommand] private void SwitchToDevicesMode() => IsSingleDownloadMode = false;
    [RelayCommand] private void SwitchToSingleMode() => IsSingleDownloadMode = true;

    [RelayCommand]
    private void ToggleAutoCheck()
    {
        IsAutoCheckEnabled = !IsAutoCheckEnabled;
        _settings.Current.FirmwareAutoCheckEnabled = IsAutoCheckEnabled;
        _settings.Save();
    }

    [RelayCommand] private void ToggleSettings() => IsSettingsOpen = !IsSettingsOpen;
    [RelayCommand] private void OpenSettings() => IsSettingsOpen = true;
    [RelayCommand]
    private void CloseSettings()
    {
        PersistDownloadSettings();
        IsSettingsOpen = false;
    }

    [RelayCommand]
    private void SetThreads(object? arg)
    {
        if (arg is string s && int.TryParse(s, out var t))
            SegmentCount = Math.Clamp(t, 1, 16);
        else if (arg is int i)
            SegmentCount = Math.Clamp(i, 1, 16);
        PersistDownloadSettings();
    }

    [RelayCommand]
    private void CleanCache()
    {
        _downloads.CleanupInvalidTemporaryFiles(DestinationFolder, TimeSpan.Zero);
        StatusText = Loc.Get("L.Firmware.Settings.CleanCache");
    }

    [RelayCommand]
    private void ToggleActiveJobPause()
    {
        var job = ActiveJob;
        if (job is null) return;
        if (job.CanPause) PauseJob(job);
        else if (job.CanResume) ResumeJob(job);
    }

    [RelayCommand]
    private void CancelActiveJob()
    {
        var job = ActiveJob;
        if (job is not null) StopJob(job);
    }

    partial void OnSelectedDeviceChanged(FirmwareDevice? value)
    {
        var subscription = value is null
            ? null
            : _settings.Current.FirmwareSubscriptions.FirstOrDefault(s => s.Identifier == value.Identifier);
        AutoUpdateSelected = subscription is not null;
        RemoveDeviceCommand.NotifyCanExecuteChanged();
        EnqueueDownloadCommand.NotifyCanExecuteChanged();
        RefreshAutoUpdateTimestamps();
        _ = LoadFirmwaresAsync(value);
    }

    partial void OnSelectedCatalogDeviceChanged(FirmwareDevice? value) => AddDeviceCommand.NotifyCanExecuteChanged();

    public async void OnNavigatedTo(INavigator navigator)
    {
        _navigator = navigator;
        if (MyDevices.Count == 0) RestoreMyDevices();
        if (Jobs.Count == 0) LoadPersistedJobs();
        if (_allDevices.Count == 0) await LoadDevicesAsync();
        NotifyWorkflowStateChanged();
    }

    [RelayCommand] private void GoBack() => _navigator?.GoBack();
    [RelayCommand] private void GoHome() => _navigator?.GoHome();

    [RelayCommand]
    private void BrowseFolder()
    {
        var initial = Directory.Exists(DestinationFolder) ? DestinationFolder : null;
        var dialog = new OpenFolderDialog
        {
            InitialDirectory = initial,
            Title = Loc.Get("L.Firmware.Folder")
        };
        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            DestinationFolder = dialog.FolderName;
            _settings.Current.FirmwareFolder = DestinationFolder;
            _settings.Save();
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        _allDevices.Clear();
        await LoadDevicesAsync();
    }

    [RelayCommand] private void OpenFolder()
    {
        if (Directory.Exists(DestinationFolder))
            Process.Start(new ProcessStartInfo("explorer.exe", DestinationFolder) { UseShellExecute = true });
    }

    // ---------------------------------------------------------------- queue

    private bool CanEnqueueDownload() => SelectedDevice is not null && SelectedFirmware is not null;

    [RelayCommand(CanExecute = nameof(CanEnqueueDownload))]
    private void EnqueueDownload()
    {
        if (SelectedDevice is null || SelectedFirmware is null) return;
        var release = SelectedFirmware.Release;
        PersistDownloadSettings();
        var destination = Path.Combine(DestinationFolder,
            FirmwareDownloadService.BuildFileName(SelectedDevice.Name, release.Version));

        // Re-queuing the same file should revive the existing row rather than duplicate it,
        // otherwise two runners would fight over the same manifest and part files.
        var existing = Jobs.FirstOrDefault(j =>
            string.Equals(j.DestinationPath, destination, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            if (existing.CanResume) ResumeJob(existing);
            return;
        }

        var job = new FirmwareDownloadJob(SelectedDevice, release, destination, PauseJob, ResumeJob, StopJob);
        Jobs.Add(job);
        _ = RunJobAsync(job);
    }

    [RelayCommand]
    private void DownloadFirmware(object? arg)
    {
        var release = arg switch
        {
            FirmwareRelease r => r,
            FirmwareReleaseItem item => item.Release,
            _ => null
        };
        if (release is null) return;
        var device = SelectedDevice ?? new FirmwareDevice
        {
            Name = !string.IsNullOrWhiteSpace(release.Identifier) ? release.Identifier : "Apple Device",
            Identifier = release.Identifier
        };

        PersistDownloadSettings();
        var destination = Path.Combine(DestinationFolder,
            FirmwareDownloadService.BuildFileName(device.Name, release.Version));

        var existing = Jobs.FirstOrDefault(j =>
            string.Equals(j.DestinationPath, destination, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            if (existing.CanResume) ResumeJob(existing);
            return;
        }

        var job = new FirmwareDownloadJob(device, release, destination, PauseJob, ResumeJob, StopJob, isSingleDownload: false);
        Jobs.Add(job);
        _ = RunJobAsync(job);
    }

    [RelayCommand]
    private void DownloadSingleFirmware(object? arg)
    {
        var release = arg switch
        {
            FirmwareRelease r => r,
            FirmwareReleaseItem item => item.Release,
            _ => null
        };
        if (release is null) return;
        var device = SelectedSingleDevice ?? new FirmwareDevice
        {
            Name = !string.IsNullOrWhiteSpace(release.Identifier) ? release.Identifier : "Apple Device",
            Identifier = release.Identifier
        };

        PersistDownloadSettings();
        var destination = Path.Combine(DestinationFolder,
            FirmwareDownloadService.BuildFileName(device.Name, release.Version));

        var existing = Jobs.FirstOrDefault(j =>
            string.Equals(j.DestinationPath, destination, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            if (existing.CanResume) ResumeJob(existing);
            return;
        }

        var job = new FirmwareDownloadJob(device, release, destination, PauseJob, ResumeJob, StopJob, isSingleDownload: true, MoveJobUp, MoveJobDown);
        Jobs.Add(job);
        _ = RunJobAsync(job);
    }

    [RelayCommand]
    private void DownloadSelected()
    {
        var device = SelectedDevice;
        if (device is null) return;

        var itemsToDownload = SelectedFirmwareCount > 0
            ? Firmwares.Where(f => f.IsSelected).Select(f => f.Release).ToList()
            : Firmwares.Where(f => f.Signed).Select(f => f.Release).ToList();

        if (itemsToDownload.Count == 0)
        {
            StatusText = Loc.Get("L.Firmware.NoFirmwaresToDownload");
            return;
        }

        EnqueueBatchReleases(device, itemsToDownload, isSingle: false);
    }

    [RelayCommand]
    private void DownloadAllSigned()
    {
        var device = SelectedDevice;
        if (device is null) return;

        var signedReleases = _deviceFirmwares.Where(f => f.Signed).ToList();
        if (signedReleases.Count == 0)
        {
            StatusText = Loc.Get("L.Firmware.NoFirmwaresToDownload");
            return;
        }

        EnqueueBatchReleases(device, signedReleases, isSingle: false);
    }

    [RelayCommand]
    private async Task ToggleFirmwareWorkflowAsync()
    {
        if (IsWorkflowRunning)
        {
            await StopWorkflowServiceAsync();
        }
        else
        {
            await StartFirmwareWorkflowAsync();
        }
    }

    [RelayCommand]
    private async Task StopWorkflowServiceAsync()
    {
        IsServicePaused = false;
        IsWorkflowActive = false;
        IsChecking = false;

        PauseAll();

        var activeJobs = Jobs.Where(j => j.State is FirmwareJobState.Running or FirmwareJobState.Reconnecting or FirmwareJobState.Queued).ToList();
        foreach (var job in activeJobs)
        {
            await StopJobCoreAsync(job);
        }

        StatusText = Loc.Get("L.Firmware.ServiceStopped");
        AddActivityLog("⏹️", Loc.Get("L.Firmware.Log.ServiceStopped"), "All");
        OnPropertyChanged(nameof(ServiceStatusBadgeText));
        OnPropertyChanged(nameof(IsServiceActive));
        NotifyWorkflowStateChanged();
    }

    [RelayCommand]
    private async Task StartFirmwareWorkflowAsync()
    {
        if (MyDevices.Count == 0 || IsChecking) return;
        IsChecking = true;
        IsWorkflowActive = true;
        IsServicePaused = false;
        NotifyWorkflowStateChanged();
        StatusText = Loc.Get("L.Firmware.CheckingAll");
        PersistDownloadSettings();

        // Targets: All devices configured in MyDevices
        var targets = MyDevices.ToList();

        var totalEnqueued = 0;
        var totalResumed = 0;
        var totalUpToDate = 0;

        try
        {
            AddActivityLog("🚀", string.Format(Loc.Get("L.Firmware.Log.WorkflowStarted"), targets.Count), "All");

            // 1. Clean up invalid/corrupt temporary parts
            _downloads.CleanupInvalidTemporaryFiles(DestinationFolder);

            // 2. Prune obsolete/unsigned firmwares for monitored devices if enabled
            if (IsAutoDeleteObsoleteEnabled)
            {
                try
                {
                    var activeSignedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var device in targets)
                    {
                        var cached = _catalog.GetCachedDevice(device.Identifier) ?? await _catalog.GetDeviceAsync(device.Identifier);
                        if (cached is null) continue;
                        foreach (var signedRel in cached.Firmwares.Where(f => f.Signed))
                        {
                            activeSignedNames.Add(FirmwareDownloadService.BuildFileName(device.Name, signedRel.Version));
                        }
                    }
                    var prunedCount = _downloads.PruneObsoleteFirmwares(DestinationFolder, targets, activeSignedNames);
                    if (prunedCount > 0)
                    {
                        AddActivityLog("🗑️", string.Format(Loc.Get("L.Firmware.Log.ObsoletePruned"), $"{prunedCount} шт."), "All");
                    }
                }
                catch (Exception ex)
                {
                    AddActivityLog("⚠️", $"Ошибка очистки устаревших прошивок: {ex.Message}", "Error");
                }
            }

            // 3. Collect target releases and verify disk space before queueing
            var releasesToProcess = new List<(FirmwareDevice Device, FirmwareRelease Release, string Destination, string PartPath)>();
            foreach (var device in targets)
            {
                var cached = _catalog.GetCachedDevice(device.Identifier)
                    ?? await _catalog.GetDeviceAsync(device.Identifier);
                if (cached is null) continue;

                TouchLastCheck(device.Identifier);

                var signed = cached.Firmwares.Where(f => f.Signed).ToList();
                if (signed.Count == 0) continue;

                var targetReleases = new List<FirmwareRelease>();
                if (SelectedDevice?.Identifier == device.Identifier && Firmwares.Any(f => f.IsSelected))
                {
                    targetReleases = Firmwares.Where(f => f.IsSelected).Select(f => f.Release).ToList();
                }
                else
                {
                    var latest = signed
                        .OrderByDescending(f => f.ReleaseDate ?? f.UploadDate ?? DateTime.MinValue)
                        .ThenByDescending(f => f.Version, StringComparer.OrdinalIgnoreCase)
                        .FirstOrDefault();
                    if (latest is not null) targetReleases.Add(latest);
                }

                foreach (var release in targetReleases)
                {
                    var destination = Path.Combine(DestinationFolder,
                        FirmwareDownloadService.BuildFileName(device.Name, release.Version));
                    var partPath = destination + ".part";

                    var fileOnDiskValid = File.Exists(destination) && release.FileSize > 0 && new FileInfo(destination).Length == release.FileSize;
                    if (fileOnDiskValid)
                    {
                        totalUpToDate++;
                        AddActivityLog("✅", $"{device.Name} ({release.Version}) — актуальна и скачана", "Download");
                        continue;
                    }

                    releasesToProcess.Add((device, release, destination, partPath));
                }
            }

            // Free disk space check
            long totalEstimatedBytes = 0;
            foreach (var r in releasesToProcess)
            {
                var currentPartBytes = File.Exists(r.PartPath) ? new FileInfo(r.PartPath).Length : 0;
                totalEstimatedBytes += Math.Max(0, r.Release.FileSize - currentPartBytes);
            }

            if (totalEstimatedBytes > 0 && !FirmwareDownloadService.CheckDiskSpace(DestinationFolder, totalEstimatedBytes, out var availableBytes, out var driveName))
            {
                var requiredGb = (double)totalEstimatedBytes / (1024 * 1024 * 1024);
                var availableGb = (double)availableBytes / (1024 * 1024 * 1024);
                var errorMsg = string.Format(Loc.Get("L.Firmware.Error.InsufficientDiskSpace"), driveName, availableGb.ToString("F1"), requiredGb.ToString("F1"));
                AddActivityLog("⚠️", errorMsg, "Error");
                StatusText = errorMsg;
                ErrorText = errorMsg;
                return;
            }

            foreach (var (device, release, destination, partPath) in releasesToProcess)
            {
                // Active, queued, paused, or stale completed job already in memory
                var existing = Jobs.FirstOrDefault(j =>
                    string.Equals(j.DestinationPath, destination, StringComparison.OrdinalIgnoreCase) ||
                    (string.Equals(j.Device.Identifier, device.Identifier, StringComparison.OrdinalIgnoreCase) && string.Equals(j.Release.BuildId, release.BuildId, StringComparison.OrdinalIgnoreCase)));
                if (existing is not null)
                {
                    if (existing.State == FirmwareJobState.Done)
                    {
                        var fileOnDiskValid = File.Exists(destination) && release.FileSize > 0 && new FileInfo(destination).Length == release.FileSize;
                        if (fileOnDiskValid)
                        {
                            totalUpToDate++;
                            continue;
                        }
                        Jobs.Remove(existing);
                        existing = null;
                    }
                    else if (existing.State == FirmwareJobState.Queued)
                    {
                        var dups = Jobs.Where(j => j != existing && (string.Equals(j.DestinationPath, destination, StringComparison.OrdinalIgnoreCase) || (string.Equals(j.Device.Identifier, device.Identifier, StringComparison.OrdinalIgnoreCase) && string.Equals(j.Release.BuildId, release.BuildId, StringComparison.OrdinalIgnoreCase)))).ToList();
                        foreach (var d in dups) Jobs.Remove(d);
                        continue;
                    }
                    else if (existing.IsActive)
                    {
                        var dups = Jobs.Where(j => j != existing && (string.Equals(j.DestinationPath, destination, StringComparison.OrdinalIgnoreCase) || (string.Equals(j.Device.Identifier, device.Identifier, StringComparison.OrdinalIgnoreCase) && string.Equals(j.Release.BuildId, release.BuildId, StringComparison.OrdinalIgnoreCase)))).ToList();
                        foreach (var d in dups) Jobs.Remove(d);
                        continue;
                    }
                    else if (existing.CanResume)
                    {
                        ResumeJob(existing);
                        totalResumed++;
                        AddActivityLog("▶️", $"{device.Name} ({release.Version}) — возобновление загрузки", "Download");
                        var dups = Jobs.Where(j => j != existing && (string.Equals(j.DestinationPath, destination, StringComparison.OrdinalIgnoreCase) || (string.Equals(j.Device.Identifier, device.Identifier, StringComparison.OrdinalIgnoreCase) && string.Equals(j.Release.BuildId, release.BuildId, StringComparison.OrdinalIgnoreCase)))).ToList();
                        foreach (var d in dups) Jobs.Remove(d);
                        continue;
                    }
                    else
                    {
                        var dups = Jobs.Where(j => j != existing && (string.Equals(j.DestinationPath, destination, StringComparison.OrdinalIgnoreCase) || (string.Equals(j.Device.Identifier, device.Identifier, StringComparison.OrdinalIgnoreCase) && string.Equals(j.Release.BuildId, release.BuildId, StringComparison.OrdinalIgnoreCase)))).ToList();
                        foreach (var d in dups) Jobs.Remove(d);
                        continue;
                    }
                }

                // Needs to be downloaded / resumed
                var job = new FirmwareDownloadJob(device, release, destination, PauseJob, ResumeJob, StopJob, isSingleDownload: false);
                Jobs.Add(job);
                totalEnqueued++;

                if (IsSequentialDownload && Jobs.Any(j => j != job && j.IsActive))
                {
                    job.State = FirmwareJobState.Queued;
                    job.StatusText = Loc.Get("L.Firmware.Job.Queued");
                }
                else
                {
                    _ = RunJobAsync(job);
                }

                if (File.Exists(partPath))
                {
                    AddActivityLog("⏳", $"{device.Name} ({release.Version}) — обнаружен незавершённый файл, докачивание", "Download");
                }
                else
                {
                    AddActivityLog("⬇️", $"{device.Name} ({release.Version}) — добавлена в очередь загрузки", "Download");
                }
            }

            RefreshAutoUpdateTimestamps();
            LastTssCheckText = string.Format(Loc.Get("L.Firmware.LastChecked"), DateTime.Now.ToString("dd.MM.yyyy HH:mm:ss"));

            if (totalEnqueued > 0 || totalResumed > 0)
            {
                StatusText = string.Format(Loc.Get("L.Firmware.BatchAdded"), totalEnqueued + totalResumed);
            }
            else if (totalUpToDate > 0)
            {
                StatusText = Loc.Get("L.Firmware.Status.AllDownloadedAndCurrent");
            }
            else
            {
                StatusText = Loc.Get("L.Firmware.CheckCompleted");
            }
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
        }
        finally
        {
            IsChecking = false;
            OnPropertyChanged(nameof(ServiceStatusBadgeText));
            OnPropertyChanged(nameof(IsServiceActive));
            NotifyWorkflowStateChanged();
        }
    }

    [RelayCommand]
    private async Task DownloadAllMonitoredSignedAsync() => await StartFirmwareWorkflowAsync();

    [RelayCommand]
    private void PauseWorkflowService()
    {
        IsServicePaused = true;
        PauseAll();
        StatusText = Loc.Get("L.Firmware.ServicePaused");
        AddActivityLog("⏸️", Loc.Get("L.Firmware.Log.ServicePaused"));
        OnPropertyChanged(nameof(ServiceStatusBadgeText));
        OnPropertyChanged(nameof(IsServiceActive));
    }

    [RelayCommand]
    private void ResumeWorkflowService()
    {
        IsServicePaused = false;
        if (IsSequentialDownload)
        {
            ProcessNextQueuedJob();
        }
        else
        {
            ResumeAll();
        }
        StatusText = Loc.Get("L.Firmware.ServiceResumed");
        AddActivityLog("▶️", Loc.Get("L.Firmware.Log.ServiceResumed"));
        OnPropertyChanged(nameof(ServiceStatusBadgeText));
        OnPropertyChanged(nameof(IsServiceActive));
    }

    [RelayCommand]
    private async Task CancelWorkflowServiceAsync()
    {
        var confirmed = ModernDialog.Confirm(
            Loc.Get("L.Firmware.CancelWorkflowConfirmText"),
            Loc.Get("L.Firmware.CancelWorkflowConfirmTitle"),
            ModernDialogType.Warning,
            isDestructive: true);

        if (!confirmed) return;

        IsServicePaused = false;
        IsWorkflowActive = false;
        IsChecking = false;

        PauseAll();

        var activeJobs = Jobs.Where(j => j.State is FirmwareJobState.Running or FirmwareJobState.Reconnecting or FirmwareJobState.Queued).ToList();
        foreach (var job in activeJobs)
        {
            await StopJobCoreAsync(job);
        }

        StatusText = Loc.Get("L.Firmware.ServiceStopped");
        AddActivityLog("⏹️", Loc.Get("L.Firmware.Log.ServiceStopped"));
        OnPropertyChanged(nameof(ServiceStatusBadgeText));
        OnPropertyChanged(nameof(IsServiceActive));
    }

    public void ProcessNextQueuedJob()
    {
        if (!IsSequentialDownload || IsServicePaused) return;
        if (IsBlockedBySchedule())
        {
            var scheduledText = string.Format(Loc.Get("L.Firmware.Job.Scheduled"), ScheduleStartHour, ScheduleEndHour);
            foreach (var q in Jobs.Where(j => j.State == FirmwareJobState.Queued).ToList())
            {
                q.State = FirmwareJobState.WaitingSchedule;
                q.StatusText = scheduledText;
                q.BytesPerSecond = 0;
            }
            RecomputeAggregate();
            return;
        }
        var hasActiveNetwork = Jobs.Any(j => j.IsNetworkDownloading);
        if (hasActiveNetwork) return;

        var next = Jobs.FirstOrDefault(j => j.State == FirmwareJobState.Queued);
        if (next is not null)
        {
            _ = RunJobAsync(next);
        }
    }

    public void StartAllQueuedJobs()
    {
        if (IsBlockedBySchedule())
        {
            var scheduledText = string.Format(Loc.Get("L.Firmware.Job.Scheduled"), ScheduleStartHour, ScheduleEndHour);
            foreach (var q in Jobs.Where(j => j.State == FirmwareJobState.Queued).ToList())
            {
                q.State = FirmwareJobState.WaitingSchedule;
                q.StatusText = scheduledText;
                q.BytesPerSecond = 0;
            }
            RecomputeAggregate();
            return;
        }
        var queued = Jobs.Where(j => j.State == FirmwareJobState.Queued).ToList();
        foreach (var job in queued)
        {
            _ = RunJobAsync(job);
        }
    }

    private void EnqueueBatchReleases(FirmwareDevice device, IEnumerable<FirmwareRelease> releases, bool isSingle)
    {
        PersistDownloadSettings();
        var addedCount = 0;
        var alreadyDoneCount = 0;

        foreach (var release in releases)
        {
            var destination = Path.Combine(DestinationFolder,
                FirmwareDownloadService.BuildFileName(device.Name, release.Version));

            // Check if fully downloaded on disk
            if (File.Exists(destination) && release.FileSize > 0)
            {
                var info = new FileInfo(destination);
                if (info.Length == release.FileSize)
                {
                    alreadyDoneCount++;
                    continue;
                }
            }

            // Check if already in queue
            var existing = Jobs.FirstOrDefault(j =>
                string.Equals(j.DestinationPath, destination, StringComparison.OrdinalIgnoreCase) ||
                (string.Equals(j.Device.Identifier, device.Identifier, StringComparison.OrdinalIgnoreCase) && string.Equals(j.Release.BuildId, release.BuildId, StringComparison.OrdinalIgnoreCase)));
            if (existing is not null)
            {
                if (existing.State == FirmwareJobState.Done)
                {
                    if (File.Exists(destination) && release.FileSize > 0 && new FileInfo(destination).Length == release.FileSize)
                    {
                        alreadyDoneCount++;
                        continue;
                    }
                    // File was deleted or altered on disk: remove stale completed job so fresh download begins
                    Jobs.Remove(existing);
                    existing = null;
                }
                else if (existing.State == FirmwareJobState.Queued)
                {
                    continue;
                }
                else if (existing.IsActive)
                {
                    continue;
                }
                else if (existing.CanResume)
                {
                    ResumeJob(existing);
                    addedCount++;
                    continue;
                }
                else
                {
                    continue;
                }
            }

            var job = new FirmwareDownloadJob(device, release, destination, PauseJob, ResumeJob, StopJob, isSingleDownload: isSingle, MoveJobUp, MoveJobDown);
            Jobs.Add(job);
            addedCount++;

            if (IsSequentialDownload && Jobs.Any(j => j != job && j.IsActive))
            {
                job.State = FirmwareJobState.Queued;
                job.StatusText = Loc.Get("L.Firmware.Job.Queued");
            }
            else
            {
                _ = RunJobAsync(job);
            }
        }

        if (addedCount > 0)
        {
            StatusText = string.Format(Loc.Get("L.Firmware.BatchAdded"), addedCount);
        }
        else if (alreadyDoneCount > 0)
        {
            StatusText = Loc.Get("L.Firmware.AllAlreadyDownloaded");
        }
    }

    [RelayCommand]
    private void StartDirectUrlDownload()
    {
        var url = DirectUrlInput?.Trim();
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            ErrorText = "Некорректная ссылка на IPSW файл.";
            return;
        }

        var fileName = Path.GetFileName(uri.LocalPath);
        if (string.IsNullOrWhiteSpace(fileName) || !fileName.EndsWith(".ipsw", StringComparison.OrdinalIgnoreCase))
        {
            fileName = "Apple Firmware.ipsw";
        }

        var device = new FirmwareDevice
        {
            Name = "Direct Download",
            Identifier = "direct-ipsw"
        };
        var release = new FirmwareRelease
        {
            Identifier = "direct",
            Version = fileName.Replace(".ipsw", "", StringComparison.OrdinalIgnoreCase),
            BuildId = "Direct URL",
            Url = url,
            Signed = true
        };

        PersistDownloadSettings();
        var destination = Path.Combine(DestinationFolder, fileName);

        var existing = Jobs.FirstOrDefault(j =>
            string.Equals(j.DestinationPath, destination, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            if (existing.CanResume) ResumeJob(existing);
            DirectUrlInput = "";
            return;
        }

        var job = new FirmwareDownloadJob(device, release, destination, PauseJob, ResumeJob, StopJob, isSingleDownload: true, MoveJobUp, MoveJobDown);
        Jobs.Add(job);
        DirectUrlInput = "";
        if (IsSequentialDownload && Jobs.Any(j => j != job && j.IsActive))
        {
            job.State = FirmwareJobState.Queued;
            job.StatusText = Loc.Get("L.Firmware.Job.Queued");
        }
        else
        {
            _ = RunJobAsync(job);
        }
    }

    [RelayCommand]
    private void PauseAll()
    {
        foreach (var job in Jobs.Where(j => j.CanPause).ToList()) PauseJob(job);
    }

    [RelayCommand]
    private async Task StopAllAsync()
    {
        foreach (var job in Jobs.ToList()) await StopJobCoreAsync(job);
    }

    [RelayCommand]
    private void ResumeAll()
    {
        if (IsSequentialDownload)
        {
            foreach (var job in Jobs.Where(j => j.CanResume).ToList())
            {
                job.State = FirmwareJobState.Queued;
                job.StatusText = Loc.Get("L.Firmware.Job.Queued");
            }
            ProcessNextQueuedJob();
        }
        else
        {
            foreach (var job in Jobs.Where(j => j.CanResume).ToList()) ResumeJob(job);
        }
    }

    [RelayCommand]
    private void ClearFinished()
    {
        foreach (var job in Jobs.Where(j => j.IsFinished).ToList()) Jobs.Remove(job);
        RecomputeAggregate();
    }

    private void MoveJobUp(FirmwareDownloadJob job)
    {
        var idx = Jobs.IndexOf(job);
        if (idx <= 0) return;
        Jobs.Move(idx, idx - 1);
        UpdateJobOrderFlags();
        SavePersistedJobs();
    }

    private void MoveJobDown(FirmwareDownloadJob job)
    {
        var idx = Jobs.IndexOf(job);
        if (idx < 0 || idx >= Jobs.Count - 1) return;
        Jobs.Move(idx, idx + 1);
        UpdateJobOrderFlags();
        SavePersistedJobs();
    }

    private void UpdateJobOrderFlags()
    {
        for (var i = 0; i < Jobs.Count; i++)
        {
            Jobs[i].CanMoveUp = i > 0;
            Jobs[i].CanMoveDown = i < Jobs.Count - 1;
        }
    }

    private void PauseJob(FirmwareDownloadJob job)
    {
        job.IsAssembling = false;
        job.State = FirmwareJobState.Paused;
        job.StatusText = Loc.Get("L.Firmware.Paused");
        job.BytesPerSecond = 0;
        job.Cts?.Cancel();
        RecomputeAggregate();
        ProcessNextQueuedJob();
    }

    private void ResumeJob(FirmwareDownloadJob job)
    {
        if (job.IsActive) return;
        job.ErrorText = null;
        if (IsBlockedBySchedule())
        {
            job.State = FirmwareJobState.WaitingSchedule;
            job.StatusText = string.Format(Loc.Get("L.Firmware.Job.Scheduled"), ScheduleStartHour, ScheduleEndHour);
            job.BytesPerSecond = 0;
            RecomputeAggregate();
            return;
        }
        if (IsSequentialDownload && Jobs.Any(j => j != job && j.IsNetworkDownloading))
        {
            job.State = FirmwareJobState.Queued;
            job.StatusText = Loc.Get("L.Firmware.Job.Queued");
            job.BytesPerSecond = 0;
            RecomputeAggregate();
            return;
        }
        _ = RunJobAsync(job);
    }

    private void StopJob(FirmwareDownloadJob job) => _ = StopJobCoreAsync(job);

    private async Task StopJobCoreAsync(FirmwareDownloadJob job)
    {
        job.IsAssembling = false;
        job.Cts?.Cancel();
        // Wait for the runner to release the part files before deleting them, otherwise
        // the delete races the still-open FileStreams and silently leaves garbage behind.
        for (var i = 0; i < 200 && job.IsActive; i++) await Task.Delay(25);
        _downloads.DeleteTemporaryFiles(job.DestinationPath);
        Jobs.Remove(job);
        if (_jobOperations.Remove(job, out var operation)) operation.Finish(OperationState.Cancelled, Loc.Get("L.Firmware.Stopped"));
        StatusText = Loc.Get("L.Firmware.Stopped");
        RecomputeAggregate();
        ProcessNextQueuedJob();
    }

    private async Task RunJobAsync(FirmwareDownloadJob job)
    {
        if (IsSequentialDownload && Jobs.Any(j => j != job && j.IsNetworkDownloading))
        {
            job.State = FirmwareJobState.Queued;
            job.StatusText = Loc.Get("L.Firmware.Job.Queued");
            job.BytesPerSecond = 0;
            RecomputeAggregate();
            return;
        }

        if (_runningJobs.TryGetValue(job, out var priorTask) && !priorTask.IsCompleted)
        {
            try { await Task.WhenAny(priorTask, Task.Delay(5000)); } catch { }
        }

        job.Cts?.Dispose();
        job.Cts = new CancellationTokenSource();

        if (IsScheduleEnabled && !IsCurrentTimeInSchedule())
        {
            job.State = FirmwareJobState.WaitingSchedule;
            job.StatusText = string.Format(Loc.Get("L.Firmware.Job.Scheduled"), ScheduleStartHour, ScheduleEndHour);
            job.BytesPerSecond = 0;
            RecomputeAggregate();
            return;
        }

        job.State = FirmwareJobState.Running;
        job.StatusText = Loc.Get("L.Firmware.Job.Running");
        job.ErrorText = null;
        RecomputeAggregate();

        var tcs = new TaskCompletionSource<bool>();
        _runningJobs[job] = tcs.Task;

        if (!_jobOperations.TryGetValue(job, out var operation))
        {
            operation = _operations.Start(new Operation(OperationKind.Firmware, Page.Firmware,
                Loc.Get("L.Firmware.Operation"), job.Title, cancel: () => PauseJob(job)));
            _jobOperations[job] = operation;
        }

        AddActivityLog("⬇️", string.Format(Loc.Get("L.Firmware.Log.DownloadStarted"), job.Title));

        var reporter = new Progress<FirmwareDownloadProgress>(p =>
        {
            if (job.State != FirmwareJobState.Running) return;
            job.Downloaded = p.Downloaded;
            job.Total = p.Total;
            job.BytesPerSecond = p.BytesPerSecond;
            job.Progress = p.Percent;
            if (p.Phase == "assembling")
            {
                if (!job.IsAssembling)
                {
                    job.IsAssembling = true;
                    // Pipelined sequential download: while this job is assembling on disk,
                    // immediately unblock the next queued job to download over network!
                    ProcessNextQueuedJob();
                }
                job.StatusText = p.PhasePercent.HasValue
                    ? string.Format(Loc.Get("L.Firmware.Job.AssemblingPct"), (int)p.PhasePercent.Value)
                    : Loc.Get("L.Firmware.Job.Assembling");
                operation.Detail = job.StatusText;
            }
            else if (p.Phase == "verifying")
            {
                job.IsAssembling = true;
                job.StatusText = p.PhasePercent.HasValue
                    ? string.Format(Loc.Get("L.Firmware.Job.VerifyingPct"), (int)p.PhasePercent.Value)
                    : Loc.Get("L.Firmware.Job.Verifying");
                operation.Detail = job.StatusText;
            }
            else
            {
                job.IsAssembling = false;
                job.StatusText = job.SizeText;
                operation.Detail = $"{job.SizeText} · {job.SpeedText}";
            }
            operation.Progress = p.Percent;
            RecomputeAggregate();
        });

        try
        {
            string savedPath;
            for (var attempt = 0; ; attempt++)
            {
                if (IsBlockedBySchedule())
                {
                    job.Cts.Cancel();
                    throw new OperationCanceledException(job.Cts.Token);
                }

                try
                {
                    savedPath = await _downloads.DownloadToFileAsync(job.Firmware, job.DestinationPath,
                        SegmentCount, reporter, job.Cts.Token, VerifyHash, _diskAssemblyGate);
                    break;
                }
                catch (Exception ex) when ((ex is HttpRequestException or IOException or EndOfStreamException or TimeoutException or System.Net.Sockets.SocketException)
                                           && !job.Cts.IsCancellationRequested)
                {
                    job.IsAssembling = false;
                    job.State = FirmwareJobState.Reconnecting;
                    job.BytesPerSecond = 0;
                    AddActivityLog("⚠️", string.Format(Loc.Get("L.Firmware.Log.NetworkIssue"), job.Title), "Error");

                    var isNetworkUp = System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable();
                    if (!isNetworkUp || attempt >= 5)
                    {
                        job.StatusText = Loc.Get("L.Firmware.WaitingForNetwork");
                        operation.Detail = Loc.Get("L.Firmware.WaitingForNetwork");
                        RecomputeAggregate();
                        for (var w = 0; w < 7 && !job.Cts.IsCancellationRequested; w++)
                        {
                            await Task.Delay(1500, job.Cts.Token);
                            if (System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable())
                            {
                                break;
                            }
                        }
                    }
                    else
                    {
                        var wait = Math.Min(30, 1 << Math.Min(attempt, 5));
                        job.StatusText = string.Format(Loc.Get("L.Firmware.Reconnecting"), wait);
                        operation.Detail = job.StatusText;
                        RecomputeAggregate();
                        await Task.Delay(TimeSpan.FromSeconds(wait), job.Cts.Token);
                    }

                    if (!job.Cts.IsCancellationRequested)
                    {
                        job.StatusText = Loc.Get("L.Firmware.ResumingDownload");
                        operation.Detail = job.StatusText;
                        job.State = FirmwareJobState.Running;
                        AddActivityLog("🌐", string.Format(Loc.Get("L.Firmware.Log.NetworkRestoredJob"), job.Title), "Download");
                        RecomputeAggregate();
                    }
                }
            }

            job.State = FirmwareJobState.Done;
            job.Progress = 100;
            job.BytesPerSecond = 0;
            job.StatusText = Loc.Get("L.Firmware.Done");
            operation.Finish(OperationState.Done, job.Title);
            _jobOperations.Remove(job);
            RecordCompletedDownload(job.Device, job.Firmware, savedPath);
            _stats.RecordFirmwareDownload(job.Device.Name, job.Firmware.Version, job.Firmware.FileSize);
            AddActivityLog("✅", string.Format(Loc.Get("L.Firmware.Log.DownloadFinished"), job.Title));
        }
        catch (Exception ex) when (job.Cts?.IsCancellationRequested == true ||
                                   ex is OperationCanceledException ||
                                   (ex is AggregateException agg && agg.Flatten().InnerExceptions.All(e => e is OperationCanceledException)))
        {
            job.BytesPerSecond = 0;
            if (IsBlockedBySchedule() || job.State == FirmwareJobState.WaitingSchedule)
            {
                job.State = FirmwareJobState.WaitingSchedule;
                job.StatusText = string.Format(Loc.Get("L.Firmware.Job.Scheduled"), ScheduleStartHour, ScheduleEndHour);
                if (_jobOperations.Remove(job, out var op))
                {
                    op.Finish(OperationState.Cancelled, job.StatusText);
                }
            }
            else
            {
                job.State = FirmwareJobState.Paused;
                job.StatusText = Loc.Get("L.Firmware.Paused");
                AddActivityLog("⏸️", string.Format(Loc.Get("L.Firmware.Log.DownloadPaused"), job.Title));
                if (_jobOperations.Remove(job, out var op))
                {
                    op.Finish(OperationState.Cancelled, job.StatusText);
                }
            }
        }
        catch (Exception ex)
        {
            job.State = FirmwareJobState.Failed;
            job.BytesPerSecond = 0;
            job.ErrorText = ex.Message;
            job.StatusText = Loc.Get("L.Firmware.Failed");
            AddActivityLog("❌", $"{job.Title}: {ex.Message}", "Error");
            if (_jobOperations.Remove(job, out var op))
            {
                op.Finish(OperationState.Failed, ex.Message);
            }
        }
        finally
        {
            job.IsAssembling = false;
            tcs.TrySetResult(true);
            RecomputeAggregate();
            if (!IsBlockedBySchedule())
            {
                ProcessNextQueuedJob();
            }
        }
    }

    /// <summary>
    /// Resumes a download whose device or release is no longer selected, using only the
    /// manifest left on disk. This is what the startup prompt drives.
    /// </summary>
    private async Task RunPendingAsync(FirmwarePendingDownload pending)
    {
        var device = new FirmwareDevice { Name = pending.FileName, Identifier = "" };
        var firmware = new FirmwareRelease { Url = pending.Url, Sha1 = pending.Sha1, FileSize = pending.Total };
        var job = new FirmwareDownloadJob(device, firmware, pending.DestinationPath, PauseJob, ResumeJob, StopJob, isSingleDownload: false, MoveJobUp, MoveJobDown)
        {
            Title = pending.FileName,
            Subtitle = Loc.Get("L.Firmware.Job.Recovered"),
            Total = pending.Total,
            Downloaded = pending.Downloaded,
            Progress = pending.Percent,
            State = FirmwareJobState.Paused,
            StatusText = Loc.Get("L.Firmware.Paused"),
        };
        Jobs.Add(job);

        if (IsBlockedBySchedule())
        {
            job.State = FirmwareJobState.WaitingSchedule;
            job.StatusText = string.Format(Loc.Get("L.Firmware.Job.Scheduled"), ScheduleStartHour, ScheduleEndHour);
            RecomputeAggregate();
            return;
        }

        if (IsSequentialDownload && Jobs.Any(j => j != job && j.IsNetworkDownloading))
        {
            job.State = FirmwareJobState.Queued;
            job.StatusText = Loc.Get("L.Firmware.Job.Queued");
            RecomputeAggregate();
            return;
        }

        job.State = FirmwareJobState.Running;
        job.Cts = new CancellationTokenSource();
        var operation = _operations.Start(new Operation(OperationKind.Firmware, Page.Firmware,
            Loc.Get("L.Firmware.Operation"), job.Title, cancel: () => PauseJob(job)));
        _jobOperations[job] = operation;

        var reporter = new Progress<FirmwareDownloadProgress>(p =>
        {
            job.Downloaded = p.Downloaded;
            job.Total = p.Total;
            job.BytesPerSecond = p.BytesPerSecond;
            job.Progress = p.Percent;
            if (p.Phase == "assembling")
            {
                job.StatusText = p.PhasePercent.HasValue
                    ? string.Format(Loc.Get("L.Firmware.Job.AssemblingPct"), (int)p.PhasePercent.Value)
                    : Loc.Get("L.Firmware.Job.Assembling");
                operation.Detail = job.StatusText;
            }
            else if (p.Phase == "verifying")
            {
                job.StatusText = p.PhasePercent.HasValue
                    ? string.Format(Loc.Get("L.Firmware.Job.VerifyingPct"), (int)p.PhasePercent.Value)
                    : Loc.Get("L.Firmware.Job.Verifying");
                operation.Detail = job.StatusText;
            }
            else
            {
                job.StatusText = job.SizeText;
                operation.Detail = $"{job.SizeText} · {job.SpeedText}";
            }
            operation.Progress = p.Percent;
            RecomputeAggregate();
        });

        try
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await _downloads.ResumeAsync(pending, SegmentCount, reporter, job.Cts.Token, VerifyHash, _diskAssemblyGate);
                    break;
                }
                catch (Exception ex) when ((ex is HttpRequestException or IOException or EndOfStreamException or TimeoutException or System.Net.Sockets.SocketException)
                                           && !job.Cts.IsCancellationRequested)
                {
                    job.IsAssembling = false;
                    job.State = FirmwareJobState.Reconnecting;
                    job.BytesPerSecond = 0;

                    var isNetworkUp = System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable();
                    if (!isNetworkUp || attempt >= 5)
                    {
                        job.StatusText = Loc.Get("L.Firmware.WaitingForNetwork");
                        operation.Detail = Loc.Get("L.Firmware.WaitingForNetwork");
                        RecomputeAggregate();
                        for (var w = 0; w < 7 && !job.Cts.IsCancellationRequested; w++)
                        {
                            await Task.Delay(1500, job.Cts.Token);
                            if (System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable())
                            {
                                break;
                            }
                        }
                    }
                    else
                    {
                        var wait = Math.Min(30, 1 << Math.Min(attempt, 5));
                        job.StatusText = string.Format(Loc.Get("L.Firmware.Reconnecting"), wait);
                        operation.Detail = job.StatusText;
                        RecomputeAggregate();
                        await Task.Delay(TimeSpan.FromSeconds(wait), job.Cts.Token);
                    }

                    if (!job.Cts.IsCancellationRequested)
                    {
                        job.StatusText = Loc.Get("L.Firmware.ResumingDownload");
                        operation.Detail = job.StatusText;
                        job.State = FirmwareJobState.Running;
                        RecomputeAggregate();
                    }
                }
            }

            job.State = FirmwareJobState.Done;
            job.Progress = 100;
            job.StatusText = Loc.Get("L.Firmware.Done");
            operation.Finish(OperationState.Done, job.Title);
            TouchLastDownload(job.Device.Identifier);
        }
        catch (Exception ex) when (job.Cts?.IsCancellationRequested == true ||
                                   ex is OperationCanceledException ||
                                   (ex is AggregateException agg && agg.Flatten().InnerExceptions.All(e => e is OperationCanceledException)))
        {
            job.State = FirmwareJobState.Paused;
            job.StatusText = Loc.Get("L.Firmware.Paused");
            operation.Finish(OperationState.Cancelled, job.StatusText);
        }
        catch (Exception ex)
        {
            job.State = FirmwareJobState.Failed;
            job.ErrorText = ex.Message;
            job.StatusText = Loc.Get("L.Firmware.Failed");
            operation.Finish(OperationState.Failed, ex.Message);
        }
        finally
        {
            job.BytesPerSecond = 0;
            _jobOperations.Remove(job);
            RecomputeAggregate();
            ProcessNextQueuedJob();
        }
    }

    public void LoadPersistedJobs()
    {
        try
        {
            var loaded = new List<PersistedFirmwareJob>();
            if (File.Exists(_jobsPath))
            {
                var json = File.ReadAllText(_jobsPath);
                var list = System.Text.Json.JsonSerializer.Deserialize<List<PersistedFirmwareJob>>(json);
                if (list is not null) loaded.AddRange(list);
            }

            var pendingOnDisk = _downloads.FindPendingDownloads(DestinationFolder);
            foreach (var p in pendingOnDisk)
            {
                if (loaded.All(l => !string.Equals(l.DestinationPath, p.DestinationPath, StringComparison.OrdinalIgnoreCase)))
                {
                    loaded.Add(new PersistedFirmwareJob
                    {
                        DeviceName = p.FileName,
                        DeviceIdentifier = "",
                        FirmwareVersion = p.FileName,
                        BuildId = "",
                        Url = p.Url,
                        Sha1 = p.Sha1 ?? "",
                        DestinationPath = p.DestinationPath,
                        IsSingleDownload = true,
                        Downloaded = p.Downloaded,
                        Total = p.Total,
                        State = (int)FirmwareJobState.Paused
                    });
                }
            }

            foreach (var item in loaded)
            {
                if (Jobs.Any(j => string.Equals(j.DestinationPath, item.DestinationPath, StringComparison.OrdinalIgnoreCase)))
                    continue;

                var device = new FirmwareDevice
                {
                    Name = !string.IsNullOrWhiteSpace(item.DeviceName) ? item.DeviceName : "Apple Device",
                    Identifier = item.DeviceIdentifier
                };
                var release = new FirmwareRelease
                {
                    Identifier = item.DeviceIdentifier,
                    Version = item.FirmwareVersion,
                    BuildId = item.BuildId,
                    Url = item.Url,
                    Sha1 = item.Sha1,
                    FileSize = item.Total,
                    Signed = true
                };

                var isDone = File.Exists(item.DestinationPath) && item.Total > 0 && new FileInfo(item.DestinationPath).Length == item.Total;
                var job = new FirmwareDownloadJob(device, release, item.DestinationPath, PauseJob, ResumeJob, StopJob, item.IsSingleDownload, MoveJobUp, MoveJobDown)
                {
                    Downloaded = item.Downloaded,
                    Total = item.Total,
                    Progress = item.Total > 0 ? Math.Clamp(item.Downloaded * 100d / item.Total, 0, 100) : 0,
                    State = isDone ? FirmwareJobState.Done : FirmwareJobState.Paused,
                    StatusText = isDone ? Loc.Get("L.Firmware.Done") : Loc.Get("L.Firmware.Paused")
                };

                Jobs.Add(job);
            }
            RecomputeAggregate();
            if (IsAutoResumePendingEnabled)
            {
                var resumable = Jobs.Where(j => j.CanResume && (j.State == FirmwareJobState.Paused || j.State == FirmwareJobState.Queued)).ToList();
                foreach (var job in resumable)
                {
                    ResumeJob(job);
                    AddActivityLog("▶️", string.Format(Loc.Get("L.Firmware.Log.PendingResumed"), job.Title), "Download");
                }
            }
        }
        catch { }
    }

    public void SavePersistedJobs()
    {
        try
        {
            var list = Jobs.Select(j => new PersistedFirmwareJob
            {
                DeviceName = j.Device.Name,
                DeviceIdentifier = j.Device.Identifier,
                FirmwareVersion = j.Firmware.Version,
                BuildId = j.Firmware.BuildId,
                Url = j.Firmware.Url,
                Sha1 = j.Firmware.Sha1 ?? "",
                DestinationPath = j.DestinationPath,
                IsSingleDownload = j.IsSingleDownload,
                Downloaded = j.Downloaded,
                Total = j.ExpectedTotal,
                State = (int)j.State
            }).ToList();

            var json = System.Text.Json.JsonSerializer.Serialize(list, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            Directory.CreateDirectory(Path.GetDirectoryName(_jobsPath)!);
            File.WriteAllText(_jobsPath, json);
        }
        catch { }
    }

    /// <summary>Offers to continue interrupted downloads, once per app run.</summary>
    public void OfferPendingResume()
    {
        if (_startupResumeAsked) return;
        _startupResumeAsked = true;
        LoadPersistedJobs();
    }

    private void OnJobsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
            foreach (FirmwareDownloadJob job in e.OldItems) job.PropertyChanged -= OnJobPropertyChanged;
        if (e.NewItems is not null)
            foreach (FirmwareDownloadJob job in e.NewItems) job.PropertyChanged += OnJobPropertyChanged;
        OnPropertyChanged(nameof(HasJobs));
        UpdateJobOrderFlags();
        RecomputeAggregate();
        SavePersistedJobs();
    }

    private void OnJobPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(FirmwareDownloadJob.State))
        {
            RecomputeAggregate();
            SavePersistedJobs();
        }
    }

    /// <summary>
    /// Overall progress is byte-weighted rather than a mean of percentages, so a small
    /// firmware finishing early cannot make a multi-GB queue look almost done.
    /// </summary>
    private void RecomputeAggregate()
    {
        long downloaded = 0, total = 0;
        double speed = 0;
        var active = 0;
        var finished = 0;
        foreach (var job in Jobs)
        {
            var jobTotal = job.ExpectedTotal;
            total += jobTotal;
            downloaded += job.IsFinished && jobTotal > 0 ? jobTotal : Math.Min(job.Downloaded, jobTotal);
            if (job.IsActive) { speed += job.BytesPerSecond; active++; }
            if (job.IsFinished) finished++;
        }
        OverallProgress = total > 0 ? Math.Clamp(downloaded * 100d / total, 0, 100) : 0;
        OverallSizeText = total > 0
            ? $"{downloaded / 1024d / 1024d / 1024d:F2} / {total / 1024d / 1024d / 1024d:F2} GB"
            : "—";
        OverallSpeedText = speed > 0 ? $"{speed / 1024d / 1024d:F1} MB/s" : "";
        ActiveCount = active;
        FinishedCount = finished;
        if (active == 0 && !Jobs.Any(j => j.State == FirmwareJobState.Queued))
        {
            IsWorkflowActive = false;
            IsServicePaused = false;
        }
        OnPropertyChanged(nameof(ActiveJob));
        OnPropertyChanged(nameof(ServiceStatusBadgeText));
        OnPropertyChanged(nameof(IsServiceActive));
        OnPropertyChanged(nameof(HasJobs));
        OnPropertyChanged(nameof(HasActiveJobs));
        OnPropertyChanged(nameof(HasResumableJobs));
        OnPropertyChanged(nameof(HasFinishedJobs));
        NotifyWorkflowStateChanged();
        ResumeAllCommand.NotifyCanExecuteChanged();
        UpdateDeviceDownloads();

        if (_previousActiveCount > 0 && active == 0 && finished > 0 && IsAutoCheckEnabled && !IsChecking)
        {
            _ = CheckAllDevicesAsync();
        }
        _previousActiveCount = active;
    }

    private void UpdateDeviceDownloads()
    {
        foreach (var dev in MyDevices)
        {
            var activeJobs = Jobs.Where(j => j.Device?.Identifier == dev.Identifier && j.IsActive).ToList();
            if (activeJobs.Count > 0)
            {
                dev.HasActiveDownload = true;
                long devDownloaded = activeJobs.Sum(j => j.Downloaded);
                long devTotal = activeJobs.Sum(j => j.ExpectedTotal);
                dev.DownloadProgress = devTotal > 0 ? Math.Clamp(devDownloaded * 100d / devTotal, 0, 100) : 0;
                double speed = activeJobs.Sum(j => j.BytesPerSecond);
                dev.DownloadSpeedText = speed > 0 ? $"{speed / 1024d / 1024d:F1} MB/s" : "";
                dev.DownloadStatusText = $"{dev.DownloadProgress:F0}%";
            }
            else
            {
                dev.HasActiveDownload = false;
                dev.DownloadProgress = 0;
                dev.DownloadSpeedText = "";
                dev.DownloadStatusText = "";
            }
        }
    }

    // ---------------------------------------------------------------- devices

    public void AddDevices(IEnumerable<FirmwareDevice> devices)
    {
        foreach (var device in devices.Where(candidate => MyDevices.All(d => d.Identifier != candidate.Identifier)))
        {
            _settings.Current.FirmwareSubscriptions.Add(new FirmwareSubscription { Identifier = device.Identifier, DeviceName = device.Name });
            MyDevices.Add(device);
            AddActivityLog("➕", string.Format(Loc.Get("L.Firmware.Log.DeviceAdded"), device.Name));
        }
        _settings.Save();
        SelectedDevice ??= MyDevices.FirstOrDefault();
    }

    private bool CanAddDevice() => SelectedCatalogDevice is not null &&
        MyDevices.All(d => d.Identifier != SelectedCatalogDevice.Identifier);

    [RelayCommand(CanExecute = nameof(CanAddDevice))]
    private void AddDevice()
    {
        if (SelectedCatalogDevice is null) return;
        var device = SelectedCatalogDevice;
        _settings.Current.FirmwareSubscriptions.Add(new FirmwareSubscription
        {
            Identifier = device.Identifier,
            DeviceName = device.Name,
        });
        _settings.Save();
        MyDevices.Add(device);
        SelectedDevice = device;
        AddActivityLog("➕", string.Format(Loc.Get("L.Firmware.Log.DeviceAdded"), device.Name));
        AddDeviceCommand.NotifyCanExecuteChanged();
    }

    private bool CanRemoveDevice() => SelectedDevice is not null || MyDevices.Count > 0;

    [RelayCommand]
    public void RemoveDevice(FirmwareDevice? device = null)
    {
        device ??= SelectedDevice;
        if (device is null) return;
        var existing = _settings.Current.FirmwareSubscriptions.FirstOrDefault(s => s.Identifier == device.Identifier);
        if (existing is not null) _settings.Current.FirmwareSubscriptions.Remove(existing);
        _settings.Save();
        MyDevices.Remove(device);
        AddActivityLog("🗑️", string.Format(Loc.Get("L.Firmware.Log.DeviceRemoved"), device.Name));
        if (SelectedDevice?.Identifier == device.Identifier)
            SelectedDevice = MyDevices.FirstOrDefault();
        AddDeviceCommand.NotifyCanExecuteChanged();
    }

    private async Task LoadDevicesAsync()
    {
        _loadCts?.Cancel();
        _loadCts = new CancellationTokenSource();
        IsLoading = true;
        ErrorText = null;
        try
        {
            _allDevices = (await _catalog.GetDevicesAsync(_loadCts.Token)).ToList();
            OnPropertyChanged(nameof(AllDevices));
            RestoreMyDevices();
            ApplyDeviceFilter();
            SelectedSingleDevice ??= _allDevices.FirstOrDefault(d => d.Identifier.StartsWith("iPhone16", StringComparison.OrdinalIgnoreCase))
                ?? _allDevices.FirstOrDefault(d => d.Identifier.StartsWith("iPhone15", StringComparison.OrdinalIgnoreCase))
                ?? _allDevices.FirstOrDefault();
            StatusText = string.Format(Loc.Get("L.Firmware.DevicesLoaded"), _allDevices.Count);
        }
        catch (Exception ex) { ErrorText = ex.Message; }
        finally { IsLoading = false; }
    }

    private async Task LoadSingleFirmwaresAsync(FirmwareDevice? device)
    {
        if (device is null)
        {
            SingleFirmwares.Clear();
            return;
        }

        // Fast path: if cached in memory or disk, display immediately
        var cached = _catalog.GetCachedDevice(device.Identifier);
        if (cached is not null && cached.Firmwares.Count > 0)
        {
            SingleFirmwares.Clear();
            var q = SignedOnly ? cached.Firmwares.Where(f => f.Signed) : cached.Firmwares;
            foreach (var fw in q.OrderByDescending(f => f.ReleaseDate ?? f.UploadDate))
                SingleFirmwares.Add(new FirmwareReleaseItem(fw));
        }

        try
        {
            var details = await _catalog.GetDeviceAsync(device.Identifier);
            SingleFirmwares.Clear();
            var query = details.Firmwares.AsEnumerable();
            if (SignedOnly) query = query.Where(f => f.Signed);
            foreach (var fw in query.OrderByDescending(f => f.ReleaseDate ?? f.UploadDate))
            {
                SingleFirmwares.Add(new FirmwareReleaseItem(fw));
            }
        }
        catch (Exception ex)
        {
            if (SingleFirmwares.Count == 0) ErrorText = ex.Message;
        }
    }

    private async Task LoadFirmwaresAsync(FirmwareDevice? device)
    {
        if (device is null)
        {
            Firmwares.Clear();
            _deviceFirmwares.Clear();
            SelectedFirmware = null;
            return;
        }

        // Fast path: instantly populate from memory/disk cache without waiting
        var cached = _catalog.GetCachedDevice(device.Identifier);
        if (cached is not null && cached.Firmwares.Count > 0)
        {
            _deviceFirmwares = cached.Firmwares.OrderByDescending(f => f.ReleaseDate ?? f.UploadDate).ToList();
            ApplyFirmwareFilter();
        }

        _firmwaresCts?.Cancel();
        _firmwaresCts = new CancellationTokenSource();
        var ct = _firmwaresCts.Token;

        if (_deviceFirmwares.Count == 0) IsLoading = true;
        try
        {
            var details = await _catalog.GetDeviceAsync(device.Identifier, ct);
            _deviceFirmwares = details.Firmwares.OrderByDescending(f => f.ReleaseDate ?? f.UploadDate).ToList();
            ApplyFirmwareFilter();
            TouchLastCheck(device.Identifier);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (_deviceFirmwares.Count == 0) ErrorText = ex.Message;
        }
        finally { IsLoading = false; }
    }

    private void RestoreMyDevices()
    {
        var selectedId = SelectedDevice?.Identifier;
        MyDevices.Clear();
        foreach (var subscription in _settings.Current.FirmwareSubscriptions)
        {
            var device = _allDevices.FirstOrDefault(d => d.Identifier == subscription.Identifier) ?? new FirmwareDevice
            {
                Identifier = subscription.Identifier,
                Name = string.IsNullOrWhiteSpace(subscription.DeviceName) ? subscription.Identifier : subscription.DeviceName,
            };
            subscription.DeviceName = device.Name;
            MyDevices.Add(device);
        }
        _settings.Save();
        SelectedDevice = MyDevices.FirstOrDefault(d => d.Identifier == selectedId) ?? MyDevices.FirstOrDefault();
    }

    private void ApplyDeviceFilter()
    {
        var query = SearchText.Trim();
        var filtered = string.IsNullOrEmpty(query) ? Enumerable.Empty<FirmwareDevice>() : _allDevices.Where(d =>
            d.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
            d.Identifier.Contains(query, StringComparison.OrdinalIgnoreCase));
        CatalogDevices.Clear();
        foreach (var device in filtered.Take(80)) CatalogDevices.Add(device);
        SelectedCatalogDevice = CatalogDevices.FirstOrDefault();
        AddDeviceCommand.NotifyCanExecuteChanged();
    }

    private void ApplyFirmwareFilter()
    {
        Firmwares.Clear();
        foreach (var firmware in _deviceFirmwares.Where(f => !SignedOnly || f.Signed))
        {
            Firmwares.Add(new FirmwareReleaseItem(firmware, UpdateBatchSelectionSummary));
        }
        SelectedFirmware = Firmwares.FirstOrDefault();
        UpdateBatchSelectionSummary();
        EnqueueDownloadCommand.NotifyCanExecuteChanged();
    }

    private void PersistDownloadSettings()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(DestinationFolder))
            {
                Directory.CreateDirectory(DestinationFolder);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Failed to create firmware folder '{DestinationFolder}': {ex.Message}");
        }

        _settings.Current.FirmwareFolder = DestinationFolder;
        _settings.Current.FirmwareDownloadThreads = SegmentCount;
        var totalMinutes = AutoCheckIntervalIsMinutes
            ? AutoCheckIntervalValue
            : AutoCheckIntervalValue * 60;
        _settings.Current.FirmwareCheckIntervalMinutes = Math.Clamp(totalMinutes, 1, 168 * 60);
        _settings.Current.FirmwareCheckIntervalIsMinutes = AutoCheckIntervalIsMinutes;
        _settings.Current.FirmwareVerifyHash = VerifyHash;
        _settings.Current.FirmwareDownloadSequential = IsSequentialDownload;
        _settings.Current.FirmwareScheduleEnabled = IsScheduleEnabled;
        _settings.Current.FirmwareScheduleStartHour = ScheduleStartHour;
        _settings.Current.FirmwareScheduleEndHour = ScheduleEndHour;
        _settings.Current.FirmwareAutoStartOnLaunch = IsAutoStartOnLaunchEnabled;
        _settings.Save();
    }

    private void RecordCompletedDownload(FirmwareDevice device, FirmwareRelease firmware, string path)
    {
        var subscription = _settings.Current.FirmwareSubscriptions.FirstOrDefault(s => s.Identifier == device.Identifier);
        if (subscription is null) { TouchLastDownload(device.Identifier); return; }
        var oldPath = subscription.LastFilePath;
        subscription.LastBuildId = firmware.BuildId;
        subscription.LastFilePath = path;
        subscription.LastDownloadUtc = DateTimeOffset.UtcNow;
        _settings.Save();
        SavePersistedJobs();
        RefreshAutoUpdateTimestamps();
        if (!string.IsNullOrWhiteSpace(oldPath) && !string.Equals(oldPath, path, StringComparison.OrdinalIgnoreCase) && File.Exists(oldPath))
        {
            try { File.Delete(oldPath); } catch { }
        }
    }

    private void TouchLastCheck(string identifier)
    {
        var subscription = _settings.Current.FirmwareSubscriptions.FirstOrDefault(s => s.Identifier == identifier);
        if (subscription is null) return;
        subscription.LastCheckUtc = DateTimeOffset.UtcNow;
        _settings.Save();
        RefreshAutoUpdateTimestamps();
    }

    private void TouchLastDownload(string? identifier = null)
    {
        var targetId = identifier ?? SelectedDevice?.Identifier;
        var subscription = targetId is null
            ? null
            : _settings.Current.FirmwareSubscriptions.FirstOrDefault(s => s.Identifier == targetId);
        if (subscription is null) return;
        subscription.LastDownloadUtc = DateTimeOffset.UtcNow;
        _settings.Save();
        RefreshAutoUpdateTimestamps();
    }

    /// <summary>
    /// Surfaces when the auto-updater last looked and last actually pulled a build, so an
    /// idle schedule is distinguishable from a broken one.
    /// </summary>
    public void RefreshAutoUpdateTimestamps()
    {
        var subscriptions = _settings.Current.FirmwareSubscriptions;
        var scoped = SelectedDevice is null
            ? subscriptions
            : subscriptions.Where(s => s.Identifier == SelectedDevice.Identifier).ToList();
        var source = scoped.Count > 0 ? scoped : subscriptions;
        LastCheckText = Format(source.Select(s => s.LastCheckUtc).Where(d => d.HasValue).Max());
        LastDownloadText = Format(source.Select(s => s.LastDownloadUtc).Where(d => d.HasValue).Max());

        if (string.IsNullOrEmpty(LastTssCheckText))
        {
            var maxCheck = source.Select(s => s.LastCheckUtc).Where(d => d.HasValue).Max();
            if (maxCheck.HasValue)
            {
                LastTssCheckText = string.Format(Loc.Get("L.Firmware.LastChecked"), maxCheck.Value.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss"));
            }
        }

        foreach (var dev in MyDevices)
        {
            var sub = subscriptions.FirstOrDefault(s => s.Identifier == dev.Identifier);
            dev.LastCheckText = Format(sub?.LastCheckUtc);
            if (sub?.LastDownloadUtc is not null)
            {
                dev.HasDownloadedFirmware = true;
                dev.LastDownloadText = string.Format(Loc.Get("L.Firmware.DeviceLastDownloaded"), sub.LastDownloadUtc.Value.ToLocalTime().ToString("dd.MM.yyyy HH:mm"));
            }
            else
            {
                var localFile = FindLatestLocalFirmwareFile(dev, sub);
                if (localFile is not null)
                {
                    dev.HasDownloadedFirmware = true;
                    var fileTime = File.GetLastWriteTime(localFile);
                    dev.LastDownloadText = string.Format(Loc.Get("L.Firmware.DeviceLastDownloaded"), fileTime.ToString("dd.MM.yyyy HH:mm"));
                }
                else
                {
                    dev.HasDownloadedFirmware = false;
                    dev.LastDownloadText = Loc.Get("L.Firmware.DeviceNeverDownloaded");
                }
            }
        }

        static string Format(DateTimeOffset? value) =>
            value is null ? "—" : value.Value.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
    }

    private string? FindLatestLocalFirmwareFile(FirmwareDevice dev, IPAStudio.Core.Models.FirmwareSubscription? sub)
    {
        try
        {
            if (sub is not null && !string.IsNullOrWhiteSpace(sub.LastFilePath) && File.Exists(sub.LastFilePath))
            {
                return sub.LastFilePath;
            }

            if (!string.IsNullOrWhiteSpace(DestinationFolder) && Directory.Exists(DestinationFolder))
            {
                var file = Directory.EnumerateFiles(DestinationFolder, "*.ipsw", SearchOption.TopDirectoryOnly)
                    .Where(p =>
                    {
                        var name = Path.GetFileName(p);
                        return (!string.IsNullOrEmpty(dev.Name) && name.Contains(dev.Name, StringComparison.OrdinalIgnoreCase)) ||
                               (!string.IsNullOrEmpty(dev.Identifier) && name.Contains(dev.Identifier, StringComparison.OrdinalIgnoreCase));
                    })
                    .Select(p => new FileInfo(p))
                    .OrderByDescending(fi => fi.LastWriteTimeUtc)
                    .FirstOrDefault();

                return file?.FullName;
            }
        }
        catch { }
        return null;
    }
}
