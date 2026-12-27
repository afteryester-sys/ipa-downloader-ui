using System.IO;
using System.Text.Json;
using IPAStudio.App.ViewModels;
using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Localization;
using IPAStudio.Core.Models;
using IPAStudio.Core.Services;

namespace IPAStudio.App.Services;

/// <summary>Periodically downloads the newest signed IPSW for subscribed devices.</summary>
public sealed class FirmwareAutoUpdateService : IDisposable
{
    private readonly SettingsService _settings;
    private readonly FirmwareCatalogService _catalog;
    private readonly FirmwareDownloadService _downloads;
    private readonly OperationService _operations;
    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private readonly object _stateLock = new();
    private System.Threading.Timer? _timer;
    private CancellationTokenSource _disposeCts = new();
    private CancellationTokenSource? _activeRunCts;
    private bool _lastAutoCheckEnabled;
    private int _lastIntervalMinutes;
    private bool _disposed;

    private static readonly string JobsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "IPAStudio", "firmware-jobs.json");

    /// <summary>
    /// When FirmwareViewModel is active, it attaches here so background checks go through the
    /// single unified queue (respecting pause state, schedule, sequential mode, disk guards, and per-device pruning).
    /// </summary>
    public Func<CancellationToken, Task>? ExternalCheckHandler { get; set; }

    /// <summary>
    /// Optional callback invoked for journal-worthy events so FirmwareViewModel can record
    /// background auto-update activity directly inside the Firmware Activity Log.
    /// </summary>
    public Action<string, string, string>? LogHandler { get; set; }

    private void LogActivity(string icon, string message, string category = "All")
    {
        try { LogHandler?.Invoke(icon, message, category); } catch { }
    }

    public FirmwareAutoUpdateService(SettingsService settings, FirmwareCatalogService catalog,
        FirmwareDownloadService downloads, OperationService operations)
    {
        _settings = settings;
        _catalog = catalog;
        _downloads = downloads;
        _operations = operations;
        _settings.Changed += OnSettingsChanged;
    }

    public void Start() => Schedule(runSoon: true, force: true);

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;

        // Immediately cancel any active standalone background download if auto-check was
        // disabled or the schedule window closed.
        if (!_settings.Current.FirmwareAutoCheckEnabled || !FirmwareDownloadService.IsWithinScheduleNow(_settings.Current))
        {
            CancelActiveRun();
        }

        Schedule(runSoon: false, force: false);
    }

    private void CancelActiveRun()
    {
        lock (_stateLock)
        {
            try { _activeRunCts?.Cancel(); } catch { }
        }
    }

    private int ComputeIntervalMinutes()
    {
        var minutes = _settings.Current.FirmwareCheckIntervalMinutes > 0
            ? _settings.Current.FirmwareCheckIntervalMinutes
            : Math.Clamp(_settings.Current.FirmwareCheckIntervalHours, 1, 168) * 60;
        return Math.Clamp(minutes, 1, 168 * 60);
    }

    private void Schedule(bool runSoon, bool force)
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            var enabled = _settings.Current.FirmwareAutoCheckEnabled;
            var minutes = ComputeIntervalMinutes();

            if (!force && enabled == _lastAutoCheckEnabled && minutes == _lastIntervalMinutes)
                return;

            _lastAutoCheckEnabled = enabled;
            _lastIntervalMinutes = minutes;

            _timer?.Dispose();
            _timer = null;
            if (!enabled) return;

            var interval = TimeSpan.FromMinutes(minutes);
            _timer = new System.Threading.Timer(async _ => await CheckAsync(), null,
                runSoon ? TimeSpan.FromMinutes(1) : interval, interval);
        }
    }

    private static HashSet<string> LoadUserPausedDestinations()
    {
        var paused = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(JobsPath)) return paused;
            var list = JsonSerializer.Deserialize<List<PersistedFirmwareJob>>(File.ReadAllText(JobsPath));
            if (list is null) return paused;
            foreach (var job in list)
            {
                if ((job.IsUserPaused || job.State == (int)FirmwareJobState.Paused)
                    && !string.IsNullOrWhiteSpace(job.DestinationPath))
                    paused.Add(job.DestinationPath);
            }
        }
        catch { }
        return paused;
    }

    private async Task CheckAsync()
    {
        if (_disposed || !_settings.Current.FirmwareAutoCheckEnabled) return;
        if (!FirmwareDownloadService.IsWithinScheduleNow(_settings.Current)) return;

        bool acquired = false;
        try { acquired = await _checkGate.WaitAsync(0); }
        catch (ObjectDisposedException) { return; }
        if (!acquired) return;

        CancellationTokenSource? runCts = null;
        try
        {
            lock (_stateLock)
            {
                if (_disposed) return;
                runCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                _activeRunCts = runCts;
            }
            var ct = runCts.Token;

            // If FirmwareViewModel is loaded, delegate exclusively to it so there is never
            // a competing background download fighting over the same .part/.download.json files.
            var external = ExternalCheckHandler;
            if (external is not null)
            {
                await external(ct);
                return;
            }

            var userPausedPaths = LoadUserPausedDestinations();
            var subscriptions = _settings.Current.FirmwareSubscriptions.ToList();
            bool anyCheckUpdated = false;
            foreach (var subscription in subscriptions)
            {
                if (ct.IsCancellationRequested) break;
                if (!_settings.Current.FirmwareAutoCheckEnabled) break;
                if (!FirmwareDownloadService.IsWithinScheduleNow(_settings.Current)) break;

                try
                {
                    var details = await _catalog.GetDeviceAsync(subscription.Identifier, ct);
                    subscription.LastCheckUtc = DateTimeOffset.UtcNow;
                    anyCheckUpdated = true;
                    var latest = details.Firmwares.Where(f => f.Signed)
                        .OrderByDescending(f => f.ReleaseDate ?? f.UploadDate)
                        .ThenByDescending(f => FirmwareDownloadService.ParseComparableVersion(f.Version))
                        .FirstOrDefault();
                    if (latest is null || latest.BuildId == subscription.LastBuildId) continue;

                    var device = new FirmwareDevice { Identifier = subscription.Identifier, Name = subscription.DeviceName };
                    var folder = string.IsNullOrWhiteSpace(_settings.Current.FirmwareFolder)
                        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "IPA Studio", "Firmwares")
                        : _settings.Current.FirmwareFolder;
                    var destPath = Path.Combine(folder, FirmwareDownloadService.BuildFileName(device.Name, latest.Version));

                    // Respect user-paused jobs persisted from the UI.
                    if (userPausedPaths.Contains(destPath)) continue;

                    // Pre-check disk space (accounting for reclaimable old files for THIS device only if enabled).
                    long reclaimable = 0;
                    if (_settings.Current.FirmwareAutoDeleteObsolete && Directory.Exists(folder))
                    {
                        foreach (var file in Directory.EnumerateFiles(folder, "*.ipsw"))
                        {
                            var name = Path.GetFileName(file);
                            if (FirmwareDownloadService.IsFileForDevice(name, device.Name)
                                && !string.Equals(file, destPath, StringComparison.OrdinalIgnoreCase))
                            {
                                try { reclaimable += new FileInfo(file).Length; } catch { }
                            }
                        }
                    }

                    var neededBytes = Math.Max(0, latest.FileSize - reclaimable);
                    var metrics = FirmwareDownloadService.GetDiskSpaceMetrics(folder, neededBytes);
                    if (metrics.IsAvailable && metrics.Level == DiskSpaceLevel.Critical)
                    {
                        AppLog.Warn($"Firmware auto-update stopped: insufficient disk space on {metrics.DriveName}.");
                        LogActivity("🛑", string.Format(Loc.Get("L.Firmware.Error.InsufficientDiskSpace"),
                            metrics.DriveName,
                            (Math.Max(0, metrics.AvailableBytes) / 1024d / 1024d / 1024d).ToString("F1"),
                            (neededBytes / 1024d / 1024d / 1024d).ToString("F1")), "Error");
                        break;
                    }

                    // Re-check schedule/enabled immediately before starting and pruning.
                    if (ct.IsCancellationRequested || !_settings.Current.FirmwareAutoCheckEnabled || !FirmwareDownloadService.IsWithinScheduleNow(_settings.Current))
                        break;

                    // Delete obsolete firmwares ONLY for this device right as its new download begins.
                    if (_settings.Current.FirmwareAutoDeleteObsolete)
                    {
                        _downloads.PruneObsoleteFirmwaresForDevice(folder, device, new[] { Path.GetFileName(destPath) }, out _);
                    }

                    var app = System.Windows.Application.Current;
                    if (app is null) break;

                    // The timer runs on a pool thread; ObservableCollection and bound
                    // operation properties must only be touched by the WPF dispatcher.
                    var op = await app.Dispatcher.InvokeAsync(() =>
                        _operations.Start(new Operation(OperationKind.Firmware, Page.Firmware,
                            Loc.Get("L.Firmware.Operation"), $"{device.Name} {latest.Version}")));
                    var reporter = new Progress<FirmwareDownloadProgress>(p =>
                        app.Dispatcher.BeginInvoke(() =>
                        {
                            op.Progress = p.Percent;
                            op.Detail = $"{p.Downloaded / 1024d / 1024d:F0} / {p.Total / 1024d / 1024d:F0} MB";
                        }));
                    try
                    {
                        LogActivity("⬇️", string.Format(Loc.Get("L.Firmware.Log.DownloadStarted"), $"{device.Name} {latest.Version}"), "Download");
                        var path = await _downloads.DownloadAsync(device, latest, folder,
                            Math.Clamp(_settings.Current.FirmwareDownloadThreads, 1, 16), reporter, ct,
                            verifyHash: _settings.Current.FirmwareVerifyHash);
                        var oldPath = subscription.LastFilePath;
                        subscription.LastBuildId = latest.BuildId;
                        subscription.LastFilePath = path;
                        subscription.LastDownloadUtc = DateTimeOffset.UtcNow;
                        _settings.Save();
                        if (_settings.Current.FirmwareAutoDeleteObsolete
                            && !string.IsNullOrWhiteSpace(oldPath)
                            && !string.Equals(oldPath, path, StringComparison.OrdinalIgnoreCase)
                            && File.Exists(oldPath))
                        {
                            try { File.Delete(oldPath); } catch { }
                        }
                        LogActivity("✅", string.Format(Loc.Get("L.Firmware.Log.DownloadFinished"), $"{device.Name} {latest.Version}"), "Download");
                        await app.Dispatcher.InvokeAsync(() =>
                            op.Finish(OperationState.Done, Loc.Get("L.Firmware.Done")));
                    }
                    catch (InsufficientDiskSpaceException dex)
                    {
                        AppLog.Warn($"Firmware auto-update stopped due to low disk space: {dex.Message}");
                        LogActivity("🛑", $"{device.Name} {latest.Version}: {dex.Message}", "Error");
                        await app.Dispatcher.InvokeAsync(() =>
                            op.Finish(OperationState.Failed, dex.Message));
                        break;
                    }
                    catch (OperationCanceledException)
                    {
                        LogActivity("⏸️", string.Format(Loc.Get("L.Firmware.Log.DownloadPaused"), $"{device.Name} {latest.Version}"), "Download");
                        await app.Dispatcher.InvokeAsync(() =>
                            op.Finish(OperationState.Cancelled, Loc.Get("L.Firmware.Paused")));
                        break;
                    }
                    catch (Exception ex)
                    {
                        LogActivity("❌", $"{device.Name} {latest.Version}: {ex.Message}", "Error");
                        await app.Dispatcher.InvokeAsync(() =>
                            op.Finish(OperationState.Failed, ex.Message));
                    }
                }
                catch (OperationCanceledException) { break; }
                catch { /* one unavailable model must not stop the remaining subscriptions */ }
            }

            if (anyCheckUpdated && !ct.IsCancellationRequested)
            {
                try { _settings.Save(); } catch { }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_activeRunCts, runCts)) _activeRunCts = null;
            }
            runCts?.Dispose();
            try { _checkGate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
            try { _activeRunCts?.Cancel(); } catch { }
            try { _disposeCts.Cancel(); } catch { }
        }
        _settings.Changed -= OnSettingsChanged;
        // Wait briefly for any in-flight check to exit before disposing sync primitives.
        try
        {
            if (_checkGate.Wait(TimeSpan.FromMilliseconds(500)))
            {
                _checkGate.Release();
                _disposeCts.Dispose();
                _checkGate.Dispose();
            }
        }
        catch { }
    }
}
