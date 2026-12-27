using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IPAStudio.App.Services;
using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Localization;
using IPAStudio.Core.Models;
using IPAStudio.Core.Services;

namespace IPAStudio.App.ViewModels;

/// <summary>
/// One catalog app offered as a manual replacement for a queue item that Apple's
/// server refused to download.
/// </summary>
public sealed class QueueCatalogOptionViewModel
{
    public QueueCatalogOptionViewModel(AppEntry entry, IRelayCommand pickCommand)
    {
        Entry = entry;
        PickCommand = pickCommand;
    }

    public AppEntry Entry { get; }
    public IRelayCommand PickCommand { get; }
    public string Name => Entry.Name;
    public string Details => Entry.AppStoreId.ToString();
}

/// <summary>Observable wrapper around a <see cref="QueueItem"/> for the queue page.</summary>
public sealed partial class QueueItemViewModel : ObservableObject
{
    private readonly CatalogService? _catalog;
    private readonly Func<QueueItemViewModel, AppEntry, Task>? _onPickReplacement;
    private IReadOnlyList<AppEntry>? _allCatalogEntries;
    private bool _suggestionsLoaded;

    public QueueItem Item { get; }

    [ObservableProperty]
    private QueueStage _stage;

    [ObservableProperty]
    private double _stageProgress;

    [ObservableProperty]
    private string _statusDetail = "";

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private string _speedText = "";

    [ObservableProperty]
    private bool _isCatalogPickerOpen;

    [ObservableProperty]
    private string _catalogSearchText = "";

    public ObservableCollection<QueueCatalogOptionViewModel> CatalogSuggestions { get; } = new();
    public ObservableCollection<QueueCatalogOptionViewModel> CatalogSearchResults { get; } = new();
    public bool HasNoCatalogSearchResults => IsCatalogPickerOpen && CatalogSearchResults.Count == 0;

    public string Name => Item.App.Name;
    public string? CachedIconPath => Item.App.CachedIconPath;

    public bool IsActive => Stage is QueueStage.Checking or QueueStage.Licensing
        or QueueStage.Downloading or QueueStage.Installing;

    /// <summary>
    /// Show a moving (indeterminate) bar for stages where no measurable progress exists.
    /// Checking and Licensing are always indeterminate.
    /// Downloading switches to determinate as soon as a real percentage exists, so the
    /// bar starts filling immediately; it stays/returns to indeterminate whenever the
    /// percentage is unknowable — the handshake, the finalizing (repackaging) tail, and
    /// transfers where the total size could never be determined — so the user always
    /// sees motion instead of a bar frozen at 0% or ~99%.
    /// Installing always uses a determinate bar (starts at >=3%).
    /// </summary>
    public bool IsIndeterminate => Stage switch
    {
        QueueStage.Checking or QueueStage.Licensing => true,
        // Connecting = the Apple handshake, before any byte exists. Finalizing =
        // repackaging, where the byte count no longer moves. Both are genuinely
        // unmeasurable, so the bar animates.
        //
        // StageProgress <= 0 is the third unmeasurable case: bytes ARE moving, but
        // no percentage exists because neither the total size nor a reported percent
        // could be obtained (an app delisted from the App Store has no iTunes
        // catalog entry, and ipatool's own progress bar is not always parseable).
        // Without this the bar sat frozen at 0% for the entire transfer, which reads
        // as "stuck" even while the byte counter beside it kept climbing.
        QueueStage.Downloading =>
            Item.IsConnecting || Item.IsFinalizing || Item.StageProgress <= 0,
        _ => false,
    };
    public bool IsDone => Stage == QueueStage.Done;
    public bool IsFailed => Stage is QueueStage.Failed or QueueStage.Cancelled;
    public bool IsPending => Stage == QueueStage.Pending;
    public bool CanOfferCatalogReplacement => Stage == QueueStage.Failed && !Item.IsDirectIpaInstall && _catalog is not null;
    public bool HasCatalogSuggestions => CanOfferCatalogReplacement && CatalogSuggestions.Count > 0;

    public QueueItemViewModel(
        QueueItem item,
        CatalogService? catalog = null,
        Func<QueueItemViewModel, AppEntry, Task>? onPickReplacement = null)
    {
        Item = item;
        _catalog = catalog;
        _onPickReplacement = onPickReplacement;
        Sync();
    }

    public void Sync()
    {
        Stage = Item.Stage;
        StageProgress = Item.StageProgress;
        StatusDetail = Item.StatusDetail;
        ErrorMessage = Item.ErrorMessage;

        // Speed is only meaningful while bytes are actually moving. During the
        // handshake and the repackaging tail it is deliberately blank rather than a
        // stale figure left over from the last transferring frame.
        SpeedText = Item.Stage == QueueStage.Downloading
                    && !Item.IsConnecting
                    && !Item.IsFinalizing
                    && Item.DownloadSpeedBps > 0
            ? FormatSpeed(Item.DownloadSpeedBps)
            : "";

        if (Stage != QueueStage.Failed)
        {
            _suggestionsLoaded = false;
            IsCatalogPickerOpen = false;
            if (CatalogSuggestions.Count > 0) CatalogSuggestions.Clear();
        }
        else if (CanOfferCatalogReplacement && !_suggestionsLoaded)
        {
            _suggestionsLoaded = true;
            PopulateCatalogSuggestions();
        }

        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(CachedIconPath));
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(IsIndeterminate));
        OnPropertyChanged(nameof(IsDone));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(IsPending));
        OnPropertyChanged(nameof(CanOfferCatalogReplacement));
        OnPropertyChanged(nameof(HasCatalogSuggestions));
    }

    private void PopulateCatalogSuggestions()
    {
        CatalogSuggestions.Clear();
        if (_catalog is null || _onPickReplacement is null) return;

        var candidates = _catalog.FindLocalCandidatesByName(Item.App.Name, limit: 6);
        foreach (var entry in candidates)
        {
            var captured = entry;
            CatalogSuggestions.Add(new QueueCatalogOptionViewModel(
                captured,
                new AsyncRelayCommand(() => _onPickReplacement(this, captured))));
        }
        OnPropertyChanged(nameof(HasCatalogSuggestions));
    }

    public void ToggleCatalogPicker()
    {
        IsCatalogPickerOpen = !IsCatalogPickerOpen;
        if (IsCatalogPickerOpen)
        {
            if (string.IsNullOrWhiteSpace(CatalogSearchText))
                CatalogSearchText = "";
            RefreshCatalogSearch();
        }
        OnPropertyChanged(nameof(HasNoCatalogSearchResults));
    }

    partial void OnCatalogSearchTextChanged(string value) => RefreshCatalogSearch();

    private void RefreshCatalogSearch()
    {
        CatalogSearchResults.Clear();
        if (_catalog is null || _onPickReplacement is null || !IsCatalogPickerOpen)
        {
            OnPropertyChanged(nameof(HasNoCatalogSearchResults));
            return;
        }

        if (_allCatalogEntries is null)
        {
            _allCatalogEntries = _catalog.LoadCatalog();
            _catalog.AttachCachedIcons(_allCatalogEntries);
            _ = _catalog.ApplyCachedMetadataAsync(_allCatalogEntries);
        }

        var needle = CatalogSearchText.Trim();

        var matches = needle.Length == 0
            ? _allCatalogEntries.Take(25)
            : _allCatalogEntries
                .Where(e =>
                    e.Name.Contains(needle, StringComparison.CurrentCultureIgnoreCase) ||
                    e.AppStoreId.ToString().Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrWhiteSpace(e.BundleId) &&
                     e.BundleId.Contains(needle, StringComparison.OrdinalIgnoreCase)))
                .Take(30);

        foreach (var entry in matches)
        {
            var captured = entry;
            CatalogSearchResults.Add(new QueueCatalogOptionViewModel(
                captured,
                new AsyncRelayCommand(() => _onPickReplacement(this, captured))));
        }

        OnPropertyChanged(nameof(HasNoCatalogSearchResults));
    }

    private static string FormatSpeed(double bps)
    {
        static string Fmt(double bytes) => bytes switch
        {
            >= 1 << 30 => $"{bytes / (1 << 30):0.0} GB",
            >= 1 << 20 => $"{bytes / (1 << 20):0.0} MB",
            >= 1 << 10 => $"{bytes / (1 << 10):0.0} KB",
            _ => $"{bytes:0} B",
        };
        return $"{Fmt(bps)}{Loc.Get("L.Unit.PerSecond")}";
    }
}

/// <summary>
/// Live install queue: overall progress, per-item stage pipeline with animated
/// progress, cancel and per-item retry.
/// </summary>
public sealed partial class QueueViewModel : ObservableObject, IPageAware
{
    private readonly AuthService _auth;
    private readonly OperationService _operations;
    private readonly StatisticsService _stats;
    private readonly CatalogService _catalog;
    private INavigator? _navigator;

    /// <summary>
    /// The queue being shown. Attached per operation rather than injected, because a queue
    /// is now created per operation: injecting one would pin this page to a single queue and
    /// make it impossible to look at a second operation.
    /// </summary>
    private QueueService? _queue;

    /// <summary>The operation this page is currently showing, if any.</summary>
    private Operation? _operation;

    public ObservableCollection<QueueItemViewModel> Items { get; } = new();

    [ObservableProperty]
    private double _overallProgress;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFinished))]
    [NotifyPropertyChangedFor(nameof(CanMinimize))]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    [NotifyCanExecuteChangedFor(nameof(BackToAppsCommand))]
    // "Finish" is BackToDevices, and it is gated on !IsRunning just like Back. Without this it
    // was never told the run had ended: the button appeared when the queue finished but kept the
    // CanExecute answer from while work was still going, so clicking it did nothing.
    [NotifyCanExecuteChangedFor(nameof(BackToDevicesCommand))]
    private bool _isRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressCounterText))]
    private int _doneCount;

    [ObservableProperty]
    private int _failedCount;

    [ObservableProperty]
    private string _deviceName = "";

    /// <summary>Set when the session expires mid-queue; the view shows a "sign in again" banner.</summary>
    [ObservableProperty]
    private bool _sessionExpired;

    public bool IsFinished => !IsRunning && Items.Count > 0;
    public int TotalCount => Items.Count;
    public bool HasCounter => Items.Count > 0;
    public string ProgressCounterText => $"{DoneCount}/{Items.Count}";

    [ObservableProperty]
    private bool _showBatchTimer;

    [ObservableProperty]
    private string _batchElapsedText = "00:00";

    /// <summary>Formats elapsed time as mm:ss, or h:mm:ss when over an hour.</summary>
    public static string FormatElapsed(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        return elapsed.TotalHours >= 1
            ? $"{(int)elapsed.TotalHours}:{elapsed.Minutes:D2}:{elapsed.Seconds:D2}"
            : $"{elapsed.Minutes:D2}:{elapsed.Seconds:D2}";
    }

    private void UpdateBatchTimer()
    {
        var isDirect = _queue?.IsDirectIpaBatch == true;
        ShowBatchTimer = isDirect;
        if (isDirect && _queue is not null)
            BatchElapsedText = FormatElapsed(_queue.Elapsed);
    }

    public QueueViewModel(
        AuthService auth,
        OperationService operations,
        StatisticsService stats,
        CatalogService catalog)
    {
        _auth = auth;
        _operations = operations;
        _stats = stats;
        _catalog = catalog;
    }

    /// <summary>
    /// Points the page at an operation's queue. Detaches the previous one first, so the
    /// handlers of an operation left running in the background do not keep writing into
    /// the page while a different operation is on screen.
    /// </summary>
    public void Attach(Operation operation)
    {
        if (ReferenceEquals(_operation, operation)) return;

        Detach();

        _operation = operation;
        _queue = operation.Queue;
        if (_queue is null) return;

        _queue.ItemChanged += OnItemChanged;
        _queue.QueueCompleted += OnQueueCompleted;
        _queue.SessionExpired += OnSessionExpired;

        SessionExpired = false;
        Rebuild();
        StartFlushing();
    }

    /// <summary>
    /// Unsubscribes from the attached queue. Not unsubscribing is the leak that matters
    /// here: a minimised operation runs for minutes, and every event would still fire into
    /// a page showing something else.
    /// </summary>
    public void Detach()
    {
        if (_queue is null) return;

        _queue.ItemChanged -= OnItemChanged;
        _queue.QueueCompleted -= OnQueueCompleted;
        _queue.SessionExpired -= OnSessionExpired;

        // The timer belongs to the attached queue: left running while the page shows nothing
        // it would tick forever, and its pending set would refer to a queue nobody displays.
        StopFlushing();
        lock (_dirtyLock) _dirty.Clear();

        _queue = null;
        _operation = null;
    }

    private void Rebuild()
    {
        Items.Clear();
        _rows.Clear();
        if (_queue is null) return;

        foreach (var item in _queue.Items)
        {
            var row = new QueueItemViewModel(item, _catalog, PickCatalogReplacementAsync);
            Items.Add(row);
            _rows[item] = row;
        }

        DeviceName = _queue.Items.FirstOrDefault()?.TargetDevice.Name ?? "";
        IsRunning = _queue.IsRunning;
        RecountAndProgress();
        UpdateBatchTimer();
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(HasCounter));
        OnPropertyChanged(nameof(ProgressCounterText));
    }

    public void OnNavigatedTo(INavigator navigator)
    {
        _navigator = navigator;

        if (_queue is null) return;

        Rebuild();

        // Returning to an operation already on screen skips Attach (same instance), so the
        // tick has to be (re)started here too or the rows would sit still.
        StartFlushing();

        if (!_queue.IsRunning && Items.Any(i => i.IsPending))
        {
            IsRunning = true;
            _ = RunAsync();
        }
    }

    /// <summary>
    /// Runs the queue and settles the operation afterwards.
    ///
    /// The operation has to be finished here rather than in QueueCompleted, because a
    /// minimised operation may complete while this page is detached and showing something
    /// else — in which case the completion event never reaches the page at all.
    /// </summary>
    private async Task RunAsync()
    {
        var queue = _queue;
        var operation = _operation;
        if (queue is null) return;

        try
        {
            await queue.RunAsync();

            int succeeded = 0;
            int failed = 0;
            foreach (var item in queue.Items)
            {
                if (item.Stage is QueueStage.Done)
                {
                    succeeded++;
                    string method = operation?.Kind == OperationKind.Transfer
                        ? "Transfer"
                        : (item.IsDirectIpaInstall ? "File" : "Catalog");
                    _stats.RecordAppInstall(
                        item.App.Name,
                        item.App.BundleId ?? "",
                        item.App.LatestVersion ?? "",
                        item.TargetDevice.Name,
                        item.TargetDevice.Udid,
                        method,
                        succeeded: true);
                }
                else if (item.Stage is QueueStage.Failed)
                {
                    failed++;
                    string method = operation?.Kind == OperationKind.Transfer
                        ? "Transfer"
                        : (item.IsDirectIpaInstall ? "File" : "Catalog");
                    _stats.RecordAppInstall(
                        item.App.Name,
                        item.App.BundleId ?? "",
                        item.App.LatestVersion ?? "",
                        item.TargetDevice.Name,
                        item.TargetDevice.Udid,
                        method,
                        succeeded: false);
                }
            }

            // Record grouped per-device install summary for the device passport timeline
            foreach (var group in queue.Items.GroupBy(i => i.TargetDevice.Udid))
            {
                var dev = group.First().TargetDevice;
                var okApps = group
                    .Where(i => i.Stage is QueueStage.Done)
                    .Select(i => string.IsNullOrWhiteSpace(i.App.LatestVersion) ? i.App.Name : $"{i.App.Name} {i.App.LatestVersion}")
                    .ToList();
                var errApps = group
                    .Where(i => i.Stage is QueueStage.Failed)
                    .Select(i => i.App.Name)
                    .ToList();

                if (okApps.Count > 0)
                {
                    var verb = operation?.Kind == OperationKind.Transfer ? "Перенесены приложения" : "Установлены приложения";
                    _stats.RecordDeviceAction(
                        dev.Udid,
                        dev.Model,
                        "Install",
                        $"{verb} ({okApps.Count} шт.)",
                        string.Join(", ", okApps.Take(5)),
                        okApps,
                        succeeded: true);
                }

                if (errApps.Count > 0)
                {
                    _stats.RecordDeviceAction(
                        dev.Udid,
                        dev.Model,
                        "Install",
                        $"Ошибки установки ({errApps.Count} шт.)",
                        string.Join(", ", errApps.Take(5)),
                        errApps,
                        succeeded: false);
                }
            }

            var finishText = BuildFinishText(queue, operation, succeeded, failed);

            operation?.Finish(
                failed > 0 ? OperationState.Failed : OperationState.Done,
                finishText);
        }
        catch (OperationCanceledException)
        {
            operation?.Finish(OperationState.Cancelled);
        }
        catch (Exception ex)
        {
            operation?.Finish(OperationState.Failed, ex.Message);
        }
    }

    /// <summary>
    /// Items whose state changed since the last repaint, waiting to be pushed into the UI.
    ///
    /// A set, so a hundred progress ticks on one app collapse into a single refresh of that row.
    /// </summary>
    private readonly HashSet<QueueItem> _dirty = new();

    /// <summary>Guards <see cref="_dirty"/>: install progress arrives on many threads at once.</summary>
    private readonly object _dirtyLock = new();

    /// <summary>
    /// Pushes accumulated changes to the UI a few times a second.
    ///
    /// This exists because the obvious approach — marshalling every progress event with
    /// BeginInvoke as it arrived — is what froze the window during parallel installs.
    /// Those callbacks queue at Normal priority, which outranks Render, so with several
    /// installs each reporting percentages the dispatcher never got idle enough to paint:
    /// the window stopped redrawing entirely while the installs themselves, running on
    /// background threads, carried on and finished. Hence a fixed, slow tick instead of a
    /// callback per event.
    /// </summary>
    private DispatcherTimer? _flushTimer;

    /// <summary>Row lookup by queue item, so a flush does not scan the list per item.</summary>
    private readonly Dictionary<QueueItem, QueueItemViewModel> _rows = new();

    /// <summary>Four repaints a second: smooth to the eye, negligible to the dispatcher.</summary>
    private static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(250);

    private void OnItemChanged(object? sender, QueueItem item)
    {
        // Hot-path progress ticks are throttled through the dirty set and timer.
        lock (_dirtyLock) _dirty.Add(item);

        // Stage transitions (Installing, Done, Failed, Cancelled) are low-frequency, high-importance events.
        // Flush immediately on the UI thread so the screen updates instantly when state changes.
        if (item.Stage is QueueStage.Installing or QueueStage.Done or QueueStage.Failed or QueueStage.Cancelled)
        {
            try
            {
                Application.Current?.Dispatcher.BeginInvoke(Flush, DispatcherPriority.Normal);
            }
            catch { /* dispatcher shutting down */ }
        }
    }

    /// <summary>Starts the repaint tick. Must be called on the UI thread.</summary>
    private void StartFlushing()
    {
        if (_flushTimer is not null) return;

        // Normal priority so updates reliably tick without being starved by background rendering or animations.
        _flushTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = FlushInterval };
        _flushTimer.Tick += (_, _) => Flush();
        _flushTimer.Start();
    }

    private void StopFlushing()
    {
        _flushTimer?.Stop();
        _flushTimer = null;
    }

    /// <summary>Applies pending changes to the visible rows and ticks the direct IPA batch timer.</summary>
    private void Flush()
    {
        try
        {
            if (IsRunning && ShowBatchTimer && _queue is not null)
                BatchElapsedText = FormatElapsed(_queue.Elapsed);

            QueueItem[] pending;
            lock (_dirtyLock)
            {
                if (_dirty.Count == 0) return;

                pending = _dirty.ToArray();
                _dirty.Clear();
            }

            foreach (var item in pending)
            {
                if (_rows.TryGetValue(item, out var row)) row.Sync();
            }

            RecountAndProgress();
        }
        catch (Exception ex)
        {
            AppLog.Error("QueueViewModel.Flush error", ex);
        }
    }

    private void OnQueueCompleted(object? sender, EventArgs e)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            IsRunning = false;

            // Flush by hand and sync every row so the final completed state is immediately guaranteed.
            Flush();
            foreach (var row in Items)
            {
                row.Sync();
            }
            RecountAndProgress();
            UpdateBatchTimer();
            StopFlushing();
        });
    }

    private void OnSessionExpired(object? sender, EventArgs e)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            SessionExpired = true;
            IsRunning = false;

            // The banner tells the user to sign in again, so the dead account must go with it.
            // Left in place, the rest of the app still believes it is signed in and the sign-in
            // screen has nothing to do, which is how the banner ended up unactionable.
            _auth.InvalidateSession();
        });
    }

    private void RecountAndProgress()
    {
        if (_queue is null) return;

        OverallProgress = _queue.OverallProgress;
        DoneCount = Items.Count(i => i.IsDone);
        FailedCount = Items.Count(i => i.IsFailed);

        // The corner circle is fed by OperationService, which polls the queue directly.
        // Setting Operation.Progress from here as well left a minimised operation's ring
        // stuck, because this page unsubscribes the moment it is minimised.
    }

    private bool CanCancel() => IsRunning;

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel() => _queue?.Cancel();

    [RelayCommand]
    private void ToggleCatalogPicker(QueueItemViewModel? item)
    {
        item?.ToggleCatalogPicker();
    }

    private async Task PickCatalogReplacementAsync(QueueItemViewModel item, AppEntry chosen)
    {
        if (_queue is null) return;

        var replacement = new AppEntry
        {
            Name = chosen.Name,
            AppStoreId = chosen.AppStoreId,
            BundleId = chosen.BundleId,
            LatestVersion = chosen.LatestVersion,
            IconUrl = chosen.IconUrl,
            IconUrlLarge = chosen.IconUrlLarge,
            CachedIconPath = chosen.CachedIconPath,
            Developer = chosen.Developer,
            Category = chosen.Category,
            FileSizeBytes = chosen.FileSizeBytes,
            MinimumOsVersion = chosen.MinimumOsVersion,
        };
        _catalog.AttachCachedIcons(new[] { replacement });

        item.Item.App = replacement;
        item.IsCatalogPickerOpen = false;
        item.CatalogSuggestions.Clear();
        item.Sync();

        await RetryItemAsync(item);
    }

    private static string BuildFinishText(QueueService queue, Operation? operation, int succeeded, int failed)
    {
        var singleApp = queue.Items.FirstOrDefault(a => a.Stage is QueueStage.Done);
        var singleName = singleApp?.App.Name;

        if (operation?.Kind == OperationKind.Transfer)
        {
            return failed > 0
                ? string.Format(Loc.Get("L.Ops.Detail.TransferFailedCount"), succeeded, failed)
                : succeeded == 1
                    ? (!string.IsNullOrWhiteSpace(singleName)
                        ? string.Format(Loc.Get("L.Ops.Detail.TransferFinishedNamed"), singleName)
                        : Loc.Get("L.Ops.Detail.TransferFinishedSingle"))
                    : string.Format(Loc.Get("L.Ops.Detail.TransferFinishedCount"), succeeded);
        }

        return failed > 0
            ? string.Format(Loc.Get("L.Ops.Detail.InstallFailedCount"), succeeded, failed)
            : succeeded == 1
                ? (!string.IsNullOrWhiteSpace(singleName)
                    ? string.Format(Loc.Get("L.Ops.Detail.InstallFinishedNamed"), singleName)
                    : Loc.Get("L.Ops.Detail.InstallFinishedSingle"))
                : string.Format(Loc.Get("L.Ops.Detail.InstallFinishedCount"), succeeded);
    }

    [RelayCommand]
    private async Task RetryItemAsync(QueueItemViewModel item)
    {
        var queue = _queue;
        var operation = _operation;
        if (queue is null) return;

        var queueAlreadyIdle = !queue.IsRunning;
        if (queueAlreadyIdle)
            operation?.Reopen();

        IsRunning = true;
        StartFlushing();
        await queue.RetryAsync(item.Item);

        if (queueAlreadyIdle && item.Item.Stage is QueueStage.Done or QueueStage.Failed)
        {
            var succeeded = item.Item.Stage == QueueStage.Done;
            var method = operation?.Kind == OperationKind.Transfer
                ? "Transfer"
                : (item.Item.IsDirectIpaInstall ? "File" : "Catalog");
            _stats.RecordAppInstall(
                item.Item.App.Name,
                item.Item.App.BundleId ?? "",
                item.Item.App.LatestVersion ?? "",
                item.Item.TargetDevice.Name,
                item.Item.TargetDevice.Udid,
                method,
                succeeded: succeeded);
        }

        if (!queue.IsRunning && operation is { IsRunning: true })
        {
            var totalSucceeded = queue.Items.Count(i => i.Stage == QueueStage.Done);
            var totalFailed = queue.Items.Count(i => i.Stage == QueueStage.Failed);
            var anyCancelled = item.Item.Stage == QueueStage.Cancelled;

            if (anyCancelled && totalSucceeded == 0 && totalFailed == 0)
            {
                operation.Finish(OperationState.Cancelled);
            }
            else
            {
                var detail = BuildFinishText(queue, operation, totalSucceeded, totalFailed);
                operation.Finish(
                    totalFailed > 0 ? OperationState.Failed : OperationState.Done,
                    detail);
            }
        }
    }

    /// <summary>Whether the page can be left with the work still going.</summary>
    public bool CanMinimize => _operations.MultitaskingEnabled && IsRunning;

    /// <summary>
    /// Sends this operation to the background: the work keeps running, the page is left,
    /// and the operation stays reachable through the corner circle.
    /// </summary>
    [RelayCommand]
    private void Minimize()
    {
        if (_operation is null) return;

        _operations.RequestMinimize(_operation);
    }

    private bool CanGoBack() => !IsRunning;

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private void BackToApps()
    {
        if (_operation?.ReturnPage == Page.OnDevice && _operation.ReturnDevice is not null)
        {
            _navigator?.GoToOnDevice(_operation.ReturnDevice);
            return;
        }
        _navigator?.GoTo(Page.AppPicker);
    }

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private void BackToDevices() => _navigator?.GoTo(Page.Devices);

    [RelayCommand]
    private void SignInAgain()
    {
        // Reset the flag so the banner disappears if the user navigates back and re-enters the queue.
        SessionExpired = false;
        _navigator?.GoTo(Page.Login);
    }
}
