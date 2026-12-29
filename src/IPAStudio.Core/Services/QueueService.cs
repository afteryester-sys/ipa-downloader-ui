using System.IO;
using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Localization;
using IPAStudio.Core.Models;
using IPAStudio.Core.Tools;

namespace IPAStudio.Core.Services;

/// <summary>
/// Orchestrates the multi-app install pipeline:
///   Pending -> Checking (local IPA) -> Downloading -> [Licensing on demand] -> Installing -> Done/Failed
///
/// IMPORTANT (performance): the pipeline no longer probes the Apple ID license before
/// downloading. ipatool has no read-only "is it owned" query, so the old
/// CheckLicenseAsync call actually ran <c>purchase</c> — a full Apple authentication
/// handshake — and then <c>download --purchase</c> ran the very same handshake again.
/// Every app paid 2-3 handshakes (5-20 s of pure latency) before a single byte moved.
/// Now we go straight to <c>download --purchase</c>, which is idempotent and acquires
/// the license itself, and only fall back to an explicit purchase if the download
/// actually reports a licensing problem.
///
/// Downloads run in parallel (up to <see cref="MaxParallelDownloads"/>) with a small
/// stagger between starts; installs onto the device are serialized by
/// <see cref="InstallService"/>. Every state change raises <see cref="ItemChanged"/>
/// so the UI can animate stage transitions and progress.
/// </summary>
public sealed class QueueService
{
    /// <summary>
    /// Concurrent downloads.
    ///
    /// Raising this is the one lever that genuinely increases aggregate throughput.
    /// Apple's CDN shapes each individual connection, so a single stream frequently
    /// tops out well below the available line rate — a link that delivers 8 MB/s in
    /// total may give only 3 MB/s on one connection. Running several transfers at
    /// once recovers the difference.
    ///
    /// This is safe now only because the Apple authentication handshakes are
    /// serialized inside <see cref="DownloadService"/>: concurrency multiplies the
    /// byte streams without multiplying the auth load that Apple throttles on.
    ///
    /// Note this speeds up a *queue*, not a single app. One app still moves at
    /// single-stream speed.
    /// </summary>
    public int MaxParallelDownloads { get; set; } = 3;

    /// <summary>
    /// Delay inserted before each download start after the first, so the Apple
    /// authentication handshakes do not collide.
    /// </summary>
    private static readonly TimeSpan StartStagger = TimeSpan.FromSeconds(2);

    private readonly SemaphoreSlim _startGate = new(1, 1);
    private int _launched;

    private readonly DownloadService _download;
    private readonly InstallService _install;
    private readonly CatalogService _catalog;
    private readonly SettingsService _settings;
    private readonly AuthService _auth;
    private readonly DownloadThrottle _throttle;
    private readonly List<QueueItem> _items = new();
    private CancellationTokenSource? _cts;

    private readonly ToolLocator _tools;

    public QueueService(DownloadService download, InstallService install, CatalogService catalog,
        SettingsService settings, AuthService auth, DownloadThrottle throttle, ToolLocator tools)
    {
        _download = download;
        _install = install;
        _catalog = catalog;
        _settings = settings;
        _auth = auth;
        _throttle = throttle;
        _tools = tools;
    }

    public IReadOnlyList<QueueItem> Items
    {
        get { lock (_items) return _items.ToList(); }
    }

    public bool IsRunning { get; private set; }

    private readonly System.Diagnostics.Stopwatch _batchStopwatch = new();

    /// <summary>Monotonic elapsed time for the current/last queue run (freezes on completion).</summary>
    public TimeSpan Elapsed => _batchStopwatch.Elapsed;

    /// <summary>True when all items in the queue are local "Install IPA from file" installs.</summary>
    public bool IsDirectIpaBatch
    {
        get
        {
            lock (_items)
                return _items.Count > 0 && _items.All(i => i.IsDirectIpaInstall);
        }
    }

    /// <summary>Raised whenever an item's stage, progress or detail changes.</summary>
    public event EventHandler<QueueItem>? ItemChanged;

    /// <summary>Raised when the whole queue finishes (all items terminal).</summary>
    public event EventHandler? QueueCompleted;

    /// <summary>Raised when any ipatool command reports that the session has expired.
    /// The UI should redirect the user to the login screen.</summary>
    public event EventHandler? SessionExpired;

    /// <summary>Overall queue progress, 0-100 (equal weight per item).</summary>
    public double OverallProgress
    {
        get
        {
            lock (_items)
            {
                if (_items.Count == 0) return 0;
                var total = 0.0;
                foreach (var item in _items)
                    total += ItemProgressShare(item);
                return total / _items.Count * 100;
            }
        }
    }

    /// <summary>Builds a new queue for the given apps and device. Clears previous items.</summary>
    public void Build(IEnumerable<AppEntry> apps, Device device)
    {
        lock (_items)
        {
            _items.Clear();
            foreach (var app in apps)
                _items.Add(new QueueItem { App = app, TargetDevice = device });
        }
    }

    /// <summary>
    /// Adds one app to the existing queue, leaving what is already there alone.
    ///
    /// Exists because <see cref="Build"/> clears the queue: an app resolved late — such as one
    /// whose catalog match the user had to pick by hand — has to join its batch rather than
    /// replace it.
    /// </summary>
    public void Add(AppEntry app, Device device)
    {
        lock (_items)
        {
            // Re-queueing the same app for the same device would install it twice over.
            var already = _items.Any(i =>
                i.TargetDevice?.Udid == device.Udid
                && (i.App.AppStoreId == app.AppStoreId && app.AppStoreId > 0
                    || !string.IsNullOrEmpty(app.BundleId)
                       && string.Equals(i.App.BundleId, app.BundleId, StringComparison.OrdinalIgnoreCase)));

            if (already) return;

            _items.Add(new QueueItem { App = app, TargetDevice = device });
        }
    }

    /// <summary>
    /// Builds a queue from IPA files already on disk (Direct IPA install mode).
    /// These items skip Checking/Licensing/Downloading and go straight to Installing.
    /// The install is independent of the signed-in Apple ID.
    /// </summary>
    public void BuildFromIpaFiles(IEnumerable<string> ipaPaths, Device device)
    {
        var paths = ipaPaths.ToList();
        var useFast = _settings.Current.FastInstallFormat;

        // Perform all ZIP / disk I/O OUTSIDE lock (_items) so UI reads of Items/OverallProgress never stall.
        var built = new List<(QueueItem Item, long FileSize, long UncompressedSize, int EntryCount)>(paths.Count);
        foreach (var path in paths)
        {
            // Read from the archive rather than from its file name. The name is cosmetic,
            // but the bundle id is not: it is what lets the install be checked against the
            // device afterwards, and a file-name-derived entry had none — so installs from
            // a file were the one path that could never be verified.
            var meta = IpaMetadata.Read(path, _tools.LocalIpaIconCacheFolder);

            long fileSize = 0;
            long uncompressedSize = 0;
            int entryCount = 0;
            if (useFast)
            {
                try { fileSize = new FileInfo(path).Length; } catch { }
                var inspected = IpaLicense.InspectAndBuildClientOptionsCached(path);
                uncompressedSize = inspected.UncompressedSizeBytes;
                entryCount = inspected.EntryCount;
            }

            var app = new AppEntry
            {
                Name = meta.Name,
                AppStoreId = 0,
                BundleId = meta.BundleId,
                LatestVersion = meta.Version,
                CachedIconPath = meta.IconPath,
                LocalIpaPath = path,
                IsDownloaded = true,
            };
            var item = new QueueItem
            {
                App = app,
                TargetDevice = device,
                IsDirectIpaInstall = true,
            };
            built.Add((item, fileSize, uncompressedSize, entryCount));
        }

        IReadOnlyList<QueueItem> finalItems;
        if (useFast && built.Count > 1)
        {
            var ordered = InstallService.OrderBatchByJohnsonsRule(
                built,
                getUploadCost: x => Math.Max(1, x.FileSize),
                getInstallCost: x =>
                {
                    // Estimate installd work: unpacked bytes + per-entry signature check overhead + fixed base.
                    var unpacked = x.UncompressedSize > 0 ? x.UncompressedSize : x.FileSize;
                    return unpacked + x.EntryCount * 256L * 1024L + 16L * 1024L * 1024L;
                });
            finalItems = ordered.Select(x => x.Item).ToList();
            AppLog.Info($"FastInstall: ordered {ordered.Count} local IPA(s) using Johnson's rule.");
        }
        else
        {
            finalItems = built.Select(x => x.Item).ToList();
        }

        lock (_items)
        {
            _items.Clear();
            _items.AddRange(finalItems);
        }
    }

    /// <summary>Starts processing the queue. No-op when already running.</summary>
    public async Task RunAsync()
    {
        if (IsRunning) return;
        IsRunning = true;
        _batchStopwatch.Restart();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        Interlocked.Exchange(ref _launched, 0);

        // A previous run's "apply to all" answer for existing files must not silently
        // govern this one.
        _download.ResetFileConflictScope();

        try
        {
            List<QueueItem> pending;
            lock (_items) pending = _items.Where(i => i.Stage == QueueStage.Pending).ToList();

            // Downloads run in parallel; the install step inside ProcessItemAsync is
            // serialized by InstallService's device lock.
            //
            // Each item is isolated here. Parallel.ForEachAsync stops handing out work as
            // soon as one body throws, so a single app that failed in a way ProcessItemAsync
            // could not swallow (an IO error, a disposed device handle) used to abandon every
            // app still queued behind it — the user saw a 30-app batch quit after four, with
            // the rest left sitting at "Pending" and no error against them.
            // Downloads are already capped globally by _throttle.Limit, while device installs
            // are pipelined per device in InstallService (AFC || installd). Keep the outer
            // worker pool larger than MaxParallelDownloads so finished downloads can flow
            // straight into the device pipeline without stalling the next download.
            var workerConcurrency = Math.Max(6, MaxParallelDownloads + 3);
            var preserveOrderFifo = _settings.Current.FastInstallFormat
                && pending.Count > 1
                && pending.All(i => i.IsDirectIpaInstall);

            if (preserveOrderFifo)
            {
                // Preserve Johnson's rule ordering: launch items strictly in FIFO order so
                // concurrent semaphore contention cannot scramble the optimal upload/install sequence.
                using var fifoGate = new SemaphoreSlim(workerConcurrency, workerConcurrency);
                var launchedTasks = new List<Task>(pending.Count);
                try
                {
                    for (int idx = 0; idx < pending.Count; idx++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var item = pending[idx];
                        await fifoGate.WaitAsync(ct).ConfigureAwait(false);
                        var task = Task.Run(async () =>
                        {
                            try
                            {
                                await ProcessItemAsync(item, ct).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch (OperationCanceledException oce)
                            {
                                AppLog.Warn($"Queue item '{item.App.Name}' timed out or was cancelled internally: {oce.Message}");
                                Fail(item, Loc.Get("L.Error.Timeout") ?? Loc.Get("L.Error.DownloadFailed"));
                            }
                            catch (Exception ex)
                            {
                                AppLog.Error($"Queue item '{item.App.Name}' failed outside the pipeline.", ex);
                                Fail(item, Loc.Get("L.Error.Unknown"));
                            }
                            finally
                            {
                                fifoGate.Release();
                            }
                        }, CancellationToken.None);
                        launchedTasks.Add(task);

                        // Brief pacing ensures each item enters StagingBudget/AfcLock in exact Johnson order.
                        if (idx + 1 < pending.Count)
                            await Task.Delay(25, ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    // Always await already-launched tasks before disposing fifoGate or exiting RunAsync
                    // (which stops _batchStopwatch, disposes _cts, and releases cached AFC sessions).
                    if (launchedTasks.Count > 0)
                    {
                        try { await Task.WhenAll(launchedTasks).ConfigureAwait(false); }
                        catch (OperationCanceledException) { }
                    }
                }
            }
            else
            {
                await Parallel.ForEachAsync(
                    pending,
                    new ParallelOptions { MaxDegreeOfParallelism = workerConcurrency, CancellationToken = ct },
                    async (item, token) =>
                    {
                        try
                        {
                            await ProcessItemAsync(item, token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            // The user cancelled: let this one out so the loop unwinds and the
                            // outer handler marks the remaining items Cancelled.
                            throw;
                        }
                        catch (OperationCanceledException oce)
                        {
                            // Internal timeout or socket drop for this item alone - do not abort the queue!
                            AppLog.Warn($"Queue item '{item.App.Name}' timed out or was cancelled internally: {oce.Message}");
                            Fail(item, Loc.Get("L.Error.Timeout") ?? Loc.Get("L.Error.DownloadFailed"));
                        }
                        catch (Exception ex)
                        {
                            // Anything else belongs to this item alone.
                            AppLog.Error($"Queue item '{item.App.Name}' failed outside the pipeline.", ex);
                            Fail(item, Loc.Get("L.Error.Unknown"));
                        }
                    }
                ).ConfigureAwait(false);
            }

            // In fast install mode, batch-verify installed bundles via native instproxy_lookup
            // and retry any silently dropped bundle once, then release cached AFC sessions.
            if (_settings.Current.FastInstallFormat && !ct.IsCancellationRequested)
            {
                await VerifyAndRetryFastBatchAsync(pending, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            lock (_items)
            {
                foreach (var item in _items.Where(i => !IsTerminal(i.Stage)))
                {
                    item.Stage = QueueStage.Cancelled;
                    Notify(item);
                }
            }
        }
        finally
        {
            List<string> udids;
            lock (_items)
            {
                udids = _items
                    .Select(i => i.TargetDevice?.Udid)
                    .Where(u => !string.IsNullOrWhiteSpace(u))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Cast<string>()
                    .ToList();
            }
            foreach (var udid in udids)
                _install.ReleaseAfcSession(udid);

            _batchStopwatch.Stop();
            IsRunning = false;
            _cts?.Dispose();
            _cts = null;
            QueueCompleted?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Filters queue items eligible for post-batch native <c>instproxy_lookup</c> verification.
    /// Direct IPA installs are always eligible regardless of <paramref name="installMode"/>,
    /// and single-app batches are verified too.
    /// </summary>
    internal static List<IGrouping<string, QueueItem>> GroupItemsForFastVerification(
        IEnumerable<QueueItem> batchItems,
        InstallMode installMode) =>
        batchItems
            .Where(i =>
                i.Stage == QueueStage.Done &&
                !string.IsNullOrWhiteSpace(i.TargetDevice?.Udid) &&
                !string.IsNullOrWhiteSpace(i.App.BundleId) &&
                i.App.BundleId!.Contains('.') &&
                !string.IsNullOrWhiteSpace(i.App.LocalIpaPath) &&
                File.Exists(i.App.LocalIpaPath) &&
                (i.IsDirectIpaInstall || installMode != InstallMode.DownloadOnly))
            .GroupBy(i => i.TargetDevice!.Udid, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private async Task VerifyAndRetryFastBatchAsync(List<QueueItem> batchItems, CancellationToken ct)
    {
        var byDevice = GroupItemsForFastVerification(batchItems, _settings.InstallMode);

        foreach (var group in byDevice)
        {
            ct.ThrowIfCancellationRequested();
            var udid = group.Key;
            var items = group.ToList();
            var bundleIds = items.Select(i => i.App.BundleId!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            // Give installd a brief moment to register recently finished concurrent bundles.
            await Task.Delay(800, ct).ConfigureAwait(false);
            var present = await _install.VerifyBundlesInstalledAsync(udid, bundleIds, ct).ConfigureAwait(false);
            if (present is null) continue; // Indeterminate query — do not falsely retry.

            var missing = items
                .Where(i => !present.Contains(i.App.BundleId!))
                .ToList();

            if (missing.Count == 0)
            {
                AppLog.Info($"FastInstall: batch instproxy_lookup confirmed all {bundleIds.Count} bundle(s) on device.");
                continue;
            }

            AppLog.Warn($"FastInstall: batch verification found {missing.Count} missing bundle(s); retrying once.");
            foreach (var item in missing)
            {
                ct.ThrowIfCancellationRequested();
                SetStage(item, QueueStage.Installing, Loc.Get("L.Queue.Status.WaitingDevice"));
                var retryResult = await _install.InstallAsync(
                    udid, item.App.LocalIpaPath!, progress: null, ct,
                    item.TargetDevice!.AppleId, item.App.BundleId,
                    allowAccountMismatch: true).ConfigureAwait(false);

                if (retryResult.Success)
                {
                    item.App.IsInstalledOnDevice = true;
                    item.CompletedAt = DateTimeOffset.Now;
                    SetStage(item, QueueStage.Done, Loc.Get("L.Queue.Done"));
                    item.StageProgress = 100;
                    Notify(item);
                }
                else
                {
                    Fail(item, retryResult.NotOnDevice
                        ? Loc.Get("L.Install.Error.NotOnDevice")
                        : DescribeInstallError(retryResult.Error));
                }
            }

            // Re-verify retried bundles once.
            var retriedIds = missing
                .Where(m => m.Stage == QueueStage.Done)
                .Select(m => m.App.BundleId!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (retriedIds.Count > 0)
            {
                await Task.Delay(1000, ct).ConfigureAwait(false);
                var afterRetry = await _install.VerifyBundlesInstalledAsync(udid, retriedIds, ct).ConfigureAwait(false);
                if (afterRetry is not null)
                {
                    foreach (var item in missing.Where(m => m.Stage == QueueStage.Done && !afterRetry.Contains(m.App.BundleId!)))
                    {
                        Fail(item, Loc.Get("L.Install.Error.NotOnDevice"));
                    }
                }
            }
        }
    }

    /// <summary>
    /// Requests cancellation of all in-flight work, including single-item retries
    /// started after the queue run itself had finished.
    /// </summary>
    public void Cancel()
    {
        // Snapshot both sources before cancelling: Cancel() runs callbacks inline, and
        // a callback that reaches back into this object must not see a half-torn state.
        var queueCts = _cts;
        var retryCts = _retryCts;

        try { queueCts?.Cancel(); } catch (ObjectDisposedException) { /* run already ended */ }
        try { retryCts?.Cancel(); } catch (ObjectDisposedException) { /* retry already ended */ }
    }

    /// <summary>
    /// Cancellation source for retries that run outside <see cref="RunAsync"/>.
    ///
    /// A retry used to fall back to <see cref="CancellationToken.None"/> whenever the
    /// queue run had already completed, which made it genuinely uncancellable: "Cancel
    /// all" had nothing to signal, and the item downloaded to the end no matter what
    /// the user pressed.
    /// </summary>
    private CancellationTokenSource? _retryCts;

    /// <summary>Retries a single failed item (used by the per-item "Retry" button).</summary>
    public async Task RetryAsync(QueueItem item)
    {
        if (item.Stage != QueueStage.Failed && item.Stage != QueueStage.Cancelled) return;
        item.RetryCount++;
        item.Stage = QueueStage.Pending;
        item.ErrorMessage = null;
        item.StageProgress = 0;
        Notify(item);

        // Prefer the live queue token when a run is in flight and not cancelled;
        // otherwise stand up a dedicated source so this retry stays fresh and cancellable.
        var standalone = (_cts is null || _cts.IsCancellationRequested) ? new CancellationTokenSource() : null;
        if (standalone is not null) _retryCts = standalone;

        try
        {
            var token = (_cts is not null && !_cts.IsCancellationRequested) ? _cts.Token : standalone!.Token;
            await ProcessItemAsync(item, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // ProcessItemAsync has already marked the item Cancelled and notified the UI.
            // Rethrowing here would surface a cancellation the user asked for as a crash.
        }
        finally
        {
            if (standalone is not null)
            {
                if (ReferenceEquals(_retryCts, standalone)) _retryCts = null;
                standalone.Dispose();
            }
            if (!IsRunning)
                QueueCompleted?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Staggers download starts so concurrent items do not perform their Apple
    /// authentication handshakes at the same instant (which gets throttled).
    /// The first item is never delayed.
    /// </summary>
    private async Task StaggerStartAsync(CancellationToken ct)
    {
        await _startGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Interlocked.Increment(ref _launched) > 1)
                await Task.Delay(StartStagger, ct).ConfigureAwait(false);
        }
        finally
        {
            _startGate.Release();
        }
    }

    private async Task ProcessItemAsync(QueueItem item, CancellationToken ct)
    {
        item.StartedAt = DateTimeOffset.Now;
        try
        {
            // ---- Direct IPA install (file-picker mode): skip all store stages ----
            if (item.IsDirectIpaInstall)
            {
                if (string.IsNullOrEmpty(item.App.LocalIpaPath) || !File.Exists(item.App.LocalIpaPath))
                {
                    Fail(item, Loc.Format("L.Error.IpaNotFound", item.App.LocalIpaPath));
                    return;
                }
                await RunInstallStageAsync(item, item.App.LocalIpaPath!, ct).ConfigureAwait(false);
                return;
            }

            // ---- Stage 1: Checking (local cache only — no network, no Apple calls) ----
            SetStage(item, QueueStage.Checking, Loc.Get("L.Queue.Status.Checking"));

            _catalog.RefreshDownloadedFlags(new[] { item.App });

            // Ownership learned from a previous successful download in an earlier
            // session, so the app picker can show the right badge immediately.
            if (item.App.License is LicenseState.Unknown or LicenseState.CheckFailed
                && _settings.IsKnownOwned(item.App.AppStoreId))
            {
                item.App.License = LicenseState.Owned;
            }
            Notify(item);

            // ---- Stage 2: Downloading (skipped when IPA is already local or mode = install-only) ----
            // A local file is only a valid substitute for downloading if it was fetched by
            // the account that is signed in now. The folder is matched on store id alone, so
            // after switching accounts the previous account's archive is still found here —
            // and reusing it both skips the download the user asked for and hands the device
            // an archive licensed to somebody else, which cannot be decrypted on this phone.
            var reusable = item.App.IsDownloaded
                && item.App.LocalIpaPath is not null
                && IsReusableForCurrentAccount(item.App.LocalIpaPath);

            // Install-existing-only is the user's explicit instruction to use the file on
            // disk, so it is honoured even when the licence belongs elsewhere; the install
            // stage already refuses that archive with a message naming both accounts.
            var skipDownload = _settings.InstallMode == InstallMode.InstallExistingOnly || reusable;

            if (!skipDownload)
            {
                if (!await RunDownloadStageAsync(item, ct).ConfigureAwait(false))
                    return;
            }

            // ---- Stage 3: Installing (serialized on the device) ----
            // Skip install when the user only wants to download the IPA.
            if (_settings.InstallMode == InstallMode.DownloadOnly)
            {
                item.CompletedAt = DateTimeOffset.Now;
                SetStage(item, QueueStage.Done, Loc.Get("L.Queue.Status.DownloadOnlyDone"));
                item.StageProgress = 100;
                Notify(item);
                return;
            }

            await RunInstallStageAsync(item, item.App.LocalIpaPath!, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            item.Stage = QueueStage.Cancelled;
            item.IsConnecting = false;
            item.IsFinalizing = false;
            item.DownloadSpeedBps = 0;
            item.StatusDetail = Loc.Get("L.Queue.Cancelled");
            Notify(item);
            throw;
        }
        catch (OperationCanceledException oce)
        {
            AppLog.Warn($"Queue item '{item.App.Name}' cancelled internally or timed out: {oce.Message}");
            Fail(item, Loc.Get("L.Error.Timeout") ?? Loc.Get("L.Error.DownloadFailed"));
        }
        catch (Exception ex)
        {
            AppLog.Error($"Queue item '{item.App.Name}' threw.", ex);
            Fail(item, Loc.Get("L.Error.Unknown"));
        }
    }

    /// <summary>
    /// True when the archive on disk is complete, intact and genuinely licensed to the
    /// currently signed-in Apple ID.
    ///
    /// If the file is from another account, has an unknown/corrupt licence, or was
    /// downloaded prior to account switch, this returns false so a clean download is
    /// performed matching the direct download screen.
    /// </summary>
    private bool IsReusableForCurrentAccount(string? ipaPath)
    {
        if (string.IsNullOrWhiteSpace(ipaPath) || !File.Exists(ipaPath))
            return false;

        var report = IpaLicense.Inspect(ipaPath);
        if (report.ReadError is not null || report.IsDefinitelyUnlicensed || report.IsPartiallyLicensed)
            return false;

        var signedInAs = _auth.CurrentAccount?.Email;
        if (!string.IsNullOrWhiteSpace(signedInAs))
        {
            if (string.IsNullOrWhiteSpace(report.AppleId))
            {
                AppLog.Info($"Local copy of '{Path.GetFileName(ipaPath)}' has no verified Apple ID metadata; re-downloading for '{signedInAs}'.");
                return false;
            }

            if (!string.Equals(report.AppleId, signedInAs, StringComparison.OrdinalIgnoreCase))
            {
                AppLog.Info($"Ignoring the local copy of '{Path.GetFileName(ipaPath)}': it is licensed to '{report.AppleId}', signed in as '{signedInAs}'. Downloading it again.");
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Takes an application-wide download slot, then runs the download stage.
    ///
    /// Only the transfer is held under the slot. Holding it across the whole queue item
    /// would put the install stage under the download limit as well, which would serialize
    /// installs across devices and undo the per-device parallel install work.
    /// </summary>
    private async Task<bool> RunDownloadStageAsync(QueueItem item, CancellationToken ct)
    {
        // With multitasking off there is a single queue and the limit is already applied by
        // Parallel.ForEachAsync, so the slot is almost always free and this costs nothing.
        // With several operations running it is what keeps the total count honest.
        if (_throttle.Active >= _throttle.Limit)
            SetStage(item, QueueStage.Downloading, Loc.Get("L.Queue.Status.WaitingSlot"));

        using var slot = await _throttle.AcquireAsync(ct).ConfigureAwait(false);

        return await RunDownloadStageCoreAsync(item, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs the download stage. Returns false when the item has been failed and the
    /// pipeline must stop.
    /// </summary>
    private async Task<bool> RunDownloadStageCoreAsync(QueueItem item, CancellationToken ct)
    {
        SetStage(item, QueueStage.Downloading, Loc.Get("L.Queue.Status.Connecting"));
        item.IsConnecting = true;
        Notify(item);

        await StaggerStartAsync(ct).ConfigureAwait(false);

        var progress = BuildDownloadProgress(item);

        // If the catalog entry lacks a BundleId, look it up so retry fallbacks and device confirmation succeed
        if (string.IsNullOrWhiteSpace(item.App.BundleId) && item.App.AppStoreId > 0)
        {
            try
            {
                var looked = await _catalog.LookupByAppStoreIdAsync(item.App.AppStoreId, ct).ConfigureAwait(false);
                if (looked.FirstOrDefault() is { } match)
                {
                    item.App.BundleId = match.BundleId;
                    if (string.IsNullOrWhiteSpace(item.App.LatestVersion))
                        item.App.LatestVersion = match.LatestVersion;
                }
            }
            catch { /* best effort */ }
        }

        // If the item lacks a numeric AppStoreId (common for delisted cloud/device apps),
        // let DownloadService resolve it via its unified priority order (warm purchase cache
        // -> local catalog -> global storefront -> cold purchase history). Only fall back to
        // _catalog directly when the caller constructed DownloadService without wiring
        // LocalCatalogIdResolver.
        var downloadApp = item.App;
        var effectiveAppStoreId = item.App.AppStoreId;
        if (effectiveAppStoreId <= 0
            && _download.LocalCatalogIdResolver is null
            && _catalog.ResolveLocalAppStoreId(item.App.BundleId, item.App.Name) is { } localStoreId)
        {
            AppLog.Info(
                $"Queue: resolved '{item.App.Name}' ({item.App.BundleId}) -> AppStoreId {localStoreId} " +
                "from local catalog");
            effectiveAppStoreId = localStoreId;
            downloadApp = CloneWithAppStoreId(item.App, localStoreId);
        }

        var result = await _download
            .DownloadAsync(downloadApp, autoPurchase: true, progress, ct: ct)
            .ConfigureAwait(false);

        if (result.ResolvedAppStoreId is > 0 && effectiveAppStoreId <= 0)
        {
            effectiveAppStoreId = result.ResolvedAppStoreId.Value;
            downloadApp = CloneWithAppStoreId(downloadApp, effectiveAppStoreId);
        }

        // The Apple ID does not own the app: ipatool's implicit --purchase was not
        // enough (paid app, or a store-side hiccup). Do the explicit purchase now —
        // this is the ONLY path that pays a second handshake, and only when needed.
        if (!result.Success && result.LicenseRequired)
        {
            SetStage(item, QueueStage.Licensing, Loc.Get("L.Queue.Status.Licensing"));
            var (ok, licenseError, licenseSessionExpired) =
                await _download.PurchaseAsync(
                    effectiveAppStoreId,
                    downloadApp.BundleId,
                    ct).ConfigureAwait(false);
            if (!ok)
            {
                if (licenseSessionExpired)
                    SessionExpired?.Invoke(this, EventArgs.Empty);
                Fail(item, licenseError ?? Loc.Get("L.Error.LicenseFailed"));
                return false;
            }

            item.App.License = LicenseState.Owned;
            downloadApp.License = LicenseState.Owned;
            _settings.MarkOwned(effectiveAppStoreId);

            SetStage(item, QueueStage.Downloading, Loc.Get("L.Queue.Status.Connecting"));
            item.IsConnecting = true;
            Notify(item);

            result = await _download
                .DownloadAsync(downloadApp, autoPurchase: true, BuildDownloadProgress(item), ct: ct)
                .ConfigureAwait(false);

            if (result.ResolvedAppStoreId is > 0 && effectiveAppStoreId <= 0)
                effectiveAppStoreId = result.ResolvedAppStoreId.Value;
        }

        item.IsConnecting = false;
        item.IsFinalizing = false;
        item.DownloadSpeedBps = 0;

        if (!result.Success || result.IpaPath is null)
        {
            if (result.SessionExpired)
                SessionExpired?.Invoke(this, EventArgs.Empty);
            if (!string.IsNullOrWhiteSpace(result.Detail))
                AppLog.Warn($"Queue item '{item.App.Name}' download failed: {result.Detail}");
            Fail(item, result.Error ?? Loc.Get("L.Error.DownloadFailed"));
            return false;
        }

        item.App.IsDownloaded = true;
        item.App.LocalIpaPath = result.IpaPath;

        // A successful download proves the Apple ID owns the app. Persist it so the
        // next session shows the correct badge without any network round-trip.
        item.App.License = LicenseState.Owned;
        _settings.MarkOwned(effectiveAppStoreId);

        return true;
    }

    private static AppEntry CloneWithAppStoreId(AppEntry source, long appStoreId) => new()
    {
        Name = source.Name,
        AppStoreId = appStoreId,
        BundleId = source.BundleId,
        IconUrl = source.IconUrl,
        IconUrlLarge = source.IconUrlLarge,
        CachedIconPath = source.CachedIconPath,
        Developer = source.Developer,
        LatestVersion = source.LatestVersion,
        Category = source.Category,
        FileSizeBytes = source.FileSizeBytes,
        MinimumOsVersion = source.MinimumOsVersion,
        License = source.License,
        IsProvisional = source.IsProvisional,
        HasLocalMetadata = source.HasLocalMetadata,
    };

    /// <summary>
    /// Builds the progress sink that turns <see cref="DownloadProgress"/> into the
    /// UI-facing fields on <paramref name="item"/>.
    ///
    /// The status line always says something concrete and moving — during the Apple
    /// handshake it shows a live elapsed counter instead of a static "preparing",
    /// so it is obvious that the download is alive and not stuck.
    /// </summary>
    private IProgress<DownloadProgress> BuildDownloadProgress(QueueItem item) =>
        new Progress<DownloadProgress>(p =>
        {
            item.StageProgress = p.Percent;
            item.DownloadedBytes = p.DownloadedBytes;
            item.TotalBytes = p.TotalBytes;
            item.DownloadSpeedBps = p.Phase == DownloadPhase.Transferring ? p.SpeedBps : 0;
            item.IsFinalizing = p.Finalizing;
            item.IsConnecting = p.Connecting;

            var retrySuffix = p.Attempt > 1 ? Loc.Format("L.Queue.Status.Attempt", p.Attempt) : "";

            if (p.Connecting)
            {
                // No bytes yet: authentication / keychain / anisette. Show elapsed time
                // so a slow link reads as "working", not "frozen".
                var seconds = (int)p.Elapsed.TotalSeconds;
                item.StatusDetail = seconds >= 2
                    ? Loc.Format("L.Queue.Status.ConnectingElapsed", seconds) + retrySuffix
                    : Loc.Get("L.Queue.Status.Connecting") + retrySuffix;
            }
            else if (p.Finalizing)
            {
                // Bytes are in; ipatool is repackaging / injecting the license.
                item.StatusDetail = Loc.Format("L.Queue.Status.Finalizing", FormatBytes(p.DownloadedBytes));
            }
            else if (p.TotalBytes > 0)
            {
                var eta = p.SpeedBps > 0
                    ? FormatEta((long)((p.TotalBytes - p.DownloadedBytes) / p.SpeedBps))
                    : null;
                var speed = p.SpeedBps > 0 ? $" · {FormatBytes((long)p.SpeedBps)}{Loc.Get("L.Unit.PerSecond")}" : "";
                item.StatusDetail = string.IsNullOrEmpty(eta)
                    ? $"{p.Percent:0.0}% · {FormatBytes(p.DownloadedBytes)} / {FormatBytes(p.TotalBytes)}{speed}{retrySuffix}"
                    : $"{p.Percent:0.0}% · {FormatBytes(p.DownloadedBytes)} / {FormatBytes(p.TotalBytes)}{speed} · {eta}{retrySuffix}";
            }
            else
            {
                // Total unknown: report real bytes rather than a fabricated percentage.
                // This happens when the app has no App Store catalog entry in any
                // storefront (a delisted app), so its size cannot be known until the
                // transfer ends. Say so explicitly — otherwise a missing total plus an
                // animated bar looks like the download is broken. The size is cached
                // once the download completes, so a later run shows a real percentage.
                // Wording matters here: the number shown is bytes downloaded so far, and
                // "size unknown" next to it read as if that number were meaningless.
                // Label it explicitly instead, so the running total and the unknown total
                // can't be confused for each other.
                var speed = p.SpeedBps > 0 ? $" · {FormatBytes((long)p.SpeedBps)}{Loc.Get("L.Unit.PerSecond")}" : "";
                if (p.Percent > 0)
                {
                    var bytesInfo = p.DownloadedBytes > 0 ? $" · {FormatBytes(p.DownloadedBytes)}" : "";
                    item.StatusDetail = $"{p.Percent:0.0}%{bytesInfo}{speed}{retrySuffix}";
                }
                else
                {
                    item.StatusDetail =
                        Loc.Format("L.Queue.Status.Downloaded", FormatBytes(p.DownloadedBytes))
                        + $"{speed} · {Loc.Get("L.Queue.Status.TotalUnknown")}{retrySuffix}";
                }
            }

            Notify(item);
        });

    /// <summary>
    /// Runs the install stage for a given IPA path, updating <paramref name="item"/>
    /// progress and stage. Shared by the normal pipeline and the direct IPA mode.
    /// </summary>
    private async Task RunInstallStageAsync(QueueItem item, string ipaPath, CancellationToken ct)
    {
        SetStage(item, QueueStage.Installing, Loc.Get("L.Queue.Status.WaitingDevice"));

        var installProgress = new Progress<InstallProgress>(p =>
        {
            // The upload to the device produces no progress information whatsoever, so
            // its share of the bar cannot be a percentage. Give that phase an
            // indeterminate bar (StageProgress = 0) with elapsed time and the size being
            // sent in the caption, and use real percentages only once the device starts
            // reporting. Inventing a number here is what made a working install look
            // stuck: the bar sat at the same fake value for minutes.
            item.StageProgress = p.Status switch
            {
                "Complete"  => 100.0,
                "Preparing" => p.Percent,
                "Copying"   => p.Percent > 0 ? p.Percent : 0.0,
                _           => Math.Max(10.0, p.Percent),
            };

            var statusText = DescribeInstallStatus(p.Status);

            if (p.Status == "Copying")
            {
                // Native AFC reports real 1-48% upload progress; CLI fallback reports 0%.
                var size = p.TotalBytes > 0 ? $" · {FormatBytes(p.TotalBytes)}" : "";
                var seconds = (int)p.Elapsed.TotalSeconds;
                var pctPart = p.Percent > 0 ? $" {p.Percent:0}%" : "";
                item.StatusDetail = seconds >= 2
                    ? $"{statusText}{pctPart}{size} · {FormatElapsed(seconds)}"
                    : $"{statusText}{pctPart}{size}";
            }
            else if (p.Status == "Preparing")
            {
                item.StatusDetail = $"{statusText} {p.Percent:0}%";
            }
            else
            {
                item.StatusDetail = p.Percent > 0
                    ? $"{statusText} {p.Percent:0}%"
                    : statusText;
            }

            Notify(item);
        });

        var installResult = await _install.InstallAsync(
            item.TargetDevice.Udid, ipaPath, installProgress, ct,
            item.TargetDevice.AppleId, item.App.BundleId,
            allowAccountMismatch: true).ConfigureAwait(false);

        if (!installResult.Success)
        {
            if (!string.IsNullOrWhiteSpace(installResult.Error))
                AppLog.Warn($"Install of '{item.App.Name}' failed: {installResult.Error}");

            // Three different remedies, so three different messages. The generic advice
            // ("unlock the phone", "reconnect the cable") would send the user chasing the
            // wrong thing entirely in the first two cases: the app installs perfectly and
            // simply cannot start.
            string reason;
            if (installResult.AccountMismatch)
                reason = string.Format(Loc.Get("L.Install.Error.WrongAccount"),
                                       installResult.IpaAccount, installResult.DeviceAccount);
            else if (installResult.LicenseMissing)
                reason = Loc.Get("L.Install.Error.NoLicense");
            else if (installResult.NotOnDevice)
                reason = Loc.Get("L.Install.Error.NotOnDevice");
            else
                reason = DescribeInstallError(installResult.Error);

            Fail(item, reason);
            return;
        }

        item.App.IsInstalledOnDevice = true;
        item.CompletedAt = DateTimeOffset.Now;
        SetStage(item, QueueStage.Done, Loc.Get("L.Queue.Done"));
        item.StageProgress = 100;
        Notify(item);
    }

    /// <summary>Localized label for the install phase word reported by ideviceinstaller.</summary>
    private static string DescribeInstallStatus(string status) => status switch
    {
        "Preparing"  => Loc.Get("L.Install.Status.Preparing"),
        "Copying"    => Loc.Get("L.Install.Status.Copying"),
        "Installing" => Loc.Get("L.Install.Status.Installing"),
        "Complete"   => Loc.Get("L.Install.Status.Complete"),
        _            => status,
    };

    /// <summary>
    /// Translates raw ideviceinstaller error strings into localized messages that say
    /// what the user should do. The raw text is only written to the log: ideviceinstaller
    /// reports things like "ApplicationVerificationFailed", which is neither translatable
    /// nor actionable on its own.
    /// </summary>
    private static string DescribeInstallError(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Loc.Get("L.Install.Error.Unknown");

        var lower = raw.ToLowerInvariant();

        // Checked first: installd wraps this one as a generic "APIInternalError", and the
        // broad substring tests further down would otherwise claim it. The device is holding
        // a reservation for this bundle id made by AirTraffic — the App Store's own installer
        // — from a download that never finished, usually the dimmed icon left on the home
        // screen. No second installer may touch a reserved bundle id, so every retry over the
        // cable fails identically until that icon is deleted.
        if (lower.Contains("coordinated app install already exists") ||
            lower.Contains("ixcoordinatorscope"))
            return Loc.Get("L.Install.Error.CoordinatedInstall");

        if (lower.Contains("notenoughdiskspace") || lower.Contains("insufficient space"))
            return Loc.Get("L.Install.Error.NoSpace");

        // installd unpacks the .ipa into a staging area on the device before it installs
        // anything, and when that unpack cannot complete it reports only
        // "PackageExtractionFailed" — it does not say why. In practice the cause is almost
        // always a full device: the archive needs room for both itself and its expanded
        // contents, so extraction fails while the phone still shows a little space free.
        // Previously this fell through to "unknown error", which sent people looking at the
        // IPA and the cable instead of at their storage.
        if (lower.Contains("packageextractionfailed") || lower.Contains("failed to extract"))
            return Loc.Get("L.Install.Error.ExtractionFailed");

        if (lower.Contains("applicationverificationfailed") || lower.Contains("verification failed"))
            return Loc.Get("L.Install.Error.Verification");

        if (lower.Contains("installedappdevcertrevoked") || lower.Contains("certrevoked") || lower.Contains("revoked"))
            return Loc.Get("L.Install.Error.CertRevoked");

        if (lower.Contains("deviceosdataversionincompatible") || lower.Contains("incompatible"))
            return Loc.Get("L.Install.Error.Incompatible");

        if (lower.Contains("applicationalreadyinstalled"))
            return Loc.Get("L.Install.Error.AlreadyInstalled");

        if (lower.Contains("bundleidentifieralreadyinuse") || lower.Contains("bundle id"))
            return Loc.Get("L.Install.Error.BundleIdInUse");

        if (lower.Contains("devicedisconnected") || lower.Contains("connection to the host"))
            return Loc.Get("L.Install.Error.DeviceDisconnected");

        if (lower.Contains("installdaemon") || lower.Contains("connection refused"))
            return Loc.Get("L.Install.Error.InstallDaemon");

        if (lower.Contains("missingentitlement"))
            return Loc.Get("L.Install.Error.MissingEntitlement");

        if (lower.Contains("not purchased") || lower.Contains("9610") || lower.Contains("license"))
            return Loc.Get("L.Install.Error.NotPurchased");

        if (lower.Contains("ipa file not found") || lower.Contains("no such file"))
            return Loc.Format("L.Error.IpaNotFound", raw);

        if (lower.Contains("authenticate"))
            return Loc.Get("L.Install.Error.Authenticate");

        return Loc.Get("L.Install.Error.Unknown");
    }

    private void SetStage(QueueItem item, QueueStage stage, string detail)
    {
        item.Stage = stage;
        item.StageProgress = 0;
        item.IsFinalizing = false;
        item.IsConnecting = false;
        if (stage != QueueStage.Downloading)
        {
            item.DownloadSpeedBps = 0;
        }
        item.StatusDetail = detail;
        Notify(item);
    }

    private void Fail(QueueItem item, string error)
    {
        item.Stage = QueueStage.Failed;
        item.ErrorMessage = error;
        item.StatusDetail = Loc.Get("L.Queue.Failed");
        item.IsConnecting = false;
        item.IsFinalizing = false;
        item.DownloadSpeedBps = 0;
        item.CompletedAt = DateTimeOffset.Now;
        Notify(item);
    }

    private void Notify(QueueItem item) => ItemChanged?.Invoke(this, item);

    private static bool IsTerminal(QueueStage stage)
        => stage is QueueStage.Done or QueueStage.Failed or QueueStage.Cancelled;

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1_073_741_824) return $"{bytes / 1_073_741_824.0:0.0} {Loc.Get("L.Unit.GB")}";
        if (bytes >= 1_048_576)     return $"{bytes / 1_048_576.0:0.0} {Loc.Get("L.Unit.MB")}";
        if (bytes >= 1_024)         return $"{bytes / 1_024.0:0.0} {Loc.Get("L.Unit.KB")}";
        return $"{bytes} {Loc.Get("L.Unit.B")}";
    }

    /// <summary>Formats remaining seconds as a localized ETA (e.g. "~2 min 30 s" or "~45 s").</summary>
    /// <summary>
    /// Formats time already spent. Separate from <see cref="FormatEta"/> on purpose: that
    /// one prefixes "~" because it is a guess, and using it for a measured elapsed time
    /// would present a fact as an estimate.
    /// </summary>
    private static string FormatElapsed(int seconds)
    {
        var m = Loc.Get("L.Unit.Minutes");
        var sec = Loc.Get("L.Unit.Seconds");
        return seconds >= 60
            ? $"{seconds / 60} {m} {seconds % 60} {sec}"
            : $"{seconds} {sec}";
    }

    private static string FormatEta(long seconds)
    {
        if (seconds <= 0 || seconds > 3600 * 24) return "";

        var h = Loc.Get("L.Unit.Hours");
        var m = Loc.Get("L.Unit.Minutes");
        var sec = Loc.Get("L.Unit.Seconds");

        if (seconds >= 3600) return $"~{seconds / 3600} {h} {(seconds % 3600) / 60} {m}";
        if (seconds >= 60)   return $"~{seconds / 60} {m} {seconds % 60} {sec}";
        return $"~{seconds} {sec}";
    }

    /// <summary>Weight of a single item toward overall progress (0..1).</summary>
    private static double ItemProgressShare(QueueItem item) => item.Stage switch
    {
        QueueStage.Pending => 0,
        QueueStage.Checking => 0.02,
        QueueStage.Licensing => 0.08,
        QueueStage.Downloading => 0.05 + item.StageProgress / 100.0 * 0.65,
        QueueStage.Installing => 0.70 + item.StageProgress / 100.0 * 0.30,
        QueueStage.Done => 1,
        QueueStage.Failed => 1,
        QueueStage.Cancelled => 1,
        _ => 0,
    };
}
