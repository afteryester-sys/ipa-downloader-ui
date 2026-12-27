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
    private readonly object _jobsFileLock = new();
    private readonly object _logsFileLock = new();
    private readonly string _jobsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "IPAStudio", "firmware-jobs.json");
    private readonly string _logsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "IPAStudio", "firmware-logs.json");
    private const int MaxActivityLogEntries = 100;
    private bool _startupResumeAsked;
    private bool _isInitializing;
    private bool _isLoadingJobs;
    private bool _isSyncingFromSettings;
    private int _workflowGeneration;
    private int _previousFinishedCount;
    private DiskSpaceLevel _lastNotifiedDiskLevel = DiskSpaceLevel.Ok;
    private long _lastDiskMetricsTickMs;
    private bool _diskCriticalDialogShown;
    private bool _diskWarningDialogShown;
    private readonly FirmwareAutoUpdateService? _autoUpdate;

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
        SettingsService settings, OperationService operations, StatisticsService stats,
        FirmwareAutoUpdateService? autoUpdate = null)
    {
        _catalog = catalog;
        _downloads = downloads;
        _settings = settings;
        _operations = operations;
        _stats = stats;
        _autoUpdate = autoUpdate;

        _isInitializing = true;
        try
        {
            _destinationFolder = string.IsNullOrWhiteSpace(settings.Current.FirmwareFolder)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "IPA Studio", "Firmwares")
                : settings.Current.FirmwareFolder;
            _segmentCount = Math.Clamp(settings.Current.FirmwareDownloadThreads, 1, 16);
            _autoCheckIntervalIsMinutes = settings.Current.FirmwareCheckIntervalIsMinutes;
            var totalMin = settings.Current.FirmwareCheckIntervalMinutes > 0
                ? settings.Current.FirmwareCheckIntervalMinutes
                : settings.Current.FirmwareCheckIntervalHours * 60;
            _autoCheckIntervalValue = _autoCheckIntervalIsMinutes
                ? Math.Clamp(totalMin, 1, 120)
                : Math.Clamp(totalMin / 60, 1, 72);
            _isAutoCheckEnabled = settings.Current.FirmwareAutoCheckEnabled;
            _verifyHash = settings.Current.FirmwareVerifyHash;
            _isScheduleEnabled = settings.Current.FirmwareScheduleEnabled;
            _scheduleStartHour = Math.Clamp(settings.Current.FirmwareScheduleStartHour, 0, 23);
            _scheduleEndHour = Math.Clamp(settings.Current.FirmwareScheduleEndHour, 0, 23);
            _isSequentialDownload = settings.Current.FirmwareDownloadSequential;
            _isAutoStartOnLaunchEnabled = settings.Current.FirmwareAutoStartOnLaunch;
            _isAutoDismissHistoryEnabled = settings.Current.FirmwareAutoDismissHistory;
            _isAutoDeleteObsoleteEnabled = settings.Current.FirmwareAutoDeleteObsolete;
            _isAutoResumePendingEnabled = settings.Current.FirmwareAutoResumePending;
        }
        finally
        {
            _isInitializing = false;
        }

        if (_autoUpdate is not null)
        {
            _autoUpdate.LogHandler = (icon, msg, cat) => AddActivityLog(icon, msg, cat);
            _autoUpdate.ExternalCheckHandler = async ct =>
            {
                if (ct.IsCancellationRequested) return;
                var app = System.Windows.Application.Current;
                if (app is null) return;
                await app.Dispatcher.InvokeAsync(async () =>
                {
                    if (ct.IsCancellationRequested) return;
                    if (!IsServicePaused && !IsBlockedBySchedule() && IsAutoCheckEnabled && MyDevices.Count > 0 && !IsChecking)
                    {
                        await StartFirmwareWorkflowAsync(isManual: false);
                    }
                }).Task.Unwrap();
            };
        }

        _settings.Changed += OnExternalSettingsChanged;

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

        Jobs.CollectionChanged += OnJobsChanged;
        MyDevices.CollectionChanged += (_, _) => UpdateDeviceActionLabels();
        LoadPersistedActivityLogs();
        RestoreMyDevices(saveIfChanged: false);
        UpdateDeviceActionLabels();
        LoadPersistedJobs();
        RefreshAutoUpdateTimestamps();
        RefreshDiskSpaceMetrics(notifyTransitions: false);

        _scheduleTimer = new System.Threading.Timer(_ =>
        {
            EvaluateSchedule();
            CheckAutoTssInterval();
            System.Windows.Application.Current?.Dispatcher?.InvokeAsync(() => RefreshDiskSpaceMetrics(notifyTransitions: HasActiveJobs));
        }, null, TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15));

        if (IsAutoStartOnLaunchEnabled)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(2000);
                var app = System.Windows.Application.Current;
                if (app is null) return;
                await app.Dispatcher.InvokeAsync(async () =>
                {
                    if (MyDevices.Count > 0 && !IsChecking && !IsServicePaused && !IsBlockedBySchedule())
                    {
                        await StartFirmwareWorkflowAsync(isManual: false);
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
        if (_isInitializing) return;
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
            if (Jobs.Count > 0 && Jobs.All(j => j.State == FirmwareJobState.Done))
                return Loc.Get("L.Firmware.Service.AllUpToDate");
            if (IsAutoCheckEnabled)
            {
                return HasTssCheckInfo ? LastTssCheckText : Loc.Get("L.Firmware.Service.Active");
            }
            return Loc.Get("L.Firmware.Service.Disabled");
        }
    }

    public bool IsResumeServiceBlockedBySchedule => IsManualLaunchBlockedBySchedule() && !Jobs.Any(j => j.IsSingleDownload && j.CanResume);

    public string ServicePauseResumeToolTip => IsServicePaused
        ? (IsResumeServiceBlockedBySchedule
            ? string.Format(Loc.Get("L.Firmware.Job.Scheduled"), ScheduleStartHour, ScheduleEndHour)
            : Loc.Get("L.Firmware.ResumeService"))
        : Loc.Get("L.Firmware.PauseService");

    public string QueueCompletionBadgeText => Jobs.Count > 0
        ? $"{FinishedCount} / {Jobs.Count}"
        : "";

    public bool AllJobsDone => Jobs.Count > 0 && Jobs.All(j => j.State == FirmwareJobState.Done);

    /// <summary>
    /// Determines whether global <see cref="IsServicePaused"/> may be cleared when resuming.
    /// Strict rule: never clear global pause when schedule blocks manual launches (or outside
    /// the schedule window), and never clear it merely because a single download was started/resumed.
    /// </summary>
    public static bool ShouldClearGlobalServicePause(
        bool isScheduleEnabled,
        bool isWithinSchedule,
        bool allAllowedAreSingle,
        bool hasBlockedNonSingle)
    {
        if (allAllowedAreSingle) return false;
        if (hasBlockedNonSingle) return false;
        if (isScheduleEnabled) return false;
        return isWithinSchedule || !isScheduleEnabled;
    }

    /// <summary>Determines whether a persisted job represents a completed file on disk (including Direct URL jobs with Total == 0).</summary>
    public static bool IsPersistedJobCompleteOnDisk(
        bool fileExists,
        long fileLength,
        long expectedTotal,
        int persistedState)
    {
        if (!fileExists || fileLength <= 0) return false;
        if (expectedTotal > 0) return fileLength == expectedTotal;
        return persistedState == (int)FirmwareJobState.Done;
    }

    /// <summary>Infers the default activity log category from an icon.</summary>
    public static string InferLogCategory(string icon) => icon switch
    {
        "❌" or "⚠️" or "🛑" => "Error",
        "⬇️" or "✅" or "▶️" or "⏸️" or "⏳" or "⏹️" => "Download",
        _ => "All",
    };

    /// <summary>Checks whether a log entry matches the selected history filter.</summary>
    public static bool MatchesHistoryFilter(FirmwareLogEntry entry, string filter)
    {
        if (string.Equals(filter, "Error", StringComparison.OrdinalIgnoreCase))
            return entry.IsError;
        if (string.Equals(filter, "Download", StringComparison.OrdinalIgnoreCase))
            return string.Equals(entry.Category, "Download", StringComparison.OrdinalIgnoreCase);
        return true;
    }

    partial void OnIsSequentialDownloadChanged(bool value)
    {
        if (_isInitializing) return;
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
        if (_isInitializing) return;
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
        if (_isInitializing) return;
        if (!string.IsNullOrWhiteSpace(value))
        {
            _settings.Current.FirmwareFolder = value;
            _settings.Save();
            RefreshDiskSpaceMetrics(notifyTransitions: false);
        }
    }
    [ObservableProperty] private int _segmentCount = 4;
    partial void OnSegmentCountChanged(int value)
    {
        if (_isInitializing) return;
        _settings.Current.FirmwareDownloadThreads = Math.Clamp(value, 1, 16);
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
        if (_isInitializing) return;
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
        if (_isInitializing) return;
        _settings.Current.FirmwareAutoDeleteObsolete = value;
        _settings.Save();
    }

    partial void OnIsAutoResumePendingEnabledChanged(bool value)
    {
        if (_isInitializing) return;
        _settings.Current.FirmwareAutoResumePending = value;
        _settings.Save();
    }

    partial void OnIsAutoDismissHistoryEnabledChanged(bool value)
    {
        if (_isInitializing) return;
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
            category = InferLogCategory(icon);
        }
        var entry = new FirmwareLogEntry
        {
            Icon = icon,
            Message = message,
            Timestamp = DateTime.Now,
            Category = category
        };

        void Apply()
        {
            ActivityLogs.Insert(0, entry);
            if (entry.IsError)
                ErrorLogCount++;

            if (MatchesHistoryFilter(entry, HistoryFilter))
                FilteredActivityLogs.Insert(0, entry);

            while (ActivityLogs.Count > MaxActivityLogEntries)
            {
                var evicted = ActivityLogs[ActivityLogs.Count - 1];
                ActivityLogs.RemoveAt(ActivityLogs.Count - 1);
                if (evicted.IsError)
                    ErrorLogCount = Math.Max(0, ErrorLogCount - 1);
            }

            while (FilteredActivityLogs.Count > MaxActivityLogEntries)
                FilteredActivityLogs.RemoveAt(FilteredActivityLogs.Count - 1);

            OnPropertyChanged(nameof(HasErrors));
            SavePersistedActivityLogs();
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            Apply();
        else
            dispatcher.InvokeAsync(Apply);
    }

    private void LoadPersistedActivityLogs()
    {
        try
        {
            List<FirmwareLogEntry>? list = null;
            lock (_logsFileLock)
            {
                if (File.Exists(_logsPath))
                {
                    var json = File.ReadAllText(_logsPath);
                    list = System.Text.Json.JsonSerializer.Deserialize<List<FirmwareLogEntry>>(json);
                }
            }
            if (list is null || list.Count == 0) return;

            ActivityLogs.Clear();
            FilteredActivityLogs.Clear();
            var errs = 0;
            foreach (var entry in list.Take(MaxActivityLogEntries))
            {
                ActivityLogs.Add(entry);
                if (entry.IsError) errs++;
                if (MatchesHistoryFilter(entry, HistoryFilter))
                    FilteredActivityLogs.Add(entry);
            }
            ErrorLogCount = errs;
            OnPropertyChanged(nameof(HasErrors));
        }
        catch (Exception ex)
        {
            AppLog.Warn($"firmware: failed to load persisted activity logs: {ex.Message}");
        }
    }

    private void SavePersistedActivityLogs()
    {
        try
        {
            var snapshot = ActivityLogs.Take(MaxActivityLogEntries).ToList();
            var json = System.Text.Json.JsonSerializer.Serialize(snapshot, new System.Text.Json.JsonSerializerOptions { WriteIndented = false });
            lock (_logsFileLock)
            {
                var dir = Path.GetDirectoryName(_logsPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var tmp = $"{_logsPath}.{Guid.NewGuid():N}.tmp";
                try
                {
                    File.WriteAllText(tmp, json);
                    File.Move(tmp, _logsPath, overwrite: true);
                }
                catch
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    throw;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"firmware: failed to save activity logs: {ex.Message}");
        }
    }

    [RelayCommand] private void ToggleHistory() => IsHistoryOpen = !IsHistoryOpen;

    [RelayCommand]
    private void ClearHistory()
    {
        ActivityLogs.Clear();
        FilteredActivityLogs.Clear();
        ErrorLogCount = 0;
        OnPropertyChanged(nameof(HasErrors));
        SavePersistedActivityLogs();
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
        if (_isInitializing) return;
        _settings.Current.FirmwareVerifyHash = value;
        _settings.Save();
    }

    partial void OnIsServicePausedChanged(bool value)
    {
        OnPropertyChanged(nameof(ServicePauseResumeToolTip));
        OnPropertyChanged(nameof(IsResumeServiceBlockedBySchedule));
    }

    partial void OnIsScheduleEnabledChanged(bool value)
    {
        if (_isInitializing) return;
        _settings.Current.FirmwareScheduleEnabled = value;
        _settings.Save();
        OnPropertyChanged(nameof(IsResumeServiceBlockedBySchedule));
        OnPropertyChanged(nameof(ServicePauseResumeToolTip));
        EvaluateSchedule();
    }

    partial void OnScheduleStartHourChanged(int value)
    {
        if (_isInitializing) return;
        _settings.Current.FirmwareScheduleStartHour = Math.Clamp(value, 0, 23);
        _settings.Save();
        EvaluateSchedule();
    }

    partial void OnScheduleEndHourChanged(int value)
    {
        if (_isInitializing) return;
        _settings.Current.FirmwareScheduleEndHour = Math.Clamp(value, 0, 23);
        _settings.Save();
        EvaluateSchedule();
    }

    private bool IsBlockedBySchedule() =>
        !FirmwareDownloadService.IsWithinSchedule(IsScheduleEnabled, ScheduleStartHour, ScheduleEndHour, DateTime.Now.Hour);

    /// <summary>
    /// Strict manual-launch rule: whenever the schedule is enabled, manual non-single
    /// starts/resumes are blocked even inside the active schedule window. Only automatic
    /// scheduled runs (or Single Download / Direct URL) may start downloads.
    /// </summary>
    private bool IsManualLaunchBlockedBySchedule() => IsScheduleEnabled;

    private bool IsJobBlockedBySchedule(FirmwareDownloadJob job) =>
        !job.IsSingleDownload && IsBlockedBySchedule();

    public bool IsCurrentTimeInSchedule() =>
        FirmwareDownloadService.IsWithinSchedule(IsScheduleEnabled, ScheduleStartHour, ScheduleEndHour, DateTime.Now.Hour);

    private void ShowScheduleBlockedDialog()
    {
        var title = Loc.Get("L.Firmware.Schedule.BlockedTitle");
        var message = string.Format(
            Loc.Get("L.Firmware.Schedule.BlockedMessage"),
            ScheduleStartHour, ScheduleEndHour);
        AddActivityLog("🗓️", $"{title} ({ScheduleStartHour:00}:00–{ScheduleEndHour:00}:00)", "Error");
        var openSettings = ModernDialog.Confirm(
            message,
            title,
            ModernDialogType.Information,
            confirmText: Loc.Get("L.Firmware.Schedule.OpenSettings"),
            cancelText: Loc.Get("L.Dialog.Ok"));
        StatusText = IsBlockedBySchedule()
            ? string.Format(Loc.Get("L.Firmware.Job.Scheduled"), ScheduleStartHour, ScheduleEndHour)
            : title;
        if (openSettings)
        {
            IsSettingsOpen = true;
        }
    }

    // --------------------------------------------------------- disk metrics & guard

    [ObservableProperty] private string _diskDriveName = "";
    [ObservableProperty] private string _diskFreeText = "—";
    [ObservableProperty] private string _diskFirmwareUsageText = "";
    [ObservableProperty] private string _diskQueueRemainingText = "";
    [ObservableProperty] private bool _hasDiskQueueRemaining;
    [ObservableProperty] private double _diskUsedPercent;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDiskSpaceWarning))]
    [NotifyPropertyChangedFor(nameof(IsDiskSpaceCritical))]
    [NotifyPropertyChangedFor(nameof(HasDiskSpaceAlert))]
    private DiskSpaceLevel _diskSpaceLevel = DiskSpaceLevel.Ok;
    [ObservableProperty] private string _diskSpaceAlertText = "";

    public bool IsDiskSpaceWarning => DiskSpaceLevel == DiskSpaceLevel.Warning;
    public bool IsDiskSpaceCritical => DiskSpaceLevel == DiskSpaceLevel.Critical;
    public bool HasDiskSpaceAlert => DiskSpaceLevel != DiskSpaceLevel.Ok && !string.IsNullOrEmpty(DiskSpaceAlertText);

    private void OnExternalSettingsChanged(object? sender, EventArgs e)
    {
        if (_isInitializing || _isSyncingFromSettings) return;
        System.Windows.Application.Current?.Dispatcher?.InvokeAsync(() =>
        {
            if (_isInitializing || _isSyncingFromSettings) return;
            _isSyncingFromSettings = true;
            _isInitializing = true;
            try
            {
                var s = _settings.Current;
                var folder = string.IsNullOrWhiteSpace(s.FirmwareFolder)
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "IPA Studio", "Firmwares")
                    : s.FirmwareFolder;
                if (!string.Equals(DestinationFolder, folder, StringComparison.OrdinalIgnoreCase))
                    DestinationFolder = folder;
                var threads = Math.Clamp(s.FirmwareDownloadThreads, 1, 16);
                if (SegmentCount != threads) SegmentCount = threads;
                if (AutoCheckIntervalIsMinutes != s.FirmwareCheckIntervalIsMinutes)
                    AutoCheckIntervalIsMinutes = s.FirmwareCheckIntervalIsMinutes;
                var totalMin = s.FirmwareCheckIntervalMinutes > 0
                    ? s.FirmwareCheckIntervalMinutes
                    : s.FirmwareCheckIntervalHours * 60;
                var intervalVal = AutoCheckIntervalIsMinutes
                    ? Math.Clamp(totalMin, 1, 120)
                    : Math.Clamp(totalMin / 60, 1, 72);
                if (AutoCheckIntervalValue != intervalVal) AutoCheckIntervalValue = intervalVal;
                if (IsAutoCheckEnabled != s.FirmwareAutoCheckEnabled) IsAutoCheckEnabled = s.FirmwareAutoCheckEnabled;
                if (VerifyHash != s.FirmwareVerifyHash) VerifyHash = s.FirmwareVerifyHash;
                if (IsScheduleEnabled != s.FirmwareScheduleEnabled) IsScheduleEnabled = s.FirmwareScheduleEnabled;
                var startH = Math.Clamp(s.FirmwareScheduleStartHour, 0, 23);
                if (ScheduleStartHour != startH) ScheduleStartHour = startH;
                var endH = Math.Clamp(s.FirmwareScheduleEndHour, 0, 23);
                if (ScheduleEndHour != endH) ScheduleEndHour = endH;
                if (IsSequentialDownload != s.FirmwareDownloadSequential) IsSequentialDownload = s.FirmwareDownloadSequential;
                if (IsAutoStartOnLaunchEnabled != s.FirmwareAutoStartOnLaunch) IsAutoStartOnLaunchEnabled = s.FirmwareAutoStartOnLaunch;
                if (IsAutoDeleteObsoleteEnabled != s.FirmwareAutoDeleteObsolete) IsAutoDeleteObsoleteEnabled = s.FirmwareAutoDeleteObsolete;
                if (IsAutoResumePendingEnabled != s.FirmwareAutoResumePending) IsAutoResumePendingEnabled = s.FirmwareAutoResumePending;
                if (IsAutoDismissHistoryEnabled != s.FirmwareAutoDismissHistory) IsAutoDismissHistoryEnabled = s.FirmwareAutoDismissHistory;
            }
            finally
            {
                _isInitializing = false;
                _isSyncingFromSettings = false;
            }
            EvaluateSchedule();
            RefreshDiskSpaceMetrics(notifyTransitions: false);
        });
    }

    private long EstimatePendingQueueBytes(bool includeReclaimableForMonitored, out long diskExtraBytesNeeded)
    {
        long totalDownloadRemaining = 0;
        long totalDiskRemaining = 0;
        long totalReclaimable = 0;
        var countedDevices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var job in Jobs)
        {
            if (job.IsFinished || job.IsStopped) continue;
            var expected = job.ExpectedTotal;
            if (expected <= 0) continue;

            var downloadRem = Math.Max(0, expected - job.Downloaded);
            totalDownloadRemaining += downloadRem;

            long partLen = 0;
            try
            {
                var partPath = job.DestinationPath + ".part";
                if (File.Exists(partPath)) partLen = new FileInfo(partPath).Length;
            }
            catch { }
            var accountedForDisk = Math.Max(job.Downloaded, partLen);
            totalDiskRemaining += Math.Max(0, expected - accountedForDisk);

            if (includeReclaimableForMonitored && IsAutoDeleteObsoleteEnabled && !job.IsSingleDownload
                && !string.IsNullOrWhiteSpace(job.Device.Name) && countedDevices.Add(job.Device.Name))
            {
                totalReclaimable += GetReclaimableBytesForDevice(job.Device, job.DestinationPath);
            }
        }
        diskExtraBytesNeeded = Math.Max(0, totalDiskRemaining - totalReclaimable);
        return Math.Max(0, totalDownloadRemaining - totalReclaimable);
    }

    private long GetReclaimableBytesForDevice(FirmwareDevice device, string keepDestinationPath)
    {
        if (!IsAutoDeleteObsoleteEnabled || string.IsNullOrWhiteSpace(DestinationFolder) || !Directory.Exists(DestinationFolder))
            return 0;
        long bytes = 0;
        try
        {
            var keepNames = Jobs
                .Where(j => !j.IsStopped && string.Equals(j.Device.Name, device.Name, StringComparison.OrdinalIgnoreCase))
                .Select(j => Path.GetFileName(j.DestinationPath))
                .Append(Path.GetFileName(keepDestinationPath))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var file in Directory.EnumerateFiles(DestinationFolder, "*.ipsw"))
            {
                var name = Path.GetFileName(file);
                if (FirmwareDownloadService.IsFileForDevice(name, device.Name) && !keepNames.Contains(name))
                {
                    try { bytes += new FileInfo(file).Length; } catch { }
                }
            }
        }
        catch { }
        return bytes;
    }

    public void RefreshDiskSpaceMetrics(bool notifyTransitions = false)
    {
        var remaining = EstimatePendingQueueBytes(includeReclaimableForMonitored: true, out var diskExtraNeeded);
        var metrics = FirmwareDownloadService.GetDiskSpaceMetrics(DestinationFolder, diskExtraNeeded);
        _lastDiskMetricsTickMs = Environment.TickCount64;

        DiskDriveName = metrics.DriveName;
        DiskUsedPercent = metrics.UsedPercent;

        if (metrics.IsAvailable)
        {
            var freeGb = metrics.AvailableBytes / 1024d / 1024d / 1024d;
            var totalGb = metrics.TotalBytes / 1024d / 1024d / 1024d;
            DiskFreeText = string.Format(Loc.Get("L.Firmware.Disk.FreeSummary"), freeGb.ToString("F1"), totalGb.ToString("F1"));
        }
        else
        {
            DiskFreeText = "—";
        }

        var fwGb = metrics.FirmwaresFolderBytes / 1024d / 1024d / 1024d;
        DiskFirmwareUsageText = string.Format(Loc.Get("L.Firmware.Disk.FirmwaresUsed"), fwGb.ToString("F1"));

        HasDiskQueueRemaining = remaining > 0;
        if (remaining > 0)
        {
            var remGb = remaining / 1024d / 1024d / 1024d;
            DiskQueueRemainingText = string.Format(Loc.Get("L.Firmware.Disk.QueueRemaining"), remGb.ToString("F1"));
        }
        else
        {
            DiskQueueRemainingText = "";
        }

        DiskSpaceLevel = metrics.Level;
        if (metrics.Level == DiskSpaceLevel.Critical)
        {
            var freeGb = Math.Max(0, metrics.AvailableBytes) / 1024d / 1024d / 1024d;
            var minGb = FirmwareDownloadService.CriticalDiskBufferBytes / 1024d / 1024d / 1024d;
            DiskSpaceAlertText = string.Format(Loc.Get("L.Firmware.Disk.CriticalAlert"), metrics.DriveName, freeGb.ToString("F1"), minGb.ToString("F0"));
            if (notifyTransitions && _lastNotifiedDiskLevel != DiskSpaceLevel.Critical)
            {
                AddActivityLog("🛑", DiskSpaceAlertText, "Error");
            }
            if (notifyTransitions && metrics.AvailableBytes < FirmwareDownloadService.CriticalDiskBufferBytes && HasActiveJobs)
            {
                HandleDiskSpaceCritical(metrics);
            }
        }
        else if (metrics.Level == DiskSpaceLevel.Warning)
        {
            var freeGb = Math.Max(0, metrics.AvailableBytes) / 1024d / 1024d / 1024d;
            var msg = string.Format(Loc.Get("L.Firmware.Disk.WarningAlert"), metrics.DriveName, freeGb.ToString("F1"));
            if (metrics.AvailableBytes >= FirmwareDownloadService.WarningDiskBufferBytes && metrics.RemainingDownloadBytes > 0)
            {
                var projGb = Math.Max(0, metrics.ProjectedFreeBytes) / 1024d / 1024d / 1024d;
                msg = $"{msg} ({string.Format(Loc.Get("L.Firmware.Disk.ProjectedFree"), projGb.ToString("F1"))})";
            }
            DiskSpaceAlertText = msg;
            if (notifyTransitions && _lastNotifiedDiskLevel == DiskSpaceLevel.Ok)
            {
                AddActivityLog("⚠️", DiskSpaceAlertText, "Error");
                StatusText = DiskSpaceAlertText;
            }
        }
        else
        {
            DiskSpaceAlertText = "";
            _diskCriticalDialogShown = false;
            _diskWarningDialogShown = false;
        }

        _lastNotifiedDiskLevel = metrics.Level;
        OnPropertyChanged(nameof(HasDiskSpaceAlert));
    }

    private void HandleDiskSpaceWarning(DiskSpaceMetrics metrics)
    {
        System.Windows.Application.Current?.Dispatcher?.InvokeAsync(() =>
        {
            var freeGb = Math.Max(0, metrics.AvailableBytes) / 1024d / 1024d / 1024d;
            var msg = string.Format(Loc.Get("L.Firmware.Disk.WarningAlert"), metrics.DriveName, freeGb.ToString("F1"));
            if (metrics.AvailableBytes >= FirmwareDownloadService.WarningDiskBufferBytes && metrics.RemainingDownloadBytes > 0)
            {
                var projGb = Math.Max(0, metrics.ProjectedFreeBytes) / 1024d / 1024d / 1024d;
                msg = $"{msg} ({string.Format(Loc.Get("L.Firmware.Disk.ProjectedFree"), projGb.ToString("F1"))})";
            }
            DiskSpaceLevel = DiskSpaceLevel.Warning;
            DiskSpaceAlertText = msg;
            StatusText = msg;
            OnPropertyChanged(nameof(HasDiskSpaceAlert));
            if (!_diskWarningDialogShown)
            {
                _diskWarningDialogShown = true;
                AddActivityLog("⚠️", msg, "Error");
                ModernDialog.Show(msg, Loc.Get("L.Firmware.Disk.WarningTitle"), ModernDialogButtons.Ok, ModernDialogType.Warning);
            }
        });
    }

    private void HandleDiskSpaceCritical(DiskSpaceMetrics metrics, string? jobTitle = null)
    {
        System.Windows.Application.Current?.Dispatcher?.InvokeAsync(() =>
        {
            var freeGb = Math.Max(0, metrics.AvailableBytes) / 1024d / 1024d / 1024d;
            var minGb = FirmwareDownloadService.CriticalDiskBufferBytes / 1024d / 1024d / 1024d;
            var msg = string.Format(Loc.Get("L.Firmware.Disk.CriticalStopped"), metrics.DriveName, freeGb.ToString("F1"), minGb.ToString("F0"));
            DiskSpaceLevel = DiskSpaceLevel.Critical;
            DiskSpaceAlertText = msg;
            StatusText = msg;
            ErrorText = msg;
            OnPropertyChanged(nameof(HasDiskSpaceAlert));

            // Stop all active and queued downloads so parallel jobs do not finish off the disk.
            PauseAll(markServicePaused: true);

            var logMsg = string.IsNullOrWhiteSpace(jobTitle) ? msg : $"{jobTitle}: {msg}";
            AddActivityLog("🛑", logMsg, "Error");

            if (!_diskCriticalDialogShown)
            {
                _diskCriticalDialogShown = true;
                ModernDialog.Show(msg, Loc.Get("L.Firmware.Disk.CriticalTitle"), ModernDialogButtons.Ok, ModernDialogType.Error);
            }
        });
    }

    private bool CheckDiskSpaceBeforeStart(long requiredBytes, string? destinationPath, FirmwareDevice? device, bool isSingleDownload)
    {
        var reclaimable = (!isSingleDownload && device is not null && !string.IsNullOrWhiteSpace(destinationPath))
            ? GetReclaimableBytesForDevice(device, destinationPath)
            : 0;
        var netRequired = Math.Max(0, requiredBytes - reclaimable);
        var metrics = FirmwareDownloadService.GetDiskSpaceMetrics(DestinationFolder, netRequired);
        if (!metrics.IsAvailable) return true;

        RefreshDiskSpaceMetrics(notifyTransitions: false);
        if (metrics.Level == DiskSpaceLevel.Critical)
        {
            var reqGb = netRequired / 1024d / 1024d / 1024d;
            var availGb = Math.Max(0, metrics.AvailableBytes) / 1024d / 1024d / 1024d;
            var errorMsg = string.Format(Loc.Get("L.Firmware.Error.InsufficientDiskSpace"),
                metrics.DriveName, availGb.ToString("F1"), reqGb.ToString("F1"));
            AddActivityLog("🛑", errorMsg, "Error");
            StatusText = errorMsg;
            ErrorText = errorMsg;
            ModernDialog.Show(errorMsg, Loc.Get("L.Firmware.Disk.CriticalTitle"), ModernDialogButtons.Ok, ModernDialogType.Error);
            return false;
        }
        if (metrics.Level == DiskSpaceLevel.Warning && !_diskWarningDialogShown)
        {
            HandleDiskSpaceWarning(metrics);
        }
        return true;
    }

    private void PruneObsoleteForStartingJob(FirmwareDownloadJob job)
    {
        if (!IsAutoDeleteObsoleteEnabled || job.IsSingleDownload || job.ObsoletePrunedForThisRun) return;
        job.ObsoletePrunedForThisRun = true;
        try
        {
            var keepFileNames = Jobs
                .Where(j => !j.IsStopped && string.Equals(j.Device.Name, job.Device.Name, StringComparison.OrdinalIgnoreCase))
                .Select(j => Path.GetFileName(j.DestinationPath))
                .Append(Path.GetFileName(job.DestinationPath))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var pruned = _downloads.PruneObsoleteFirmwaresForDevice(DestinationFolder, job.Device, keepFileNames, out var freedBytes);
            if (pruned > 0)
            {
                var freedGb = freedBytes / 1024d / 1024d / 1024d;
                AddActivityLog("🗑️", string.Format(Loc.Get("L.Firmware.Log.ObsoletePruned"),
                    $"{job.Device.Name} ({pruned} шт., {freedGb:F1} GB)"), "All");
                RefreshDiskSpaceMetrics(notifyTransitions: false);
            }
        }
        catch (Exception ex)
        {
            AddActivityLog("⚠️", $"Ошибка очистки устаревших прошивок ({job.Device.Name}): {ex.Message}", "Error");
        }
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
                // Release jobs stuck in WaitingSchedule when schedule is disabled.
                foreach (var job in Jobs.Where(j => j.IsScheduled && !j.IsStopped).ToList())
                {
                    job.State = FirmwareJobState.Paused;
                    job.StatusText = Loc.Get("L.Firmware.Paused");
                    job.BytesPerSecond = 0;
                }
                RecomputeAggregate();
                return;
            }

            var inSchedule = IsCurrentTimeInSchedule();
            if (!inSchedule)
            {
                var scheduledText = string.Format(Loc.Get("L.Firmware.Job.Scheduled"), ScheduleStartHour, ScheduleEndHour);
                // Only hold non-single downloads; Single Download is explicitly allowed outside schedule.
                var held = Jobs.Where(j => !j.IsSingleDownload && !j.IsUserPaused && !j.IsStopped
                                           && (j.IsActive || j.State == FirmwareJobState.Queued || j.State == FirmwareJobState.WaitingSchedule)).ToList();
                foreach (var job in held)
                {
                    job.IsAssembling = false;
                    job.State = FirmwareJobState.WaitingSchedule;
                    job.StatusText = scheduledText;
                    job.BytesPerSecond = 0;
                    job.Cts?.Cancel();
                }
                if (held.Count > 0)
                    AddActivityLog("🗓️", $"{held.Count} — {scheduledText}", "Download");
            }
            else if (!IsServicePaused)
            {
                var resumed = Jobs.Where(j => j.IsScheduled && !j.IsUserPaused && !j.IsStopped).ToList();
                foreach (var job in resumed)
                {
                    ResumeJob(job, isManual: false);
                }
                if (resumed.Count > 0)
                    AddActivityLog("▶️", string.Format(Loc.Get("L.Firmware.Log.ScheduleResumed"), resumed.Count), "Download");
                ProcessNextQueuedJob();
            }
            RecomputeAggregate();
        });
    }

    private DateTime _lastPeriodicAutoCheck = DateTime.UtcNow;

    private void CheckAutoTssInterval()
    {
        // When FirmwareAutoUpdateService is attached, it drives the unified background check
        // so two timers never double-check or race.
        if (_autoUpdate is not null) return;
        if (!IsAutoCheckEnabled || IsServicePaused || IsBlockedBySchedule() || MyDevices.Count == 0 || IsChecking) return;
        var interval = AutoCheckIntervalIsMinutes
            ? TimeSpan.FromMinutes(Math.Clamp(AutoCheckIntervalValue, 1, 120))
            : TimeSpan.FromHours(Math.Clamp(AutoCheckIntervalValue, 1, 72));
        if (DateTime.UtcNow - _lastPeriodicAutoCheck >= interval)
        {
            _lastPeriodicAutoCheck = DateTime.UtcNow;
            System.Windows.Application.Current?.Dispatcher?.InvokeAsync(async () =>
            {
                await StartFirmwareWorkflowAsync(isManual: false);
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

    private async Task CheckAllDevicesCoreAsync(bool preserveCompletionStatus = false)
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
        if (!preserveCompletionStatus)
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
        _downloads.CleanupInvalidTemporaryFiles(DestinationFolder, TimeSpan.Zero, skipRecentlyModified: false);
        RefreshDiskSpaceMetrics(notifyTransitions: false);
        StatusText = Loc.Get("L.Firmware.Settings.CleanCache");
    }

    [RelayCommand]
    private void ToggleActiveJobPause()
    {
        var job = ActiveJob;
        if (job is null) return;
        if (job.CanPause) PauseJob(job);
        else if (job.CanResume) ResumeJob(job, isManual: true);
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
        if (MyDevices.Count == 0) RestoreMyDevices(saveIfChanged: false);
        if (Jobs.Count == 0) LoadPersistedJobs();
        if (_allDevices.Count == 0) await LoadDevicesAsync();
        RefreshDiskSpaceMetrics(notifyTransitions: false);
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
        if (IsManualLaunchBlockedBySchedule())
        {
            ShowScheduleBlockedDialog();
            return;
        }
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
            if (existing.CanResume) ResumeJob(existing, isManual: true);
            return;
        }

        if (!CheckDiskSpaceBeforeStart(release.FileSize, destination, SelectedDevice, isSingleDownload: false))
            return;

        var job = new FirmwareDownloadJob(SelectedDevice, release, destination, job => PauseJob(job), job => ResumeJob(job, isManual: true), StopJob);
        Jobs.Add(job);
        IsServicePaused = false;
        AddActivityLog("⬇️", $"{SelectedDevice.Name} ({release.Version}) — {Loc.Get("L.Firmware.Job.Queued")}", "Download");
        if (IsSequentialDownload && Jobs.Any(j => j != job && j.IsNetworkDownloading))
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
    private void DownloadFirmware(object? arg)
    {
        var release = arg switch
        {
            FirmwareRelease r => r,
            FirmwareReleaseItem item => item.Release,
            _ => null
        };
        if (release is null) return;
        if (IsManualLaunchBlockedBySchedule())
        {
            ShowScheduleBlockedDialog();
            return;
        }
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
            if (existing.CanResume) ResumeJob(existing, isManual: true);
            return;
        }

        if (!CheckDiskSpaceBeforeStart(release.FileSize, destination, device, isSingleDownload: false))
            return;

        var job = new FirmwareDownloadJob(device, release, destination, job => PauseJob(job), job => ResumeJob(job, isManual: true), StopJob, isSingleDownload: false, MoveJobUp, MoveJobDown);
        Jobs.Add(job);
        IsServicePaused = false;
        AddActivityLog("⬇️", $"{device.Name} ({release.Version}) — {Loc.Get("L.Firmware.Job.Queued")}", "Download");
        if (IsSequentialDownload && Jobs.Any(j => j != job && j.IsNetworkDownloading))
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
            existing.IsSingleDownload = true;
            if (existing.CanResume) ResumeJob(existing, isManual: true);
            return;
        }

        if (!CheckDiskSpaceBeforeStart(release.FileSize, destination, device, isSingleDownload: true))
            return;

        var job = new FirmwareDownloadJob(device, release, destination, job => PauseJob(job), job => ResumeJob(job, isManual: true), StopJob, isSingleDownload: true, MoveJobUp, MoveJobDown);
        Jobs.Add(job);
        AddActivityLog("⬇️", $"{device.Name} ({release.Version}) — {Loc.Get("L.Firmware.Job.Queued")}", "Download");
        if (IsSequentialDownload && Jobs.Any(j => j != job && j.IsNetworkDownloading))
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
    private void DownloadSelected()
    {
        var device = SelectedDevice;
        if (device is null) return;
        if (IsManualLaunchBlockedBySchedule())
        {
            ShowScheduleBlockedDialog();
            return;
        }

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
        if (IsManualLaunchBlockedBySchedule())
        {
            ShowScheduleBlockedDialog();
            return;
        }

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
            await StartFirmwareWorkflowAsync(isManual: true);
        }
    }

    [RelayCommand]
    private async Task StopWorkflowServiceAsync()
    {
        Interlocked.Increment(ref _workflowGeneration);
        IsServicePaused = true;
        IsWorkflowActive = false;
        IsChecking = false;

        // Capture jobs BEFORE pausing them so they are actually stopped and cleaned up.
        var jobsToStop = Jobs.Where(j => j.State is FirmwareJobState.Running or FirmwareJobState.Reconnecting or FirmwareJobState.Queued or FirmwareJobState.WaitingSchedule).ToList();
        foreach (var job in jobsToStop)
        {
            job.IsStopped = true;
            job.IsUserPaused = true;
        }
        PauseAll(markServicePaused: true);

        foreach (var job in jobsToStop)
        {
            await StopJobCoreAsync(job, triggerNext: false);
        }

        StatusText = Loc.Get("L.Firmware.ServiceStopped");
        AddActivityLog("⏹️", Loc.Get("L.Firmware.Log.ServiceStopped"), "All");
        OnPropertyChanged(nameof(ServiceStatusBadgeText));
        OnPropertyChanged(nameof(IsServiceActive));
        NotifyWorkflowStateChanged();
        RefreshDiskSpaceMetrics(notifyTransitions: false);
    }

    [RelayCommand]
    private Task StartFirmwareWorkflowAsync() => StartFirmwareWorkflowAsync(isManual: true);

    private async Task StartFirmwareWorkflowAsync(bool isManual)
    {
        if (MyDevices.Count == 0 || IsChecking) return;
        if (!isManual && IsServicePaused) return;
        if (isManual ? IsManualLaunchBlockedBySchedule() : IsBlockedBySchedule())
        {
            if (isManual) ShowScheduleBlockedDialog();
            return;
        }

        IsChecking = true;
        IsWorkflowActive = true;
        if (isManual) IsServicePaused = false;
        var workflowGen = Volatile.Read(ref _workflowGeneration);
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

            // 1. Clean up invalid/corrupt temporary parts (skip active manifests from running jobs)
            _downloads.CleanupInvalidTemporaryFiles(DestinationFolder, skipRecentlyModified: true);

            // NOTE: Obsolete firmwares are intentionally NOT pruned upfront for all devices.
            // Each device's obsolete firmware is deleted only when that specific device's new
            // download actually starts (in RunJobAsync).

            // 2. Collect target releases and verify disk space before queueing
            var releasesToProcess = new List<(FirmwareDevice Device, FirmwareRelease Release, string Destination, string PartPath)>();
            foreach (var device in targets)
            {
                if (workflowGen != Volatile.Read(ref _workflowGeneration)) return;
                // Always query the catalog API (it falls back to cache automatically if offline),
                // so newly released versions like 27.3.1 are detected instead of stuck on stale disk cache.
                var cached = await _catalog.GetDeviceAsync(device.Identifier);
                if (workflowGen != Volatile.Read(ref _workflowGeneration)) return;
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
                        .ThenByDescending(f => FirmwareDownloadService.ParseComparableVersion(f.Version))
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

            // Re-check pause/stop/schedule after async catalog lookups.
            if (workflowGen != Volatile.Read(ref _workflowGeneration)) return;
            if (isManual ? IsManualLaunchBlockedBySchedule() : IsBlockedBySchedule())
            {
                if (isManual) ShowScheduleBlockedDialog();
                return;
            }
            if (!isManual && IsServicePaused) return;

            // Free disk space check (accounting for reclaimable old files ONLY for devices being updated if enabled).
            long totalRawBytes = 0;
            long totalReclaimableBytes = 0;
            var countedReclaimDevices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in releasesToProcess)
            {
                var currentPartBytes = File.Exists(r.PartPath) ? new FileInfo(r.PartPath).Length : 0;
                totalRawBytes += Math.Max(0, r.Release.FileSize - currentPartBytes);
                if (IsAutoDeleteObsoleteEnabled && countedReclaimDevices.Add(r.Device.Name))
                {
                    totalReclaimableBytes += GetReclaimableBytesForDevice(r.Device, r.Destination);
                }
            }
            long totalEstimatedBytes = Math.Max(0, totalRawBytes - totalReclaimableBytes);

            if (totalEstimatedBytes > 0)
            {
                var preMetrics = FirmwareDownloadService.GetDiskSpaceMetrics(DestinationFolder, totalEstimatedBytes);
                if (preMetrics.IsAvailable)
                {
                    if (preMetrics.Level == DiskSpaceLevel.Critical)
                    {
                        var requiredGb = totalEstimatedBytes / 1024d / 1024d / 1024d;
                        var availableGb = Math.Max(0, preMetrics.AvailableBytes) / 1024d / 1024d / 1024d;
                        var errorMsg = string.Format(Loc.Get("L.Firmware.Error.InsufficientDiskSpace"),
                            preMetrics.DriveName, availableGb.ToString("F1"), requiredGb.ToString("F1"));
                        AddActivityLog("🛑", errorMsg, "Error");
                        StatusText = errorMsg;
                        ErrorText = errorMsg;
                        if (isManual)
                        {
                            ModernDialog.Show(errorMsg, Loc.Get("L.Firmware.Disk.CriticalTitle"), ModernDialogButtons.Ok, ModernDialogType.Error);
                        }
                        return;
                    }
                    if (preMetrics.Level == DiskSpaceLevel.Warning && isManual)
                    {
                        HandleDiskSpaceWarning(preMetrics);
                    }
                }
            }

            foreach (var (device, release, destination, partPath) in releasesToProcess)
            {
                // Active, queued, paused, or stale completed job already in memory
                var existing = Jobs.FirstOrDefault(j =>
                    string.Equals(j.DestinationPath, destination, StringComparison.OrdinalIgnoreCase) ||
                    (string.Equals(j.Device.Identifier, device.Identifier, StringComparison.OrdinalIgnoreCase) && string.Equals(j.Release.BuildId, release.BuildId, StringComparison.OrdinalIgnoreCase)));
                if (existing is not null)
                {
                    var dups = Jobs.Where(j => j != existing && (string.Equals(j.DestinationPath, destination, StringComparison.OrdinalIgnoreCase) || (string.Equals(j.Device.Identifier, device.Identifier, StringComparison.OrdinalIgnoreCase) && string.Equals(j.Release.BuildId, release.BuildId, StringComparison.OrdinalIgnoreCase)))).ToList();
                    foreach (var d in dups) Jobs.Remove(d);

                    if (existing.State == FirmwareJobState.Done)
                    {
                        // Releases still in releasesToProcess failed the disk validity check above,
                        // so any existing Done job entry is stale and must be replaced.
                        Jobs.Remove(existing);
                        existing = null;
                    }
                    else if (existing.State == FirmwareJobState.Queued || existing.IsActive)
                    {
                        continue;
                    }
                    else if (existing.CanResume)
                    {
                        // Never auto-resume a job the user explicitly paused during a background check!
                        if (!isManual && existing.IsUserPaused)
                            continue;
                        ResumeJob(existing, isManual: isManual);
                        totalResumed++;
                        AddActivityLog("▶️", $"{device.Name} ({release.Version}) — возобновление загрузки", "Download");
                        continue;
                    }
                    else
                    {
                        continue;
                    }
                }

                // Needs to be downloaded / resumed
                var job = new FirmwareDownloadJob(device, release, destination, job => PauseJob(job), job => ResumeJob(job, isManual: true), StopJob, isSingleDownload: false, MoveJobUp, MoveJobDown);
                Jobs.Add(job);
                totalEnqueued++;

                if (IsSequentialDownload && Jobs.Any(j => j != job && j.IsNetworkDownloading))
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
            RefreshDiskSpaceMetrics(notifyTransitions: false);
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
    private async Task DownloadAllMonitoredSignedAsync() => await StartFirmwareWorkflowAsync(isManual: true);

    [RelayCommand]
    private void PauseWorkflowService()
    {
        IsServicePaused = true;
        PauseAll(markServicePaused: true);
        StatusText = Loc.Get("L.Firmware.ServicePaused");
        AddActivityLog("⏸️", Loc.Get("L.Firmware.Log.ServicePaused"));
        OnPropertyChanged(nameof(ServiceStatusBadgeText));
        OnPropertyChanged(nameof(IsServiceActive));
    }

    [RelayCommand]
    private void ResumeWorkflowService()
    {
        var scheduleBlocksManual = IsManualLaunchBlockedBySchedule();
        var hasBlockedNonSingle = scheduleBlocksManual && (
            Jobs.Any(j => !j.IsSingleDownload && j.CanResume) ||
            !IsCurrentTimeInSchedule() ||
            !Jobs.Any(j => j.IsSingleDownload && j.CanResume));

        if (hasBlockedNonSingle)
        {
            ShowScheduleBlockedDialog();
            // Still allow resuming single downloads if any are paused, WITHOUT clearing global IsServicePaused.
            if (!Jobs.Any(j => j.IsSingleDownload && j.CanResume))
                return;
        }

        var resumable = Jobs.Where(j => j.CanResume && !j.IsStopped).ToList();
        var allowed = resumable.Where(j => j.IsSingleDownload || !scheduleBlocksManual).ToList();
        var allAllowedAreSingle = allowed.Count > 0 && allowed.All(j => j.IsSingleDownload);

        if (ShouldClearGlobalServicePause(IsScheduleEnabled, IsCurrentTimeInSchedule(), allAllowedAreSingle, hasBlockedNonSingle))
        {
            IsServicePaused = false;
            StatusText = Loc.Get("L.Firmware.ServiceResumed");
            AddActivityLog("▶️", Loc.Get("L.Firmware.Log.ServiceResumed"));
        }

        ResumeAllCore(showBlockedDialog: false);
        OnPropertyChanged(nameof(ServiceStatusBadgeText));
        OnPropertyChanged(nameof(IsServiceActive));
        OnPropertyChanged(nameof(IsResumeServiceBlockedBySchedule));
        OnPropertyChanged(nameof(ServicePauseResumeToolTip));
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

        Interlocked.Increment(ref _workflowGeneration);
        IsServicePaused = true;
        IsWorkflowActive = false;
        IsChecking = false;

        // Capture jobs BEFORE pausing them so they are actually stopped and cleaned up.
        var jobsToStop = Jobs.Where(j => j.State is FirmwareJobState.Running or FirmwareJobState.Reconnecting or FirmwareJobState.Queued or FirmwareJobState.WaitingSchedule).ToList();
        foreach (var job in jobsToStop)
        {
            job.IsStopped = true;
            job.IsUserPaused = true;
        }
        PauseAll(markServicePaused: true);

        foreach (var job in jobsToStop)
        {
            await StopJobCoreAsync(job, triggerNext: false);
        }

        StatusText = Loc.Get("L.Firmware.ServiceStopped");
        AddActivityLog("⏹️", Loc.Get("L.Firmware.Log.ServiceStopped"));
        OnPropertyChanged(nameof(ServiceStatusBadgeText));
        OnPropertyChanged(nameof(IsServiceActive));
        RefreshDiskSpaceMetrics(notifyTransitions: false);
    }

    public void ProcessNextQueuedJob()
    {
        if (IsServicePaused)
        {
            // Keep Single Download strictly independent: allow queued single downloads even when
            // the global service is paused (e.g. outside schedule window), without unpausing it.
            var nextSingleWhenPaused = Jobs.FirstOrDefault(j => j.IsSingleDownload && !j.IsUserPaused && !j.IsStopped && j.State == FirmwareJobState.Queued);
            if (nextSingleWhenPaused is not null && (!IsSequentialDownload || !Jobs.Any(j => j.IsNetworkDownloading)))
            {
                _ = RunJobAsync(nextSingleWhenPaused);
            }
            return;
        }
        if (IsBlockedBySchedule())
        {
            var scheduledText = string.Format(Loc.Get("L.Firmware.Job.Scheduled"), ScheduleStartHour, ScheduleEndHour);
            foreach (var q in Jobs.Where(j => !j.IsSingleDownload && !j.IsUserPaused && j.State == FirmwareJobState.Queued).ToList())
            {
                q.State = FirmwareJobState.WaitingSchedule;
                q.StatusText = scheduledText;
                q.BytesPerSecond = 0;
            }
            RecomputeAggregate();
            // Even when schedule blocks monitored downloads, single downloads may still run!
            var nextSingle = Jobs.FirstOrDefault(j => j.IsSingleDownload && !j.IsUserPaused && !j.IsStopped && j.State == FirmwareJobState.Queued);
            if (nextSingle is not null && (!IsSequentialDownload || !Jobs.Any(j => j.IsNetworkDownloading)))
            {
                _ = RunJobAsync(nextSingle);
            }
            return;
        }

        if (!IsSequentialDownload) return;
        var hasActiveNetwork = Jobs.Any(j => j.IsNetworkDownloading);
        if (hasActiveNetwork) return;

        var next = Jobs.FirstOrDefault(j => j.State == FirmwareJobState.Queued && !j.IsUserPaused && !j.IsStopped);
        if (next is not null)
        {
            _ = RunJobAsync(next);
        }
    }

    public void StartAllQueuedJobs()
    {
        if (IsServicePaused) return;
        var blocked = IsBlockedBySchedule();
        var scheduledText = blocked
            ? string.Format(Loc.Get("L.Firmware.Job.Scheduled"), ScheduleStartHour, ScheduleEndHour)
            : "";
        var queued = Jobs.Where(j => j.State == FirmwareJobState.Queued && !j.IsUserPaused && !j.IsStopped).ToList();
        foreach (var job in queued)
        {
            if (blocked && !job.IsSingleDownload)
            {
                job.State = FirmwareJobState.WaitingSchedule;
                job.StatusText = scheduledText;
                job.BytesPerSecond = 0;
                continue;
            }
            _ = RunJobAsync(job);
        }
        RecomputeAggregate();
    }

    private void EnqueueBatchReleases(FirmwareDevice device, IEnumerable<FirmwareRelease> releases, bool isSingle)
    {
        if (!isSingle && IsManualLaunchBlockedBySchedule())
        {
            ShowScheduleBlockedDialog();
            return;
        }

        PersistDownloadSettings();
        var releaseList = releases.ToList();
        var toAdd = new List<(FirmwareRelease Release, string Destination)>();
        var alreadyDoneCount = 0;

        foreach (var release in releaseList)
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
            toAdd.Add((release, destination));
        }

        if (toAdd.Count > 0)
        {
            var batchBytes = toAdd.Sum(x => Math.Max(0, x.Release.FileSize));
            if (!CheckDiskSpaceBeforeStart(batchBytes, toAdd[0].Destination, device, isSingle))
                return;
        }

        var addedCount = 0;
        if (!isSingle)
            IsServicePaused = false;

        foreach (var (release, destination) in toAdd)
        {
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
                }
                else if (existing.State == FirmwareJobState.Queued || existing.IsActive)
                {
                    continue;
                }
                else if (existing.CanResume)
                {
                    ResumeJob(existing, isManual: true);
                    addedCount++;
                    continue;
                }
                else
                {
                    continue;
                }
            }

            var job = new FirmwareDownloadJob(device, release, destination, j => PauseJob(j), j => ResumeJob(j, isManual: true), StopJob, isSingleDownload: isSingle, MoveJobUp, MoveJobDown);
            Jobs.Add(job);
            addedCount++;

            if (IsSequentialDownload && Jobs.Any(j => j != job && j.IsNetworkDownloading))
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
            AddActivityLog("⬇️", $"{device.Name}: {StatusText}", "Download");
        }
        else if (alreadyDoneCount > 0)
        {
            StatusText = Loc.Get("L.Firmware.AllAlreadyDownloaded");
            AddActivityLog("✅", $"{device.Name}: {StatusText}", "Download");
        }
        RefreshDiskSpaceMetrics(notifyTransitions: false);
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
            existing.IsSingleDownload = true;
            if (existing.CanResume) ResumeJob(existing, isManual: true);
            DirectUrlInput = "";
            return;
        }

        if (!CheckDiskSpaceBeforeStart(0, destination, device, isSingleDownload: true))
            return;

        var job = new FirmwareDownloadJob(device, release, destination, j => PauseJob(j), j => ResumeJob(j, isManual: true), StopJob, isSingleDownload: true, MoveJobUp, MoveJobDown);
        Jobs.Add(job);
        AddActivityLog("⬇️", $"Direct URL: {fileName}", "Download");
        DirectUrlInput = "";
        if (IsSequentialDownload && Jobs.Any(j => j != job && j.IsNetworkDownloading))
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
    private void PauseAll() => PauseAll(markServicePaused: true);

    private void PauseAll(bool markServicePaused)
    {
        Interlocked.Increment(ref _workflowGeneration);
        if (markServicePaused) IsServicePaused = true;

        // First mark all queued/scheduled jobs paused so pausing active jobs never auto-starts
        // the next queued item in sequential mode!
        foreach (var job in Jobs.Where(j => j.State is FirmwareJobState.Queued or FirmwareJobState.WaitingSchedule).ToList())
        {
            job.IsUserPaused = true;
            job.IsAssembling = false;
            job.State = FirmwareJobState.Paused;
            job.StatusText = Loc.Get("L.Firmware.Paused");
            job.BytesPerSecond = 0;
            job.Cts?.Cancel();
        }
        foreach (var job in Jobs.Where(j => j.CanPause).ToList())
        {
            PauseJob(job, startNextQueued: false);
        }
        RecomputeAggregate();
    }

    [RelayCommand]
    private async Task StopAllAsync()
    {
        Interlocked.Increment(ref _workflowGeneration);
        IsServicePaused = true;
        var snapshot = Jobs.ToList();
        foreach (var job in snapshot)
        {
            job.IsStopped = true;
            job.IsUserPaused = true;
            job.IsAssembling = false;
            job.Cts?.Cancel();
        }
        foreach (var job in snapshot) await StopJobCoreAsync(job, triggerNext: false);
        if (snapshot.Count > 0)
            AddActivityLog("⏹️", Loc.Get("L.Firmware.Log.ServiceStopped"), "Download");
        RefreshDiskSpaceMetrics(notifyTransitions: false);
    }

    [RelayCommand]
    private void ResumeAll() => ResumeAllCore(showBlockedDialog: true);

    private void ResumeAllCore(bool showBlockedDialog)
    {
        var blocked = IsManualLaunchBlockedBySchedule();
        var resumable = Jobs.Where(j => j.CanResume && !j.IsStopped).ToList();
        if (showBlockedDialog && blocked && resumable.Any(j => !j.IsSingleDownload))
        {
            ShowScheduleBlockedDialog();
        }

        var allowed = resumable.Where(j => j.IsSingleDownload || !blocked).ToList();
        if (allowed.Count == 0) return;

        var hasBlockedNonSingle = blocked && resumable.Any(j => !j.IsSingleDownload);
        var allAllowedAreSingle = allowed.All(j => j.IsSingleDownload);
        var mayClearGlobalPause = ShouldClearGlobalServicePause(
            IsScheduleEnabled, IsCurrentTimeInSchedule(), allAllowedAreSingle, hasBlockedNonSingle);

        if (IsSequentialDownload)
        {
            var first = allowed[0];
            var remaining = allowed.Sum(j =>
            {
                long partLen = 0;
                try
                {
                    var partPath = j.DestinationPath + ".part";
                    if (File.Exists(partPath)) partLen = new FileInfo(partPath).Length;
                }
                catch { }
                return Math.Max(0, j.ExpectedTotal - Math.Max(j.Downloaded, partLen));
            });
            if (!CheckDiskSpaceBeforeStart(remaining, first.DestinationPath, first.Device, allAllowedAreSingle))
                return;

            if (mayClearGlobalPause)
                IsServicePaused = false;
            foreach (var job in allowed)
            {
                job.IsUserPaused = false;
                job.ErrorText = null;
                job.State = FirmwareJobState.Queued;
                job.StatusText = Loc.Get("L.Firmware.Job.Queued");
            }
            AddActivityLog("▶️", $"{allowed.Count} — {Loc.Get("L.Firmware.ServiceResumed")}", "Download");
            ProcessNextQueuedJob();
        }
        else
        {
            if (mayClearGlobalPause)
                IsServicePaused = false;
            foreach (var job in allowed) ResumeJob(job, isManual: true);
            AddActivityLog("▶️", $"{allowed.Count} — {Loc.Get("L.Firmware.ServiceResumed")}", "Download");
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

    private void PauseJob(FirmwareDownloadJob job, bool startNextQueued = true)
    {
        job.IsUserPaused = true;
        job.IsAssembling = false;
        job.State = FirmwareJobState.Paused;
        job.StatusText = Loc.Get("L.Firmware.Paused");
        job.BytesPerSecond = 0;
        job.Cts?.Cancel();
        RecomputeAggregate();
        SavePersistedJobs();
        if (startNextQueued && !IsServicePaused)
        {
            ProcessNextQueuedJob();
        }
    }

    private void ResumeJob(FirmwareDownloadJob job, bool isManual = true)
    {
        if (job.IsActive || job.IsStopped) return;
        job.ErrorText = null;
        if (isManual && !job.IsSingleDownload && IsManualLaunchBlockedBySchedule())
        {
            ShowScheduleBlockedDialog();
            return;
        }
        if (IsJobBlockedBySchedule(job))
        {
            job.State = FirmwareJobState.WaitingSchedule;
            job.StatusText = string.Format(Loc.Get("L.Firmware.Job.Scheduled"), ScheduleStartHour, ScheduleEndHour);
            job.BytesPerSecond = 0;
            RecomputeAggregate();
            return;
        }

        if (isManual)
        {
            job.IsUserPaused = false;
            var remaining = Math.Max(0, job.ExpectedTotal - job.Downloaded);
            if (!CheckDiskSpaceBeforeStart(remaining, job.DestinationPath, job.Device, job.IsSingleDownload))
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

    private void StopJob(FirmwareDownloadJob job) => _ = StopJobCoreAsync(job, triggerNext: true);

    private async Task StopJobCoreAsync(FirmwareDownloadJob job, bool triggerNext)
    {
        job.IsStopped = true;
        job.IsUserPaused = true;
        job.IsAssembling = false;
        job.Cts?.Cancel();

        // Wait for the runner task to fully exit and release file handles / finish any
        // final manifest save before deleting temp files (prevents manifest resurrection!).
        if (_runningJobs.TryGetValue(job, out var runningTask) && !runningTask.IsCompleted)
        {
            try { await Task.WhenAny(runningTask, Task.Delay(5000)); } catch { }
        }
        for (var i = 0; i < 40 && job.IsActive; i++) await Task.Delay(25);

        _downloads.DeleteTemporaryFiles(job.DestinationPath);
        Jobs.Remove(job);
        if (_jobOperations.Remove(job, out var operation)) operation.Finish(OperationState.Cancelled, Loc.Get("L.Firmware.Stopped"));
        StatusText = Loc.Get("L.Firmware.Stopped");
        AddActivityLog("⏹️", $"{job.Title} — {Loc.Get("L.Firmware.Stopped")}", "Download");
        RecomputeAggregate();
        RefreshDiskSpaceMetrics(notifyTransitions: false);
        if (triggerNext && !IsServicePaused)
        {
            ProcessNextQueuedJob();
        }
    }

    private async Task RunJobAsync(FirmwareDownloadJob job)
    {
        if (job.IsStopped || job.IsUserPaused) return;
        if (IsJobBlockedBySchedule(job))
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

        if (_runningJobs.TryGetValue(job, out var priorTask) && !priorTask.IsCompleted)
        {
            try { await Task.WhenAny(priorTask, Task.Delay(5000)); } catch { }
        }

        // Re-check after awaiting prior task — user may have paused or stopped meanwhile!
        if (job.IsStopped || job.IsUserPaused) return;

        job.Cts?.Dispose();
        job.Cts = new CancellationTokenSource();

        if (IsJobBlockedBySchedule(job))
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

        // Requirement 1: Delete obsolete firmware ONLY for this job's device right as it
        // actually begins downloading (never upfront for queued/unstarted devices).
        PruneObsoleteForStartingJob(job);

        AddActivityLog("⬇️", string.Format(Loc.Get("L.Firmware.Log.DownloadStarted"), job.Title));

        var completing = false;
        var reporter = new Progress<FirmwareDownloadProgress>(p =>
        {
            if (completing || job.State != FirmwareJobState.Running) return;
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
                    if (!IsServicePaused) ProcessNextQueuedJob();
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
            if (Environment.TickCount64 - _lastDiskMetricsTickMs >= 3000)
            {
                RefreshDiskSpaceMetrics(notifyTransitions: true);
            }
        });

        try
        {
            string savedPath;
            for (var attempt = 0; ; attempt++)
            {
                if (job.IsStopped || job.IsUserPaused)
                {
                    job.Cts.Cancel();
                    throw new OperationCanceledException(job.Cts.Token);
                }
                if (IsJobBlockedBySchedule(job))
                {
                    job.Cts.Cancel();
                    throw new OperationCanceledException(job.Cts.Token);
                }

                try
                {
                    savedPath = await _downloads.DownloadToFileAsync(
                        job.Firmware, job.DestinationPath, SegmentCount, reporter, job.Cts.Token,
                        VerifyHash, _diskAssemblyGate,
                        onDiskWarning: HandleDiskSpaceWarning,
                        criticalDiskBufferBytes: FirmwareDownloadService.CriticalDiskBufferBytes);
                    break;
                }
                catch (InsufficientDiskSpaceException)
                {
                    throw;
                }
                catch (IOException ioEx) when (FirmwareDownloadService.IsDiskFullException(ioEx))
                {
                    var m = FirmwareDownloadService.GetDiskSpaceMetrics(DestinationFolder, 0);
                    throw new InsufficientDiskSpaceException(ioEx.Message, m.DriveName, m.AvailableBytes,
                        FirmwareDownloadService.CriticalDiskBufferBytes, ioEx);
                }
                catch (Exception ex) when ((ex is HttpRequestException or IOException or EndOfStreamException or TimeoutException or System.Net.Sockets.SocketException)
                                           && !job.Cts.IsCancellationRequested && !job.IsUserPaused && !job.IsStopped)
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
                        for (var w = 0; w < 7 && !job.Cts.IsCancellationRequested && !job.IsUserPaused && !job.IsStopped; w++)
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

                    if (!job.Cts.IsCancellationRequested && !job.IsUserPaused && !job.IsStopped)
                    {
                        job.StatusText = Loc.Get("L.Firmware.ResumingDownload");
                        operation.Detail = job.StatusText;
                        job.State = FirmwareJobState.Running;
                        AddActivityLog("🌐", string.Format(Loc.Get("L.Firmware.Log.NetworkRestoredJob"), job.Title), "Download");
                        RecomputeAggregate();
                    }
                }
            }

            // Persist completion metadata & activity log BEFORE transitioning State to Done,
            // because State=Done synchronously triggers RecomputeAggregate() / SavePersistedJobs().
            // Block any late queued IProgress<T> callbacks from overwriting final bytes/status.
            completing = true;
            if (job.ExpectedTotal > 0)
                job.Downloaded = job.ExpectedTotal;
            else if (job.Total > 0)
                job.Downloaded = job.Total;
            else if (File.Exists(savedPath))
            {
                try { var len = new FileInfo(savedPath).Length; job.Total = len; job.Downloaded = len; } catch { }
            }
            job.Progress = 100;
            job.BytesPerSecond = 0;
            job.StatusText = Loc.Get("L.Firmware.Done");
            RecordCompletedDownload(job.Device, job.Firmware, savedPath);
            _stats.RecordFirmwareDownload(job.Device.Name, job.Firmware.Version, job.ExpectedTotal);
            AddActivityLog("✅", string.Format(Loc.Get("L.Firmware.Log.DownloadFinished"), job.Title), "Download");
            operation.Finish(OperationState.Done, job.Title);
            _jobOperations.Remove(job);
            job.State = FirmwareJobState.Done;
        }
        catch (InsufficientDiskSpaceException dex)
        {
            job.IsUserPaused = true;
            job.State = FirmwareJobState.Paused;
            job.BytesPerSecond = 0;
            job.ErrorText = dex.Message;
            job.StatusText = Loc.Get("L.Firmware.Disk.StoppedBadge");
            if (_jobOperations.Remove(job, out var op))
            {
                op.Finish(OperationState.Failed, dex.Message);
            }
            var metrics = FirmwareDownloadService.GetDiskSpaceMetrics(DestinationFolder, 0);
            HandleDiskSpaceCritical(metrics, job.Title);
        }
        catch (Exception ex) when (job.Cts?.IsCancellationRequested == true ||
                                   job.IsUserPaused || job.IsStopped ||
                                   ex is OperationCanceledException ||
                                   (ex is AggregateException agg && agg.Flatten().InnerExceptions.All(e => e is OperationCanceledException)))
        {
            job.BytesPerSecond = 0;
            if (!job.IsUserPaused && !job.IsStopped && (IsJobBlockedBySchedule(job) || job.State == FirmwareJobState.WaitingSchedule))
            {
                job.State = FirmwareJobState.WaitingSchedule;
                job.StatusText = string.Format(Loc.Get("L.Firmware.Job.Scheduled"), ScheduleStartHour, ScheduleEndHour);
                AddActivityLog("🗓️", $"{job.Title} — {job.StatusText}", "Download");
                if (_jobOperations.Remove(job, out var op))
                {
                    op.Finish(OperationState.Cancelled, job.StatusText);
                }
            }
            else
            {
                job.State = FirmwareJobState.Paused;
                job.StatusText = Loc.Get("L.Firmware.Paused");
                if (!job.IsStopped)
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
            if (_runningJobs.TryGetValue(job, out var current) && ReferenceEquals(current, tcs.Task))
            {
                _runningJobs.Remove(job);
            }
            RecomputeAggregate();
            RefreshDiskSpaceMetrics(notifyTransitions: false);
            if (!IsServicePaused && !job.IsStopped)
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
        var job = new FirmwareDownloadJob(device, firmware, pending.DestinationPath, j => PauseJob(j), j => ResumeJob(j, isManual: true), StopJob, isSingleDownload: false, MoveJobUp, MoveJobDown)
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

        if (IsJobBlockedBySchedule(job))
        {
            job.State = FirmwareJobState.WaitingSchedule;
            job.StatusText = string.Format(Loc.Get("L.Firmware.Job.Scheduled"), ScheduleStartHour, ScheduleEndHour);
            RecomputeAggregate();
            return;
        }

        if (IsServicePaused || (IsSequentialDownload && Jobs.Any(j => j != job && j.IsNetworkDownloading)))
        {
            job.State = FirmwareJobState.Queued;
            job.StatusText = Loc.Get("L.Firmware.Job.Queued");
            RecomputeAggregate();
            return;
        }

        await RunJobAsync(job);
    }

    public void LoadPersistedJobs()
    {
        _isLoadingJobs = true;
        try
        {
            var loaded = new List<PersistedFirmwareJob>();
            lock (_jobsFileLock)
            {
                if (File.Exists(_jobsPath))
                {
                    var json = File.ReadAllText(_jobsPath);
                    var list = System.Text.Json.JsonSerializer.Deserialize<List<PersistedFirmwareJob>>(json);
                    if (list is not null) loaded.AddRange(list);
                }
            }

            var pendingOnDisk = _downloads.FindPendingDownloads(DestinationFolder);
            foreach (var p in pendingOnDisk)
            {
                if (loaded.All(l => !string.Equals(l.DestinationPath, p.DestinationPath, StringComparison.OrdinalIgnoreCase)))
                {
                    // Preserve conservative flags for orphaned .download.json recovery:
                    // keep paused if global service is paused, and never pretend it's a Single Download.
                    loaded.Add(new PersistedFirmwareJob
                    {
                        DeviceName = p.FileName,
                        DeviceIdentifier = "",
                        FirmwareVersion = p.FileName,
                        BuildId = "",
                        Url = p.Url,
                        Sha1 = p.Sha1 ?? "",
                        DestinationPath = p.DestinationPath,
                        IsSingleDownload = false,
                        Downloaded = p.Downloaded,
                        Total = p.Total,
                        State = (int)(IsServicePaused ? FirmwareJobState.Paused : FirmwareJobState.Queued),
                        IsUserPaused = IsServicePaused,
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

                long fileLen = 0;
                var fileExists = File.Exists(item.DestinationPath);
                if (fileExists)
                {
                    try { fileLen = new FileInfo(item.DestinationPath).Length; } catch { }
                }
                var isDone = IsPersistedJobCompleteOnDisk(fileExists, fileLen, item.Total, item.State);
                var effectiveTotal = item.Total > 0 ? item.Total : (isDone ? fileLen : 0);
                var effectiveDownloaded = isDone ? effectiveTotal : item.Downloaded;
                var wasUserPaused = item.IsUserPaused || item.State == (int)FirmwareJobState.Paused;
                var initialState = isDone
                    ? FirmwareJobState.Done
                    : (!item.IsSingleDownload && !wasUserPaused && IsBlockedBySchedule()
                        ? FirmwareJobState.WaitingSchedule
                        : FirmwareJobState.Paused);
                var initialStatus = initialState switch
                {
                    FirmwareJobState.Done => Loc.Get("L.Firmware.Done"),
                    FirmwareJobState.WaitingSchedule => string.Format(Loc.Get("L.Firmware.Job.Scheduled"), ScheduleStartHour, ScheduleEndHour),
                    _ => Loc.Get("L.Firmware.Paused")
                };

                var job = new FirmwareDownloadJob(device, release, item.DestinationPath, j => PauseJob(j), j => ResumeJob(j, isManual: true), StopJob, item.IsSingleDownload, MoveJobUp, MoveJobDown)
                {
                    Downloaded = effectiveDownloaded,
                    Total = effectiveTotal,
                    Progress = isDone ? 100 : (effectiveTotal > 0 ? Math.Clamp(effectiveDownloaded * 100d / effectiveTotal, 0, 100) : 0),
                    State = initialState,
                    StatusText = initialStatus,
                    IsUserPaused = wasUserPaused,
                };
                if (string.IsNullOrWhiteSpace(item.DeviceIdentifier) && !isDone)
                    job.Subtitle = Loc.Get("L.Firmware.Job.Recovered");

                Jobs.Add(job);
            }
            RecomputeAggregate();
            if (IsAutoResumePendingEnabled && !IsServicePaused)
            {
                // Never auto-resume jobs explicitly paused by the user, and respect schedule for non-single jobs!
                var resumable = Jobs.Where(j =>
                    !j.IsFinished && !j.IsUserPaused && !j.IsStopped
                    && (j.State == FirmwareJobState.Paused || j.State == FirmwareJobState.Queued)
                    && !IsJobBlockedBySchedule(j)).ToList();
                foreach (var job in resumable)
                {
                    ResumeJob(job, isManual: false);
                    AddActivityLog("▶️", string.Format(Loc.Get("L.Firmware.Log.PendingResumed"), job.Title), "Download");
                }
            }
        }
        catch { }
        finally
        {
            _isLoadingJobs = false;
        }
    }

    public void SavePersistedJobs()
    {
        if (_isLoadingJobs) return;
        try
        {
            var list = Jobs.Where(j => !j.IsStopped).Select(j => new PersistedFirmwareJob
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
                State = (int)j.State,
                IsUserPaused = j.IsUserPaused,
            }).ToList();

            var json = System.Text.Json.JsonSerializer.Serialize(list, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            lock (_jobsFileLock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_jobsPath)!);
                var tmp = _jobsPath + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, _jobsPath, overwrite: true);
            }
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
        var allFinishedNow = false;
        if (active == 0 && !Jobs.Any(j => j.State == FirmwareJobState.Queued))
        {
            IsWorkflowActive = false;
            // Only clear IsServicePaused automatically when every job in the queue is finished;
            // keep it true when jobs are Paused/WaitingSchedule/Failed so auto-update never overrides Pause All.
            if (Jobs.Count > 0 && Jobs.All(j => j.IsFinished))
            {
                if (finished > _previousFinishedCount || _previousActiveCount > 0)
                    allFinishedNow = true;
                IsServicePaused = false;
            }
        }
        OnPropertyChanged(nameof(ActiveJob));
        OnPropertyChanged(nameof(ServiceStatusBadgeText));
        OnPropertyChanged(nameof(IsServiceActive));
        OnPropertyChanged(nameof(HasJobs));
        OnPropertyChanged(nameof(HasActiveJobs));
        OnPropertyChanged(nameof(HasResumableJobs));
        OnPropertyChanged(nameof(HasFinishedJobs));
        OnPropertyChanged(nameof(QueueCompletionBadgeText));
        OnPropertyChanged(nameof(AllJobsDone));
        OnPropertyChanged(nameof(IsResumeServiceBlockedBySchedule));
        OnPropertyChanged(nameof(ServicePauseResumeToolTip));
        NotifyWorkflowStateChanged();
        ResumeAllCommand.NotifyCanExecuteChanged();
        UpdateDeviceDownloads();

        if (allFinishedNow)
        {
            var msg = Loc.Get("L.Firmware.Status.AllDownloadedAndCurrent");
            StatusText = msg;
            AddActivityLog("✅", msg, "Download");
        }

        if (_previousActiveCount > 0 && active == 0 && finished > _previousFinishedCount && IsAutoCheckEnabled && !IsChecking && !IsServicePaused && !IsBlockedBySchedule())
        {
            _ = CheckAllDevicesCoreAsync(preserveCompletionStatus: allFinishedNow);
        }
        _previousActiveCount = active;
        _previousFinishedCount = finished;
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

    private void RestoreMyDevices(bool saveIfChanged = true)
    {
        var selectedId = SelectedDevice?.Identifier;
        var changed = false;
        MyDevices.Clear();
        foreach (var subscription in _settings.Current.FirmwareSubscriptions)
        {
            var device = _allDevices.FirstOrDefault(d => d.Identifier == subscription.Identifier) ?? new FirmwareDevice
            {
                Identifier = subscription.Identifier,
                Name = string.IsNullOrWhiteSpace(subscription.DeviceName) ? subscription.Identifier : subscription.DeviceName,
            };
            if (!string.Equals(subscription.DeviceName, device.Name, StringComparison.Ordinal))
            {
                subscription.DeviceName = device.Name;
                changed = true;
            }
            MyDevices.Add(device);
        }
        if (saveIfChanged || changed)
        {
            _settings.Save();
        }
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
        _settings.Current.FirmwareDownloadThreads = Math.Clamp(SegmentCount, 1, 16);
        var totalMinutes = AutoCheckIntervalIsMinutes
            ? AutoCheckIntervalValue
            : AutoCheckIntervalValue * 60;
        _settings.Current.FirmwareCheckIntervalMinutes = Math.Clamp(totalMinutes, 1, 168 * 60);
        _settings.Current.FirmwareCheckIntervalIsMinutes = AutoCheckIntervalIsMinutes;
        _settings.Current.FirmwareAutoCheckEnabled = IsAutoCheckEnabled;
        _settings.Current.FirmwareVerifyHash = VerifyHash;
        _settings.Current.FirmwareDownloadSequential = IsSequentialDownload;
        _settings.Current.FirmwareScheduleEnabled = IsScheduleEnabled;
        _settings.Current.FirmwareScheduleStartHour = Math.Clamp(ScheduleStartHour, 0, 23);
        _settings.Current.FirmwareScheduleEndHour = Math.Clamp(ScheduleEndHour, 0, 23);
        _settings.Current.FirmwareAutoStartOnLaunch = IsAutoStartOnLaunchEnabled;
        _settings.Current.FirmwareAutoDeleteObsolete = IsAutoDeleteObsoleteEnabled;
        _settings.Current.FirmwareAutoResumePending = IsAutoResumePendingEnabled;
        _settings.Current.FirmwareAutoDismissHistory = IsAutoDismissHistoryEnabled;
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
        if (IsAutoDeleteObsoleteEnabled
            && !string.IsNullOrWhiteSpace(oldPath)
            && !string.Equals(oldPath, path, StringComparison.OrdinalIgnoreCase)
            && !Jobs.Any(j => !j.IsStopped && string.Equals(j.DestinationPath, oldPath, StringComparison.OrdinalIgnoreCase))
            && File.Exists(oldPath))
        {
            try { File.Delete(oldPath); } catch { }
        }
        RefreshDiskSpaceMetrics(notifyTransitions: false);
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

            // Check against latest signed cached build so an outdated file is not shown as fully up-to-date.
            var cachedLatest = _catalog.GetCachedDevice(dev.Identifier)?.Firmwares
                .Where(f => f.Signed)
                .OrderByDescending(f => f.ReleaseDate ?? f.UploadDate ?? DateTime.MinValue)
                .ThenByDescending(f => FirmwareDownloadService.ParseComparableVersion(f.Version))
                .FirstOrDefault();

            var localFile = FindLatestLocalFirmwareFile(dev, sub);
            var hasValidLatestFile = cachedLatest is not null
                && !string.IsNullOrWhiteSpace(localFile)
                && File.Exists(localFile)
                && cachedLatest.FileSize > 0
                && new FileInfo(localFile).Length == cachedLatest.FileSize;

            if (hasValidLatestFile || (cachedLatest is not null && !string.IsNullOrWhiteSpace(sub?.LastBuildId)
                                       && string.Equals(sub.LastBuildId, cachedLatest.BuildId, StringComparison.OrdinalIgnoreCase)
                                       && !string.IsNullOrWhiteSpace(sub.LastFilePath) && File.Exists(sub.LastFilePath)))
            {
                dev.HasDownloadedFirmware = true;
                var when = sub?.LastDownloadUtc?.ToLocalTime()
                           ?? (!string.IsNullOrWhiteSpace(localFile) ? File.GetLastWriteTime(localFile) : DateTime.Now);
                dev.LastDownloadText = string.Format(Loc.Get("L.Firmware.DeviceLastDownloaded"), when.ToString("dd.MM.yyyy HH:mm"));
            }
            else if (cachedLatest is not null && sub?.LastDownloadUtc is not null)
            {
                // An older build was downloaded previously, but a newer signed build is available.
                dev.HasDownloadedFirmware = false;
                dev.LastDownloadText = string.Format(Loc.Get("L.Firmware.DeviceUpdateAvailable"), cachedLatest.Version);
            }
            else if (sub?.LastDownloadUtc is not null)
            {
                dev.HasDownloadedFirmware = true;
                dev.LastDownloadText = string.Format(Loc.Get("L.Firmware.DeviceLastDownloaded"), sub.LastDownloadUtc.Value.ToLocalTime().ToString("dd.MM.yyyy HH:mm"));
            }
            else if (localFile is not null)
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
                        return FirmwareDownloadService.IsFileForDevice(name, dev.Name)
                               || (!string.IsNullOrEmpty(dev.Identifier) && name.Contains(dev.Identifier, StringComparison.OrdinalIgnoreCase));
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
