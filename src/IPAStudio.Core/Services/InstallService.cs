using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using iMobileDevice;
using iMobileDevice.iDevice;
using iMobileDevice.InstallationProxy;
using iMobileDevice.Lockdown;
using iMobileDevice.Plist;
using iMobileDevice.SpringBoardServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Models;
using IPAStudio.Core.Tools;

namespace IPAStudio.Core.Services;

/// <summary>
/// Progress snapshot reported while installing onto a device.
/// </summary>
/// <param name="Percent">
/// 0 while the extent of the current phase is unknown (the upload to the device reports
/// nothing at all), otherwise the real percentage for that phase.
/// </param>
/// <param name="Status">Phase key: Preparing, Copying, Installing or Complete.</param>
/// <param name="TotalBytes">Size of the IPA, so the UI can show what is being moved.</param>
/// <param name="Elapsed">Time spent in the current phase.</param>
public readonly record struct InstallProgress(
    double Percent,
    string Status,
    long TotalBytes = 0,
    TimeSpan Elapsed = default);

/// <summary>Result of an install attempt.</summary>
public sealed class InstallResult
{
    public bool Success { get; init; }
    public string? Error { get; init; }

    /// <summary>
    /// Set when the attempt was refused because the IPA carries no FairPlay licence, or when
    /// the installer reported that it could not pass one on. Kept apart from an ordinary
    /// failure because the remedy differs: nothing is wrong with the device or the cable, the
    /// file itself is incomplete and has to be fetched again.
    /// </summary>
    public bool LicenseMissing { get; init; }

    /// <summary>
    /// Set when the archive is licensed, but to a different Apple ID than the one the target
    /// device uses. Separate from a missing licence because the file is not damaged and
    /// fetching it again changes nothing: it has to be fetched again <em>as the other
    /// account</em>. Carries both addresses so the message can name them.
    /// </summary>
    public bool AccountMismatch { get; init; }

    /// <summary>Apple ID the archive is licensed to. Only set with <see cref="AccountMismatch"/>.</summary>
    public string? IpaAccount { get; init; }

    /// <summary>Apple ID the device uses. Only set with <see cref="AccountMismatch"/>.</summary>
    public string? DeviceAccount { get; init; }

    /// <summary>
    /// Set when the installer claimed success but the app is not on the device afterwards,
    /// even after a second attempt.
    ///
    /// Kept apart because it says something different from every other failure: the tool
    /// reported nothing wrong at all. installd accepts concurrent sessions and occasionally
    /// drops one of them without a word, so this is the only evidence such an install leaves.
    /// </summary>
    public bool NotOnDevice { get; init; }

    public static InstallResult Ok() => new() { Success = true };
    public static InstallResult Fail(string error) => new() { Error = error };

    /// <summary>Installer exited cleanly, yet the device does not list the bundle.</summary>
    public static InstallResult Missing(string detail) =>
        new() { Error = detail, NotOnDevice = true };

    /// <summary>An IPA that would install cleanly and then refuse to launch.</summary>
    public static InstallResult NoLicense(string detail) =>
        new() { Error = detail, LicenseMissing = true };

    /// <summary>An IPA licensed to somebody else, which this device can never decrypt.</summary>
    public static InstallResult WrongAccount(string ipaAccount, string deviceAccount) =>
        new()
        {
            Error = $"IPA is licensed to {ipaAccount}, but the device uses {deviceAccount}",
            AccountMismatch = true,
            IpaAccount = ipaAccount,
            DeviceAccount = deviceAccount,
        };
}

/// <summary>Result of uninstalling an app from a connected device.</summary>
public sealed class UninstallResult
{
    public bool Success { get; init; }
    public string? Error { get; init; }

    public static UninstallResult Ok() => new() { Success = true };
    public static UninstallResult Fail(string error) => new() { Error = error };
}

/// <summary>
/// Installs IPA files onto a connected device via ideviceinstaller and lists
/// installed apps for status badges. Installs run one at a time per device, and in
/// parallel across devices.
/// </summary>
public sealed partial class InstallService
{
    private readonly ToolLocator _tools;
    private readonly ProcessRunner _runner;
    private readonly DeviceService? _deviceService;
    private readonly NativeAppInstaller _nativeInstaller = new();

    /// <summary>
    /// How many installs may run at once on a single device.
    ///
    /// Was effectively 1, enforced by a process-wide semaphore — which also meant a second
    /// connected iPhone gained nothing, since it waited behind the first one's upload.
    /// installd does accept concurrent sessions (installing from this app and from 3uTools
    /// at the same time works), so the limit was self-imposed.
    ///
    /// Kept small on purpose. The bottleneck is the USB link, so more concurrency stops
    /// buying throughput quickly and each extra stream makes the per-app progress noisier.
    /// </summary>
    public int MaxParallelInstallsPerDevice
    {
        get => _maxParallelInstallsPerDevice;
        set
        {
            var clamped = Math.Clamp(value, 1, 4);
            if (clamped == _maxParallelInstallsPerDevice) return;

            _maxParallelInstallsPerDevice = clamped;

            // A SemaphoreSlim's capacity is fixed once constructed, and the limiters below
            // are cached per device forever. Without dropping them, changing the setting
            // would only affect devices connected for the first time afterwards — the
            // device already in the list would keep the old limit for the whole session.
            //
            // Safe because a limiter is only ever taken through DeviceLock: installs already
            // in flight hold the old object and release it correctly, while the next install
            // builds a fresh one at the new size. Worst case an install briefly overlaps the
            // new limit, which installd tolerates.
            _deviceLocks.Clear();
            _stagingSlots.Clear();
        }
    }

    private int _maxParallelInstallsPerDevice = 2;

    private readonly object _modeLock = new();

    /// <summary>
    /// Opt-in accelerated install format toggle (default false keeps the classic pipeline intact).
    /// Synchronized under <see cref="_modeLock"/> so limiters are never cleared mid-transition.
    /// </summary>
    public bool FastInstallFormat
    {
        get => _fastInstallFormat;
        set
        {
            lock (_modeLock)
            {
                if (_fastInstallFormat == value) return;
                _fastInstallFormat = value;
                // Rebuild per-device installd/staging limiters atomically when mode changes.
                _stagingSlots.Clear();
                _installdLocks.Clear();
                _installdCaps.Clear();
            }
        }
    }

    private volatile bool _fastInstallFormat;

    /// <summary>
    /// Byte-based staging budget per device used in fast install mode so /PublicStaging
    /// cannot exhaust device storage while still allowing multiple small IPAs to pipeline ahead.
    /// </summary>
    internal sealed class StagingByteBudget
    {
        public const long FallbackCapBytes = 2L * 1024 * 1024 * 1024;   // 2 GiB
        public const long MaxCapBytes = 4L * 1024 * 1024 * 1024;        // 4 GiB
        public const long SafetyReserveBytes = 1536L * 1024 * 1024;     // 1.5 GiB
        public const int MaxFilesWhenUnknown = 2;
        public const int MaxFilesWhenKnown = 4;

        private readonly object _sync = new();
        private readonly Queue<(long Bytes, long FreeDiskBytes, TaskCompletionSource<bool> Tcs)> _waiters = new();
        private long _reservedBytes;
        private int _inFlightCount;

        public long ReservedBytes { get { lock (_sync) return _reservedBytes; } }
        public int InFlightCount { get { lock (_sync) return _inFlightCount; } }

        private bool CanGrantLocked(long requiredBytes, long freeDiskBytes)
        {
            if (_inFlightCount == 0) return true; // Never deadlock on a single oversized IPA.

            var maxFiles = freeDiskBytes < 0 ? MaxFilesWhenUnknown : MaxFilesWhenKnown;
            if (_inFlightCount >= maxFiles) return false;

            var budgetLimit = freeDiskBytes < 0
                ? FallbackCapBytes
                : Math.Min(MaxCapBytes, Math.Max(0, freeDiskBytes - SafetyReserveBytes));

            return _reservedBytes + Math.Max(0, requiredBytes) <= budgetLimit;
        }

        public async Task<IDisposable> AcquireAsync(long requiredBytes, long freeDiskBytes, CancellationToken ct)
        {
            var clampedBytes = Math.Max(0, requiredBytes);
            TaskCompletionSource<bool> tcs;

            lock (_sync)
            {
                if (CanGrantLocked(clampedBytes, freeDiskBytes))
                {
                    _inFlightCount++;
                    _reservedBytes += clampedBytes;
                    return new Lease(this, clampedBytes);
                }

                tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Enqueue((clampedBytes, freeDiskBytes, tcs));
            }

            await using var reg = ct.Register(() => tcs.TrySetCanceled(ct)).ConfigureAwait(false);
            try
            {
                await tcs.Task.ConfigureAwait(false);
                return new Lease(this, clampedBytes);
            }
            catch (OperationCanceledException)
            {
                lock (_sync)
                {
                    if (tcs.Task.IsCompletedSuccessfully)
                    {
                        ReleaseLocked(clampedBytes);
                    }
                    else
                    {
                        // Rebuild queue without cancelled waiter.
                        var kept = _waiters.Where(w => !ReferenceEquals(w.Tcs, tcs)).ToList();
                        _waiters.Clear();
                        foreach (var w in kept) _waiters.Enqueue(w);
                    }
                }
                WakeWaiters();
                throw;
            }
        }

        private void Release(long bytes)
        {
            List<TaskCompletionSource<bool>>? toWake;
            lock (_sync)
            {
                toWake = ReleaseLocked(bytes);
            }
            if (toWake is not null)
            {
                foreach (var w in toWake)
                    w.TrySetResult(true);
            }
        }

        private List<TaskCompletionSource<bool>>? ReleaseLocked(long bytes)
        {
            _inFlightCount = Math.Max(0, _inFlightCount - 1);
            _reservedBytes = Math.Max(0, _reservedBytes - bytes);
            return DequeueReadyLocked();
        }

        private void WakeWaiters()
        {
            List<TaskCompletionSource<bool>>? toWake;
            lock (_sync) toWake = DequeueReadyLocked();
            if (toWake is null) return;
            foreach (var w in toWake) w.TrySetResult(true);
        }

        private List<TaskCompletionSource<bool>>? DequeueReadyLocked()
        {
            List<TaskCompletionSource<bool>>? ready = null;
            while (_waiters.Count > 0)
            {
                var next = _waiters.Peek();
                if (!CanGrantLocked(next.Bytes, next.FreeDiskBytes))
                    break;
                _waiters.Dequeue();
                if (next.Tcs.Task.IsCompleted) continue;
                _inFlightCount++;
                _reservedBytes += next.Bytes;
                ready ??= new List<TaskCompletionSource<bool>>();
                ready.Add(next.Tcs);
            }
            return ready;
        }

        private sealed class Lease : IDisposable
        {
            private StagingByteBudget? _owner;
            private readonly long _bytes;
            public Lease(StagingByteBudget owner, long bytes) { _owner = owner; _bytes = bytes; }
            public void Dispose()
            {
                var owner = Interlocked.Exchange(ref _owner, null);
                owner?.Release(_bytes);
            }
        }
    }

    private readonly ConcurrentDictionary<string, StagingByteBudget> _stagingBudgets =
        new(StringComparer.OrdinalIgnoreCase);

    internal const long InstalldCapCacheTtlMs = 60_000;

    private readonly ConcurrentDictionary<string, (int Cap, long TickMs)> _installdCaps =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Checks whether a cached adaptive installd cap entry is still fresh.</summary>
    internal static bool IsInstalldCapFresh(long cachedTickMs, long nowTickMs) =>
        nowTickMs - cachedTickMs < InstalldCapCacheTtlMs;

    private StagingByteBudget StagingBudget(string udid) =>
        _stagingBudgets.GetOrAdd(udid ?? "", _ => new StagingByteBudget());

    /// <summary>
    /// Computes adaptive <c>installd</c> concurrency for a device in fast install mode.
    /// Keeps <c>installd = 1</c> over Wi-Fi, on iOS &lt; 15, on older iPhones/iPads, or with &lt; 4 GiB free.
    /// Allows <c>installd = 2</c> on newer USB iOS 15+ devices with sufficient free space.
    /// </summary>
    internal static int ComputeAdaptiveInstalldConcurrency(
        bool isNetworkLink,
        string? productType,
        string? osVersion,
        long freeDiskBytes,
        int userSetting)
    {
        if (isNetworkLink) return 1;

        // Parse iOS major version (e.g. "17.4.1" -> 17). Unknown defaults to conservative 1.
        var iosMajor = ParseLeadingInt(osVersion);
        if (iosMajor < 15) return 1;

        // Require iPhone XS/XR+ (iPhone11,x) or newer iPad (iPad8,x+).
        if (string.IsNullOrWhiteSpace(productType)) return 1;
        if (productType.StartsWith("iPhone", StringComparison.OrdinalIgnoreCase))
        {
            var gen = ParseLeadingInt(productType["iPhone".Length..]);
            if (gen < 11) return 1;
        }
        else if (productType.StartsWith("iPad", StringComparison.OrdinalIgnoreCase))
        {
            var gen = ParseLeadingInt(productType["iPad".Length..]);
            if (gen < 8) return 1;
        }
        else
        {
            return 1;
        }

        // Low free space (< 4 GiB) -> stay serialized so extraction never thrashes.
        if (freeDiskBytes >= 0 && freeDiskBytes < 4L * 1024 * 1024 * 1024)
            return 1;

        // Fast mode activates adaptive 2-way installd even if MaxParallelInstallsPerDevice was left at 1,
        // while capping safely at 2 regardless of higher slider settings.
        _ = userSetting;
        return 2;
    }

    private static int ParseLeadingInt(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return -1;
        int i = 0;
        while (i < value.Length && char.IsDigit(value[i])) i++;
        if (i == 0) return -1;
        return int.TryParse(value.AsSpan(0, i), out var n) ? n : -1;
    }

    /// <summary>
    /// Orders a batch of installs for a two-stage AFC || installd pipeline using Johnson's rule:
    ///   - Group 1 (uploadCost &lt;= installCost): ascending by uploadCost (feed installd fast)
    ///   - Group 2 (uploadCost &gt; installCost): descending by installCost (avoid stalling AFC early)
    /// </summary>
    public static IReadOnlyList<T> OrderBatchByJohnsonsRule<T>(
        IReadOnlyList<T> items,
        Func<T, long> getUploadCost,
        Func<T, long> getInstallCost)
    {
        if (items.Count <= 1) return items;

        var group1 = new List<(T Item, long Upload, long Install, int Index)>();
        var group2 = new List<(T Item, long Upload, long Install, int Index)>();

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var u = Math.Max(0, getUploadCost(item));
            var ins = Math.Max(0, getInstallCost(item));
            if (u <= ins)
                group1.Add((item, u, ins, i));
            else
                group2.Add((item, u, ins, i));
        }

        group1.Sort((a, b) =>
        {
            var cmp = a.Upload.CompareTo(b.Upload);
            return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
        });

        group2.Sort((a, b) =>
        {
            var cmp = b.Install.CompareTo(a.Install);
            return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
        });

        var result = new List<T>(items.Count);
        foreach (var g in group1) result.Add(g.Item);
        foreach (var g in group2) result.Add(g.Item);
        return result;
    }

    /// <summary>Releases any cached native AFC session for a device after a batch completes.</summary>
    public void ReleaseAfcSession(string udid) => _nativeInstaller.ReleaseAfcSession(udid);

    /// <summary>
    /// Batch-verifies installed bundle IDs on a device via native <c>instproxy_lookup</c>.
    /// Returns <c>null</c> if the query could not be completed (indeterminate).
    /// </summary>
    public Task<IReadOnlySet<string>?> VerifyBundlesInstalledAsync(
        string udid,
        IReadOnlyCollection<string> bundleIds,
        CancellationToken ct = default)
        => _nativeInstaller.VerifyBundlesInstalledNativeAsync(udid, bundleIds, ct);

    /// <summary>
    /// Concurrency limiter per device, keyed by UDID. Separate devices get separate
    /// limiters and therefore run fully in parallel.
    ///
    /// Entries are never removed: a UDID is a few dozen bytes and a session sees a handful
    /// of devices, which is not worth the race that pruning a limiter somebody is about to
    /// wait on would introduce.
    /// </summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _deviceLocks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Two-stage native pipeline limiters per device:
    /// - _stagingSlots (cap 2, or 1 if MaxParallelInstallsPerDevice == 1): bounds how many
    ///   staged IPAs sit in /PublicStaging at once so device storage is never exhausted.
    /// - _afcLocks (cap 1): serializes USB AFC bulk uploads per device for full link throughput.
    /// - _installdLocks (cap 1): serializes instproxy_install per device so installd never drops
    ///   a concurrent session while the next IPA uploads in parallel over AFC.
    /// </summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _stagingSlots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _afcLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _installdLocks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Per-bundle-id locks, so the same app is never installed twice at once.
    ///
    /// This is the one collision that concurrency really does introduce: two sessions for
    /// one bundle id make installd fail with "coordinated app install already exists".
    /// Serializing by bundle id keeps that impossible while leaving different apps parallel.
    /// </summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _bundleLocks = new(StringComparer.OrdinalIgnoreCase);

    private SemaphoreSlim DeviceLock(string udid) =>
        _deviceLocks.GetOrAdd(udid ?? "", _ => new SemaphoreSlim(
            Math.Max(1, MaxParallelInstallsPerDevice),
            Math.Max(1, MaxParallelInstallsPerDevice)));

    private SemaphoreSlim StagingSlot(string udid) =>
        _stagingSlots.GetOrAdd(udid ?? "", _ =>
        {
            var cap = Math.Clamp(MaxParallelInstallsPerDevice, 1, 2);
            return new SemaphoreSlim(cap, cap);
        });

    private SemaphoreSlim AfcLock(string udid) =>
        _afcLocks.GetOrAdd(udid ?? "", _ => new SemaphoreSlim(1, 1));

    private SemaphoreSlim InstalldLock(string udid)
    {
        var key = udid ?? "";
        lock (_modeLock)
        {
            if (!_fastInstallFormat)
                return _installdLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));

            var now = Environment.TickCount64;
            if (_installdLocks.TryGetValue(key, out var existing))
            {
                if (_installdCaps.TryGetValue(key, out var cached) && IsInstalldCapFresh(cached.TickMs, now))
                    return existing;

                // Only swap the semaphore when idle (no active installd holders).
                if (cached.Cap > 0 && existing.CurrentCount == cached.Cap)
                {
                    var refreshedCap = GetOrComputeFastInstalldCap(key);
                    if (refreshedCap == cached.Cap)
                        return existing;

                    var replaced = new SemaphoreSlim(refreshedCap, refreshedCap);
                    _installdLocks[key] = replaced;
                    return replaced;
                }

                return existing;
            }

            var cap = GetOrComputeFastInstalldCap(key);
            var created = new SemaphoreSlim(cap, cap);
            _installdLocks[key] = created;
            return created;
        }
    }

    private int GetOrComputeFastInstalldCap(string udid)
    {
        var key = udid ?? "";
        var now = Environment.TickCount64;
        if (_installdCaps.TryGetValue(key, out var cached) && IsInstalldCapFresh(cached.TickMs, now))
            return cached.Cap;

        var isNet = DeviceTransport.IsNetwork(key);
        string product = "";
        string osVer = "";
        long freeBytes = -1;

        if (!isNet)
        {
            NativeDevice.TryGetDeviceOsAndProduct(key, out product, out osVer);
            NativeDevice.TryGetFreeDiskSpaceBytes(key, out freeBytes);
        }

        var cap = ComputeAdaptiveInstalldConcurrency(isNet, product, osVer, freeBytes, MaxParallelInstallsPerDevice);
        _installdCaps[key] = (cap, now);
        AppLog.Info($"FastInstall: adaptive installd concurrency for {(key.Length > 8 ? key[..8] + "…" : key)} = {cap} " +
                    $"(net={isNet}, product={product}, ios={osVer}, freeMB={(freeBytes >= 0 ? freeBytes / (1024 * 1024) : -1)})");
        return cap;
    }

    private SemaphoreSlim BundleLock(string udid, string bundleId) =>
        _bundleLocks.GetOrAdd($"{udid}|{bundleId}", _ => new SemaphoreSlim(1, 1));

    /// <summary>How often the copy phase reports, since the tool itself says nothing.</summary>
    private static readonly TimeSpan CopyTick = TimeSpan.FromMilliseconds(500);

    [GeneratedRegex(@"(\d{1,3})\s*%")]
    private static partial Regex PercentRegex();

    [GeneratedRegex("\"([^\"]*)\"")]
    private static partial Regex QuotedRegex();

    public InstallService(ToolLocator tools, ProcessRunner runner, DeviceService? deviceService = null)
    {
        _tools = tools;
        _runner = runner;
        _deviceService = deviceService;
    }

    /// <summary>
    /// Installs an IPA on the device, reporting the three real phases: local preparation,
    /// the upload to the device, and the device-side install.
    ///
    /// Output is read character by character rather than line by line. ideviceinstaller
    /// draws its status with a carriage return and no newline ("\rInstall: Complete (40%)"),
    /// so a line-oriented reader receives NOTHING until the process exits — which is why
    /// the install used to sit on its first message and then jump straight to finished.
    ///
    /// Up to <see cref="MaxParallelInstallsPerDevice"/> installs run at once on one device,
    /// and separate devices are unconstrained; the same app is never installed twice
    /// concurrently.
    /// </summary>
    /// <param name="deviceAppleId">
    /// Apple ID the target device is signed in to, when it is known. Used to refuse an archive
    /// licensed to somebody else before it is pushed. Optional because modern iOS usually hides
    /// this, and a check that cannot be made must not become a check that guesses.
    /// </param>
    /// <param name="bundleId">
    /// Bundle id of the app, used only to keep two installs of the same app from overlapping.
    /// Falls back to the archive path when unknown, which is the same app in practice.
    /// </param>
    public async Task<InstallResult> InstallAsync(
        string udid,
        string ipaPath,
        IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default,
        string? deviceAppleId = null,
        string? bundleId = null,
        bool allowAccountMismatch = false,
        bool skipLicenseCheck = false)
    {
        if (!File.Exists(ipaPath))
            return InstallResult.Fail($"IPA file not found: {ipaPath}");

        long totalBytes = 0;
        try { totalBytes = new FileInfo(ipaPath).Length; } catch { /* size is cosmetic */ }

        var useFastMode = FastInstallFormat;
        string? preparedOptionsXml = null;
        long zipMs = 0;

        if (!skipLicenseCheck)
        {
            // ---- Phase 0: is this archive even licensed? --------------------------------
            // In fast mode, inspect ZIP ONCE and reuse the extracted FairPlay metadata to build
            // client_options XML without re-opening the archive inside _installdLocks.
            IpaLicenseReport license;
            if (useFastMode)
            {
                var zipSw = System.Diagnostics.Stopwatch.StartNew();
                var inspection = IpaLicense.InspectAndBuildClientOptionsCached(ipaPath);
                zipMs = zipSw.ElapsedMilliseconds;
                license = inspection.License;
                preparedOptionsXml = inspection.ClientOptionsXml;
            }
            else
            {
                license = IpaLicense.Inspect(ipaPath);
            }
            AppLog.Info($"Install licence check: {license.Describe()}");

            if (license.IsDefinitelyUnlicensed)
            {
                return InstallResult.NoLicense(
                    $"IPA has no FairPlay licence ({license.Describe()})");
            }

            if (!string.IsNullOrWhiteSpace(deviceAppleId)
                && !string.IsNullOrWhiteSpace(license.AppleId)
                && !string.Equals(license.AppleId, deviceAppleId, StringComparison.OrdinalIgnoreCase))
            {
                if (allowAccountMismatch)
                {
                    AppLog.Info($"Installing despite account mismatch (allowed): IPA is licensed to {license.AppleId}, " +
                                $"device is signed in as {deviceAppleId}");
                }
                else
                {
                    AppLog.Warn($"Install refused: IPA is licensed to {license.AppleId}, " +
                                $"device is signed in as {deviceAppleId}");
                    return InstallResult.WrongAccount(license.AppleId!, deviceAppleId!);
                }
            }

            if (license.IsPartiallyLicensed)
            {
                AppLog.Warn("IPA is missing the blob its manifest names for the main binary; " +
                            $"it may not launch: {license.Describe()}");
            }
        }
        else
        {
            AppLog.Info($"Install licence check skipped (custom signed IPA): {Path.GetFileName(ipaPath)}");
        }

        // Bundle gate taken first everywhere, so the same app never overlaps on one device.
        var bundleLock = BundleLock(udid, bundleId ?? ipaPath);
        await bundleLock.WaitAsync(ct).ConfigureAwait(false);
        _deviceService?.MarkDeviceBusy(udid);

        try
        {
            // ---- Fast path: Native 2-stage AFC || installd pipeline ------------------
            // Uploads directly from ipaPath over 512 KiB AFC chunks (zero local copy)
            // while releasing the AFC lock before entering installd, so the next queued
            // app streams over USB while iOS unpacks and verifies this one.
            var nativeOutcome = useFastMode
                ? await TryInstallNativePipelinedFastAsync(
                    udid, ipaPath, totalBytes, progress, ct, preparedOptionsXml, zipMs).ConfigureAwait(false)
                : await TryInstallNativePipelinedAsync(
                    udid, ipaPath, totalBytes, progress, ct).ConfigureAwait(false);

            if (nativeOutcome is not null)
                return nativeOutcome;

            // ---- Fallback path: ideviceinstaller.exe CLI -----------------------------
            var deviceLock = DeviceLock(udid);
            await deviceLock.WaitAsync(ct).ConfigureAwait(false);

            string installPath = ipaPath;
            string? stagedCopy = null;
            try
            {
                // ---- Phase 1: make sure the tool can open the file at all ----------------
                (installPath, stagedCopy) = await PrepareLocalPathAsync(
                    ipaPath, totalBytes, progress, ct).ConfigureAwait(false);

                // ---- Phases 2-4: install, then confirm it is actually there ---------------
                for (var attempt = 1; ; attempt++)
                {
                    var outcome = await RunInstallerAsync(
                        udid, installPath, totalBytes, progress, ct).ConfigureAwait(false);

                    if (!outcome.Success) return outcome;

                    // When installs are serialized (1 per device), installd does not drop
                    // sessions silently, so skip the extra ideviceinstaller -l roundtrip.
                    if (MaxParallelInstallsPerDevice <= 1)
                        return outcome;

                    var confirmed = await ConfirmInstalledAsync(udid, bundleId, ct).ConfigureAwait(false);
                    if (confirmed != false) return outcome;

                    if (attempt >= InstallAttempts)
                    {
                        AppLog.Warn($"Install of '{bundleId}' reported success {InstallAttempts} time(s) " +
                                    "but the device does not list it");
                        return InstallResult.Missing(
                            $"installer reported success, but {bundleId} is not on the device");
                    }

                    AppLog.Warn($"Install of '{bundleId}' reported success but the device does not " +
                                "list it; installing once more");
                }
            }
            finally
            {
                deviceLock.Release();
                if (stagedCopy is not null)
                {
                    try { File.Delete(stagedCopy); } catch { /* best effort */ }
                }
            }
        }
        finally
        {
            _deviceService?.UnmarkDeviceBusy(udid);
            bundleLock.Release();
        }
    }

    /// <summary>
    /// Attempts the native 2-stage AFC || installd pipeline.
    /// Returns an <see cref="InstallResult"/> when handled (success or definitive iOS error),
    /// or <c>null</c> when the caller should fall back to <c>ideviceinstaller.exe</c>.
    /// </summary>
    private async Task<InstallResult?> TryInstallNativePipelinedAsync(
        string udid,
        string ipaPath,
        long totalBytes,
        IProgress<InstallProgress>? progress,
        CancellationToken ct)
    {
        var stagingSlot = StagingSlot(udid);
        await stagingSlot.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            // Stage A: AFC upload (serialized per device for full USB throughput)
            NativeUploadResult upload;
            var afcLock = AfcLock(udid);
            await afcLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                upload = await _nativeInstaller.UploadToStagingAsync(
                    udid, ipaPath, totalBytes, progress, ct).ConfigureAwait(false);
            }
            finally
            {
                afcLock.Release();
            }

            if (!upload.Success)
            {
                if (upload.ShouldFallbackToCli)
                {
                    AppLog.Warn($"Native AFC staging fell back to CLI for {Path.GetFileName(ipaPath)}: {upload.Error}");
                    return null;
                }
                return InstallResult.Fail(upload.Error ?? "Native AFC upload failed");
            }

            // Stage B: installd (serialized per device — next IPA can upload over AFC right now!)
            NativeInstallOutcome install;
            var installdLock = InstalldLock(udid);
            await installdLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                install = await _nativeInstaller.InstallStagedAsync(
                    udid, upload.RemotePath!, ipaPath, totalBytes, progress, ct).ConfigureAwait(false);
            }
            finally
            {
                installdLock.Release();
            }

            if (install.Success)
            {
                NativeDevice.InvalidateDiskSpaceCache(udid);
                return InstallResult.Ok();
            }

            if (install.ShouldFallbackToCli)
            {
                AppLog.Warn($"Native installd fell back to CLI for {Path.GetFileName(ipaPath)}: {install.Error}");
                return null;
            }

            return InstallResult.Fail(install.Error ?? "Installation failed");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Native install pipeline exception, falling back to CLI: {ex.Message}");
            return null;
        }
        finally
        {
            stagingSlot.Release();
        }
    }

    /// <summary>
    /// Fast-mode (Stage 1 + Stage 2) native 2-stage pipeline:
    ///   - Byte-based /PublicStaging budget reading native com.apple.disk_usage (with fallback cap).
    ///   - Prepares client_options XML outside _installdLocks (parallel with AFC upload if needed).
    ///   - Reuses cached AFC session &amp; double-buffered async reads with scratch buffer.
    ///   - Uses adaptive installd concurrency (1 on Wi-Fi / old iPhone / iOS &lt; 15 / low disk; 2 otherwise).
    ///   - Runs TryDeleteStagedFile outside _installdLocks.
    ///   - Emits full phase timing breakdown in logs.
    /// </summary>
    private async Task<InstallResult?> TryInstallNativePipelinedFastAsync(
        string udid,
        string ipaPath,
        long totalBytes,
        IProgress<InstallProgress>? progress,
        CancellationToken ct,
        string? preparedOptionsXml,
        long zipMs)
    {
        var totalSw = System.Diagnostics.Stopwatch.StartNew();
        long freeDiskBytes = -1;
        if (!DeviceTransport.IsNetwork(udid))
            NativeDevice.TryGetFreeDiskSpaceBytes(udid, out freeDiskBytes);

        // If skipLicenseCheck bypassed Phase 0 inspection, prepare client_options XML in parallel
        // using the shared inspection cache so repeated installs never re-open the ZIP.
        Task<string>? optionsPrepTask = preparedOptionsXml is null
            ? Task.Run(() =>
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var xml = IpaLicense.InspectAndBuildClientOptionsCached(ipaPath).ClientOptionsXml;
                Interlocked.Exchange(ref zipMs, sw.ElapsedMilliseconds);
                return xml;
            }, ct)
            : null;
        if (optionsPrepTask is not null)
        {
            _ = optionsPrepTask.ContinueWith(
                t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        using var budgetLease = await StagingBudget(udid).AcquireAsync(totalBytes, freeDiskBytes, ct).ConfigureAwait(false);
        string? remotePathToCleanup = null;
        long cleanupMs = 0;

        try
        {
            // Stage A: AFC upload (always serialized per device for full USB throughput)
            NativeUploadResult upload;
            var afcLock = AfcLock(udid);
            await afcLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                upload = await _nativeInstaller.UploadToStagingAsync(
                    udid, ipaPath, totalBytes, progress, ct, fastMode: true).ConfigureAwait(false);
            }
            finally
            {
                afcLock.Release();
            }

            if (!upload.Success)
            {
                if (upload.ShouldFallbackToCli)
                {
                    AppLog.Warn($"Native AFC [fast] staging fell back to CLI for {Path.GetFileName(ipaPath)}: {upload.Error}");
                    return null;
                }
                return InstallResult.Fail(upload.Error ?? "Native AFC upload failed");
            }

            remotePathToCleanup = upload.RemotePath;

            // Ensure options XML is ready BEFORE entering _installdLocks.
            var optionsXml = preparedOptionsXml ?? await optionsPrepTask!.ConfigureAwait(false);

            // Stage B: installd (adaptive cap: 1 or 2 on newer USB devices)
            NativeInstallOutcome install;
            var installdLock = InstalldLock(udid);
            var installdCap = GetOrComputeFastInstalldCap(udid);
            await installdLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                install = await _nativeInstaller.InstallStagedAsync(
                    udid, upload.RemotePath!, ipaPath, totalBytes, progress, ct,
                    preparedOptionsXml: optionsXml,
                    deferCleanup: true).ConfigureAwait(false);
            }
            finally
            {
                installdLock.Release();
            }

            // Stage C: Cleanup staged file OUTSIDE _installdLocks so the next app starts installd immediately.
            if (!string.IsNullOrWhiteSpace(remotePathToCleanup))
            {
                var pathToDelete = remotePathToCleanup;
                remotePathToCleanup = null;
                if (!ct.IsCancellationRequested)
                {
                    var cleanupAfcLock = AfcLock(udid);
                    if (await cleanupAfcLock.WaitAsync(0, ct).ConfigureAwait(false))
                    {
                        try
                        {
                            cleanupMs = _nativeInstaller.TryDeleteStagedFile(udid, pathToDelete, tryReuseAfc: true);
                        }
                        finally
                        {
                            cleanupAfcLock.Release();
                        }
                    }
                    else
                    {
                        // AFC is busy uploading the next app — remove on a separate lightweight connection without blocking upload.
                        cleanupMs = _nativeInstaller.TryDeleteStagedFile(udid, pathToDelete, tryReuseAfc: false);
                    }
                }
                else
                {
                    // Cancelled: clean up asynchronously on a fresh lightweight handle so Cancel stays instant.
                    _ = Task.Run(() => _nativeInstaller.TryDeleteStagedFile(udid, pathToDelete, tryReuseAfc: false));
                }
            }

            AppLog.Info(
                $"Install timings [fast=true] {Path.GetFileName(ipaPath)}: " +
                $"T_zip={Volatile.Read(ref zipMs)}ms, T_afcOpen={upload.AfcOpenMs}ms, T_upload={upload.UploadMs}ms, " +
                $"T_instproxyOpen={install.InstProxyOpenMs}ms, T_installd={install.InstalldMs}ms, T_cleanup={cleanupMs}ms, " +
                $"partialWrites={upload.PartialWritesCount}, reusedAfc={upload.ReusedAfcSession}, " +
                $"installdCap={installdCap}, total={totalSw.ElapsedMilliseconds}ms");

            if (install.Success)
            {
                NativeDevice.InvalidateDiskSpaceCache(udid);
                return InstallResult.Ok();
            }

            if (install.ShouldFallbackToCli)
            {
                AppLog.Warn($"Native installd [fast] fell back to CLI for {Path.GetFileName(ipaPath)}: {install.Error}");
                return null;
            }

            return InstallResult.Fail(install.Error ?? "Installation failed");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Native install [fast] pipeline exception, falling back to CLI: {ex.Message}");
            return null;
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(remotePathToCleanup))
            {
                var pathToDelete = remotePathToCleanup;
                remotePathToCleanup = null;
                if (!ct.IsCancellationRequested)
                {
                    _nativeInstaller.TryDeleteStagedFile(udid, pathToDelete, tryReuseAfc: false);
                }
                else
                {
                    _ = Task.Run(() => _nativeInstaller.TryDeleteStagedFile(udid, pathToDelete, tryReuseAfc: false));
                }
            }
        }
    }

    /// <summary>
    /// How many times an install is attempted when the device keeps not listing the app.
    ///
    /// Two, not more: one retry clears the occasional dropped concurrent session, while a
    /// bundle that is still missing after that is failing for a reason repetition will not fix,
    /// and each attempt pushes the whole archive over the cable again.
    /// </summary>
    private const int InstallAttempts = 2;

    /// <summary>
    /// Whether the device lists <paramref name="bundleId"/>: true present, false absent,
    /// null when no useful answer could be had (unknown bundle id, or the listing failed).
    ///
    /// Null and false are deliberately different. <see cref="GetInstalledBundleIdsAsync"/>
    /// swallows its errors and returns an empty set, so treating "nothing came back" as
    /// "not installed" would fail perfectly good installs whenever the cable hiccupped.
    /// </summary>
    private async Task<bool?> ConfirmInstalledAsync(
        string udid, string? bundleId, CancellationToken ct)
    {
        // The fallback for an unknown bundle id is the archive path, which the device will
        // never report; the dot test keeps that from being read as a missing app.
        if (string.IsNullOrWhiteSpace(bundleId) || !bundleId.Contains('.')) return null;

        var sawUsableListing = false;

        // Polled rather than asked once: installd finishes registering the bundle shortly
        // after ideviceinstaller exits, so an immediate listing can legitimately miss an app
        // that is on its way in.
        for (var probe = 0; probe < ConfirmProbes; probe++)
        {
            await Task.Delay(ConfirmProbeDelay, ct).ConfigureAwait(false);

            var installed = await GetInstalledBundleIdsAsync(udid, ct).ConfigureAwait(false);
            if (installed.Count == 0) continue;

            sawUsableListing = true;
            if (installed.Contains(bundleId)) return true;
        }

        return sawUsableListing ? false : null;
    }

    /// <summary>How many times the installed-apps listing is consulted before giving up.</summary>
    private const int ConfirmProbes = 3;

    /// <summary>Pause before each listing, to let installd register the new bundle.</summary>
    private static readonly TimeSpan ConfirmProbeDelay = TimeSpan.FromMilliseconds(1200);

    private static string DescribeDeviceConnectionFailure(string line)
    {
        if (line.Contains("Pairing dialog response pending", StringComparison.OrdinalIgnoreCase) || line.Contains("-19"))
            return "Unlock the device, tap Trust, enter the device passcode, and retry the installation.";
        if (line.Contains("Invalid HostID", StringComparison.OrdinalIgnoreCase) || line.Contains("-21"))
            return "The saved pairing record is no longer valid. Reconnect the device, tap Trust, and retry.";
        if (line.Contains("lockdownd", StringComparison.OrdinalIgnoreCase) || line.Contains("SSL", StringComparison.OrdinalIgnoreCase))
            return "The device connection was interrupted. Keep it unlocked, reconnect the USB cable, and retry.";
        return line;
    }

    /// <summary>
    /// Runs ideviceinstaller once and reports what it said. Knows nothing about retries or
    /// about whether the app really arrived — see <see cref="ConfirmInstalledAsync"/> for that.
    /// </summary>
    private async Task<InstallResult> RunInstallerAsync(
        string udid,
        string installPath,
        long totalBytes,
        IProgress<InstallProgress>? progress,
        CancellationToken ct)
    {
        {
            var failed = false;
            string? errorLine = null;
            string? licenseWarning = null;
            var copying = true;
            var phaseStart = DateTimeOffset.UtcNow;

            void ParseSegment(string segment)
            {
                var line = segment.Trim();
                if (line.Length == 0) return;

                var match = PercentRegex().Match(line);
                if (match.Success && int.TryParse(match.Groups[1].Value, out var pct))
                {
                    // The device is doing the work now, so the upload is over.
                    copying = false;
                    var status = line.Contains("Complete", StringComparison.OrdinalIgnoreCase)
                        ? "Complete"
                        : "Installing";
                    progress?.Report(new InstallProgress(
                        Math.Clamp(pct, 1, 100), status, totalBytes));
                }
                else if (line.Contains("Installing", StringComparison.OrdinalIgnoreCase))
                {
                    copying = false;
                    progress?.Report(new InstallProgress(0, "Installing", totalBytes));
                }
                else if (line.Contains("DONE", StringComparison.Ordinal))
                {
                    // "Copying '…' to device... DONE." — the upload finished, and the
                    // device has not started reporting yet.
                    copying = false;
                    progress?.Report(new InstallProgress(0, "Installing", totalBytes));
                }
                else if (line.Contains("Complete", StringComparison.OrdinalIgnoreCase))
                {
                    copying = false;
                    progress?.Report(new InstallProgress(100, "Complete", totalBytes));
                }

                // ideviceinstaller announces a missing licence as a WARNING and then carries
                // on to install the app anyway and exit 0:
                //
                //     WARNING: could not locate iTunesMetadata.plist in archive!
                //     WARNING: could not locate Payload/X.app/SC_Info/X.sinf in archive!
                //
                // Only ERROR and "failed" were examined before, so these lines were dropped on
                // the floor and the install was reported as a success. The app on the phone
                // then would not open, and nothing anywhere said why — the tool had in fact
                // said so all along.
                if (line.Contains("WARNING", StringComparison.OrdinalIgnoreCase) &&
                    (line.Contains("sinf", StringComparison.OrdinalIgnoreCase) ||
                     line.Contains("iTunesMetadata", StringComparison.OrdinalIgnoreCase)))
                {
                    licenseWarning = line;
                    AppLog.Warn($"ideviceinstaller: {line}");
                    return;
                }

                if (line.Contains("ERROR", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("Pairing dialog response pending", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("Invalid HostID", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("Could not connect to lockdownd", StringComparison.OrdinalIgnoreCase))
                {
                    failed = true;
                    // Keep the first concrete failure. Later generic cleanup lines must not
                    // overwrite the actionable pairing/lockdown reason shown to the user.
                    errorLine ??= DescribeDeviceConnectionFailure(line);
                }
            }

            // ---- Phase 2 heartbeat ---------------------------------------------------
            // ideviceinstaller's first act is to upload the IPA to the device, and it
            // prints absolutely nothing while doing so — on a 500 MB app that is minutes
            // of silence. Report elapsed time and the size being sent, so the screen
            // shows work in progress instead of one frozen message.
            using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var heartbeat = Task.Run(async () =>
            {
                try
                {
                    while (!heartbeatCts.IsCancellationRequested)
                    {
                        await Task.Delay(CopyTick, heartbeatCts.Token).ConfigureAwait(false);
                        if (!copying) break;
                        progress?.Report(new InstallProgress(
                            0, "Copying", totalBytes, DateTimeOffset.UtcNow - phaseStart));
                    }
                }
                catch (OperationCanceledException) { /* install finished */ }
            }, CancellationToken.None);

            progress?.Report(new InstallProgress(0, "Copying", totalBytes));

            // Bundled ideviceinstaller (libimobiledevice 1.x) selects the mode via a
            // flag: -i/--install ARCHIVE (NOT an "install" subcommand). Using a
            // subcommand caused "ERROR: No mode/command was supplied."
            var result = await _runner.RunStreamingAsync(
                _tools.IdeviceInstallerPath,
                DeviceTransport.TargetArgs(udid, "-i", installPath),
                onSegment: ParseSegment,
                ct: ct).ConfigureAwait(false);

            heartbeatCts.Cancel();
            try { await heartbeat.ConfigureAwait(false); } catch { /* nothing to salvage */ }

            if (result.Success && !failed)
            {
                // The install itself worked, but the installer told us it had no licence to
                // hand over, so the app on the home screen will not start. Reporting this as
                // a success is what made the failure invisible; it is surfaced as a licence
                // problem instead, which is what it is.
                if (licenseWarning is not null)
                    return InstallResult.NoLicense(licenseWarning);

                return InstallResult.Ok();
            }

            return InstallResult.Fail(errorLine ?? Truncate(result.CombinedOutput) ?? "Installation failed");
        }
    }

    // ─────────────────────────── uninstalling ───────────────────────────

    /// <summary>
    /// Uninstalls an app from the connected device via <c>ideviceinstaller -U BUNDLE_ID</c>.
    /// Serialized per-bundle and per-device using the exact same lock order as
    /// <see cref="InstallAsync"/> so concurrent operations cannot collide.
    /// </summary>
    public async Task<UninstallResult> UninstallAsync(
        string udid,
        string bundleId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(udid) || string.IsNullOrWhiteSpace(bundleId))
            return UninstallResult.Fail("Device UDID and bundle identifier are required.");

        if (!File.Exists(_tools.IdeviceInstallerPath))
            return UninstallResult.Fail("ideviceinstaller tool was not found.");

        var bundleLock = BundleLock(udid, bundleId);
        await bundleLock.WaitAsync(ct).ConfigureAwait(false);

        // Include InstalldLock in strict lock order (BundleLock -> InstalldLock -> DeviceLock)
        // so uninstalls cannot collide with native instproxy_install sessions.
        var installdLock = InstalldLock(udid);
        try
        {
            await installdLock.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            bundleLock.Release();
            throw;
        }

        var deviceLock = DeviceLock(udid);
        try
        {
            await deviceLock.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            installdLock.Release();
            bundleLock.Release();
            throw;
        }

        try
        {
            var result = await _runner.RunStreamingAsync(
                _tools.IdeviceInstallerPath,
                DeviceTransport.TargetArgs(udid, "-U", bundleId),
                onSegment: null,
                ct: ct).ConfigureAwait(false);

            var failure = ParseUninstallFailure(result.CombinedOutput);
            if (result.Success && failure is null)
            {
                TryDeleteCachedIcon(Path.Combine(DeviceIconCacheFolder(udid), SanitizeCacheKey(bundleId) + ".png"));
                AppLog.Info($"Uninstalled '{bundleId}' from device {udid}");
                return UninstallResult.Ok();
            }

            var message = failure ?? Truncate(result.CombinedOutput) ?? "Uninstallation failed";
            AppLog.Warn($"Uninstall of '{bundleId}' on {udid} failed: {message}");
            return UninstallResult.Fail(message);
        }
        finally
        {
            deviceLock.Release();
            installdLock.Release();
            bundleLock.Release();
        }
    }

    /// <summary>
    /// Extracts an actionable failure message from <c>ideviceinstaller -U</c> output,
    /// or returns null when the output contains no error markers.
    /// </summary>
    public static string? ParseUninstallFailure(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;

        foreach (var rawLine in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;

            if (line.Contains("ERROR", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Pairing dialog response pending", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Invalid HostID", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Could not connect to lockdownd", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("No device found", StringComparison.OrdinalIgnoreCase))
            {
                return DescribeDeviceConnectionFailure(line);
            }
        }

        return null;
    }

    // ─────────────────────────── local preparation ───────────────────────────

    /// <summary>
    /// Returns a path ideviceinstaller can definitely open, plus the throwaway file to
    /// delete afterwards (null when the original path was used directly).
    ///
    /// ideviceinstaller takes the archive path as bytes and hands it to libzip, and the
    /// bundled Windows build does NOT interpret those bytes in the system code page.
    ///
    /// This was previously "safe if the path converts to the ANSI code page", on the theory
    /// that the tool would read it back the same way. A Russian Windows disproves that:
    /// CP1251 encodes Cyrillic exactly, so the check passed, the path was handed over
    /// unchanged, and the install died on a path that is perfectly legal on disk:
    ///
    ///     ERROR: zip_open: C:\Users\User\Desktop\iPa ...\MAX 26.17.3.ipa: 18
    ///
    /// (18 is ZIP_ER_INVAL. That the tool echoed the Cyrillic back as single high bytes is
    /// what shows it received the CP1251 form intact and still could not open it.)
    ///
    /// So the code page cannot be consulted to answer this: what a byte means depends on
    /// the tool's build, not on this machine's settings. Only pure ASCII, where every
    /// encoding agrees, is treated as safe. The reason that check was loosened in the first
    /// place was the cost of copying a 1 GB IPA before every install — but the hard link
    /// below already removes that cost, so being strict here is nearly free.
    /// </summary>
    private static async Task<(string path, string? staged)> PrepareLocalPathAsync(
        string ipaPath, long totalBytes, IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        if (IsEncodingSafePath(ipaPath)) return (ipaPath, null);

        var stageRoot = FindEncodingSafeStageRoot(ipaPath);
        if (stageRoot is null)
        {
            // Nowhere ASCII to put it. Handing over the original path is what we would have
            // done anyway; say so plainly, because the install is about to fail on it.
            AppLog.Warn("No ASCII-safe folder available to stage the IPA; " +
                        "passing the original path, which the installer may refuse.");
            return (ipaPath, null);
        }

        try
        {
            Directory.CreateDirectory(stageRoot);
            var dest = Path.Combine(stageRoot, $"{Guid.NewGuid():N}.ipa");

            if (CreateHardLinkW(dest, ipaPath, IntPtr.Zero))
            {
                AppLog.Info($"IPA path is not ASCII; linked to {dest}");
                return (dest, dest);
            }

            // Different volume, or a filesystem without hard links: copy, and report it,
            // because a silent several-hundred-megabyte copy is exactly the kind of pause
            // that reads as a hang.
            AppLog.Info($"IPA path is not ASCII and cannot be linked; copying to {dest}");
            await CopyWithProgressAsync(ipaPath, dest, totalBytes, progress, ct).ConfigureAwait(false);
            return (dest, dest);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLog.Warn($"Failed to stage IPA to an ASCII path, using original: {ex.Message}");
            return (ipaPath, null);
        }
    }

    /// <summary>Copies a file in chunks, reporting real percentage as it goes.</summary>
    private static async Task CopyWithProgressAsync(
        string source, string dest, long totalBytes,
        IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        const int bufferSize = 1024 * 1024;
        var started = DateTimeOffset.UtcNow;

        await using var input = new FileStream(
            source, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, useAsync: true);
        await using var output = new FileStream(
            dest, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize, useAsync: true);

        var buffer = new byte[bufferSize];
        long copied = 0;
        var lastReport = DateTimeOffset.MinValue;

        while (true)
        {
            var read = await input.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0) break;

            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            copied += read;

            var now = DateTimeOffset.UtcNow;
            if (totalBytes > 0 && now - lastReport >= CopyTick)
            {
                lastReport = now;
                progress?.Report(new InstallProgress(
                    copied * 100.0 / totalBytes, "Preparing", totalBytes, now - started));
            }
        }
    }

    /// <summary>
    /// Picks a folder for the staged copy whose own path is ASCII — staging into
    /// "C:\Users\Вася\AppData\Local\Temp" would just relocate the problem.
    ///
    /// Ordered so the first candidate is normally on the system drive, the same volume as
    /// Desktop and Downloads where IPAs actually live, because a hard link only works
    /// within one volume; failing that we still try, and fall back to a copy.
    /// </summary>
    private static string? FindEncodingSafeStageRoot(string sourcePath)
    {
        var candidates = new List<string>(4);

        void Add(string? root, params string[] parts)
        {
            if (string.IsNullOrWhiteSpace(root)) return;
            try { candidates.Add(Path.Combine(new[] { root }.Concat(parts).ToArray())); }
            catch { /* an unusable root is simply not a candidate */ }
        }

        Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments), "IPAStudio", "stage");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "IPAStudio", "stage");
        // Same volume as the IPA, so the hard link can succeed even for a D: drive.
        Add(Path.GetPathRoot(Path.GetFullPath(sourcePath)), "IPAStudio", "stage");
        Add(Path.GetTempPath(), "IPAStudio-stage");

        foreach (var candidate in candidates)
            if (IsEncodingSafePath(candidate))
                return candidate;

        return null;
    }

    /// <summary>
    /// True when every byte of the path means the same thing to any tool that reads it,
    /// which in practice means pure ASCII. See PrepareLocalPathAsync for why the system
    /// code page deliberately plays no part in this decision.
    /// </summary>
    private static bool IsEncodingSafePath(string path)
    {
        foreach (var c in path)
            if (c > 127) return false;
        return true;
    }

    // DllImport rather than LibraryImport: the source-generated variant demands
    // AllowUnsafeBlocks for the whole project, which is a large permission to grant for
    // one tiny call.
    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string newFile, string existingFile, IntPtr securityAttributes);

    // ─────────────────────────── listing installed apps ───────────────────────────

    /// <summary>
    /// Returns bundle IDs of apps installed on the device
    /// (ideviceinstaller -u UDID list, lines: "bundleid, \"version\", \"name\"").
    /// </summary>
    public async Task<IReadOnlySet<string>> GetInstalledBundleIdsAsync(string udid, CancellationToken ct = default)
    {
        var bundleIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var result = await _runner.RunAsync(
                _tools.IdeviceInstallerPath,
                DeviceTransport.TargetArgs(udid, "-l"),
                closeStdin: true,
                quiet: true,
                ct: ct).ConfigureAwait(false);

            foreach (var line in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var idx = line.IndexOf(',');
                var candidate = (idx > 0 ? line[..idx] : line).Trim();
                if (candidate.Contains('.') && !candidate.Contains(' '))
                    bundleIds.Add(candidate);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            // Device disconnected or tool failure; return what we have.
        }
        return bundleIds;
    }

    /// <summary>
    /// Lists the user-installed apps on the device with their display names and versions.
    ///
    /// Asks for XML output rather than parsing the plain listing: the plain format is
    /// comma separated with quoted fields, which breaks on the many app names that
    /// contain a comma or a quote. The XML is a plist array of dictionaries.
    /// </summary>
    /// <summary>
    /// Fetches home-screen icons for the given bundle identifiers as PNG bytes.
    ///
    /// The icons come from SpringBoard over its own lockdown service, which is the only
    /// source for them: ideviceinstaller reports names and versions but no artwork, so the
    /// list previously had nothing to show and fell back to a letter tile for every row.
    ///
    /// One service session serves the whole list, because starting it costs a lockdown
    /// handshake and doing that per app would take longer than the listing itself. Bundles
    /// SpringBoard has no icon for are simply absent from the result; the caller keeps its
    /// letter tile for those. Errors are swallowed for the same reason: artwork is a nicety
    /// and must never take the app list down with it.
    ///
    /// Artwork already read from this device is served from disk, and only the bundles missing
    /// from the cache are asked of SpringBoard. Every visit to the device list used to re-read
    /// all of them — one round trip each, a few hundred on a full phone — which is what made
    /// the list fill in slowly for apps that had been on screen a minute earlier. When every
    /// icon is cached the device is not opened at all.
    /// </summary>
    public Task<Dictionary<string, byte[]>> GetAppIconsAsync(
        string udid, IReadOnlyList<string> bundleIds, CancellationToken ct = default)
        => Task.Run(() =>
        {
            var icons = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            if (bundleIds.Count == 0) return icons;

            var cacheFolder = DeviceIconCacheFolder(udid);

            // Read the cache first so a device that is busy, locked or unplugged still shows
            // the artwork it showed last time.
            var missing = new List<string>();
            foreach (var bundleId in bundleIds)
            {
                ct.ThrowIfCancellationRequested();

                if (TryReadCachedIcon(cacheFolder, bundleId) is { } cached)
                    icons[bundleId] = cached;
                else
                    missing.Add(bundleId);
            }

            var fromCache = icons.Count;
            var fetched = 0;

            if (missing.Count > 0)
            {
                try
                {
                    NativeDevice.EnsureLoaded();

                    var sb = LibiMobileDevice.Instance.SpringBoardServices;

                    if (NativeDevice.Open(udid, out var device) != iDeviceError.Success)
                        return icons;

                    using (device)
                    {
                        if (sb.sbservices_client_start_service(device, out var client, "IPAStudio")
                            != SpringBoardServicesError.Success)
                        {
                            AppLog.Info("icons: SpringBoard did not accept a connection");
                            return icons;
                        }

                        using (client)
                        {
                            var deadline = System.Diagnostics.Stopwatch.StartNew();
                            foreach (var bundleId in missing)
                            {
                                ct.ThrowIfCancellationRequested();
                                if (deadline.Elapsed > TimeSpan.FromSeconds(25))
                                {
                                    AppLog.Warn($"icons: stopped after 25s ({fetched} fetched, {missing.Count - fetched} remaining)");
                                    break;
                                }

                                var data = IntPtr.Zero;
                                ulong size = 0;
                                if (sb.sbservices_get_icon_pngdata(client, bundleId, ref data, ref size)
                                        != SpringBoardServicesError.Success
                                    || data == IntPtr.Zero || size == 0)
                                    continue;

                                try
                                {
                                    var bytes = new byte[size];
                                    Marshal.Copy(data, bytes, 0, (int)size);
                                    icons[bundleId] = bytes;
                                    fetched++;
                                    TryWriteCachedIcon(cacheFolder, bundleId, bytes);
                                }
                                finally
                                {
                                    // Allocated by the native library on every success, so it is
                                    // freed here rather than at the end: on a full device this loop
                                    // runs a few hundred times.
                                    Marshal.FreeHGlobal(data);
                                }
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    AppLog.Info($"icons: could not read app icons ({ex.Message})");
                }
            }

            AppLog.Info(
                $"icons: {icons.Count} of {bundleIds.Count} apps have artwork " +
                $"({fromCache} from cache, {fetched} read from the device)");

            return icons;
        }, ct);

    /// <summary>Returns the cached PNG icon file path for a device app if it exists and is valid, or null.</summary>
    public string? GetCachedDeviceIconPath(string? udid, string? bundleId)
    {
        if (string.IsNullOrWhiteSpace(udid) || string.IsNullOrWhiteSpace(bundleId)) return null;
        var path = Path.Combine(DeviceIconCacheFolder(udid), SanitizeCacheKey(bundleId) + ".png");
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = File.OpenRead(path);
            var header = new byte[9];
            return stream.Read(header, 0, 9) == 9 && IsPng(header) ? path : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Where this device's cached artwork lives. One folder per device.</summary>
    private string DeviceIconCacheFolder(string? udid)
        => Path.Combine(_tools.DeviceIconCacheFolder, SanitizeCacheKey(udid));

    /// <summary>
    /// The cached PNG for this bundle id, or null when it was never read, is empty, or is not
    /// a PNG any more.
    ///
    /// The signature is checked rather than trusted: a write interrupted by a crash or a full
    /// disk leaves a truncated file behind, and returning that would replace the icon with a
    /// permanently broken tile. A file that fails the check is deleted so the next listing
    /// reads it from the device again.
    /// </summary>
    private static byte[]? TryReadCachedIcon(string folder, string bundleId)
    {
        var path = Path.Combine(folder, SanitizeCacheKey(bundleId) + ".png");

        try
        {
            if (!File.Exists(path)) return null;

            var bytes = File.ReadAllBytes(path);
            if (IsPng(bytes)) return bytes;

            TryDeleteCachedIcon(path);
            return null;
        }
        catch
        {
            // An unreadable cache entry is a cache miss, never a failure.
            return null;
        }
    }

    /// <summary>
    /// Stores the artwork for this bundle id.
    ///
    /// Written to a temporary name and then moved into place, so an interrupted write cannot
    /// leave a half-file where a valid icon is expected. Failures are ignored: not caching an
    /// icon costs one more round trip next time, which is far cheaper than failing the list.
    /// </summary>
    private static void TryWriteCachedIcon(string folder, string bundleId, byte[] png)
    {
        if (png.Length == 0 || !IsPng(png)) return;

        var path = Path.Combine(folder, SanitizeCacheKey(bundleId) + ".png");
        var temporary = path + ".tmp";

        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(temporary, png);
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            TryDeleteCachedIcon(temporary);
        }
    }

    private static void TryDeleteCachedIcon(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    /// <summary>True when these bytes start with the PNG signature.</summary>
    private static bool IsPng(byte[] bytes)
        => bytes.Length > 8
           && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
           && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A;

    /// <summary>
    /// A device udid or bundle identifier reduced to a safe file name.
    ///
    /// Bundle identifiers are dotted names and udids are hex, so this is normally a no-op —
    /// but a name from a device is untrusted input, and one stray separator in it would write
    /// outside the cache folder.
    /// </summary>
    private static string SanitizeCacheKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "unknown";

        var builder = new StringBuilder(key.Length);
        foreach (var ch in key)
        {
            builder.Append(
                char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_' ? ch : '_');
        }

        // Long enough for any real identifier, short enough to stay inside MAX_PATH once the
        // cache folder and extension are added.
        var safe = builder.ToString();
        return safe.Length <= 120 ? safe : safe[..120];
    }

    public async Task<IReadOnlyList<InstalledApp>> GetInstalledAppsAsync(
        string udid, CancellationToken ct = default)
    {
        var result = await BrowseAsync(udid, ct).ConfigureAwait(false);
        var xml = ExtractPlist(result.StdOut);

        if (xml is null)
        {
            // Fall back to the plain listing rather than showing an empty device: names
            // are less exact there, but "no apps" would be plainly wrong.
            AppLog.Warn("ideviceinstaller gave no XML listing; falling back to the plain list");
            return ParsePlainListing(
                result.StdOut.Length > 0 ? result.StdOut : await PlainListAsync(udid, ct).ConfigureAwait(false));
        }

        List<InstalledApp> apps;
        try
        {
            apps = ParseListing(xml);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not parse the installed app list: {ex.Message}");
            return ParsePlainListing(result.StdOut).ToList();
        }

        // No second, attribute-filtered browse is attempted for the missing store ids.
        // ideviceinstaller has no option for requesting attributes: its "-a" is the archive
        // mode, so asking added "-a iTunesMetadata" to a listing command and the tool exited
        // with "A mode has already been supplied", printing its whole usage into our log on
        // every device that disclosed no ids - which is every modern one. It never once
        // returned an id. The catalog lookup by name is what recovers those apps instead.
        var withId = apps.Count(a => a.StoreItemId is > 0);
        AppLog.Info($"Device {udid}: {apps.Count} user apps, {withId} with a store id, " +
                    $"{apps.Count(a => a.StoreAccount is not null)} with a purchase account");

        // Without this line a device that discloses no ids is indistinguishable from a
        // parsing mistake on our side, and the download then fails much later with a
        // misleading "not on the App Store".
        if (withId == 0 && apps.Count > 0)
            AppLog.Warn("The device disclosed no store ids; downloads will resolve apps by bundle id");

        return apps
            .GroupBy(a => a.BundleId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Scans the connected device for offloaded / cloud-placeholder apps (apps showing a cloud
    /// icon on the Home Screen) and extracts the device owner's Apple ID from store metadata
    /// when available.
    ///
    /// Combines:
    ///   1. Standard <c>ideviceinstaller -l -o list_user -o xml</c> output (which includes
    ///      <c>IsDemotedApp</c> / <c>IsPlaceholder</c> entries on iOS 11+),
    ///   2. Native <c>installation_proxy</c> browse with <c>ShowDemotedApps</c> enabled, and
    ///   3. SpringBoard Home Screen icon layout (<c>sbservices_get_icon_state</c>) cross-checked
    ///      against installed user and system bundles to catch stubborn restore placeholders.
    /// </summary>
    private static readonly TimeSpan CloudCliTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CloudNativePassTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan CloudSpringBoardTimeout = TimeSpan.FromSeconds(15);

    private static async Task<(bool Completed, T Value)> TryRunNativeWithTimeoutAsync<T>(
        Func<T> work,
        TimeSpan timeout,
        string label,
        CancellationToken ct,
        Action<Task<T>>? onAbandoned = null)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        var task = Task.Run(work, CancellationToken.None);
        try
        {
            var value = await task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            return (true, value);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            onAbandoned?.Invoke(task);
            AppLog.Warn($"Cloud scan: {label} timed out after {timeout.TotalSeconds:0}s; skipping.");
            return (false, default!);
        }
        catch (OperationCanceledException)
        {
            onAbandoned?.Invoke(task);
            throw;
        }
    }

    public async Task<CloudScanDeviceResult> ScanCloudAppsAsync(
        string udid,
        CancellationToken ct = default,
        IProgress<CloudScanProgress>? progress = null)
    {
        const int totalSteps = 7;
        var allByBundle = new Dictionary<string, InstalledApp>(StringComparer.OrdinalIgnoreCase);

        var hasUserListing = false;
        var cliCount = 0;
        var lookupUserCount = 0;
        var browseUserCount = 0;
        var lookupAnyCount = 0;
        var sbAddedCount = 0;

        // 1. Standard ideviceinstaller XML listing (has full iTunesMetadata blobs).
        progress?.Report(new CloudScanProgress("L.OnDevice.Cloud.StageCli", 1, totalSteps, FoundAppsCount: 0));
        ProcessResult? cliResult = null;
        try
        {
            using var cliCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cliCts.CancelAfter(CloudCliTimeout);
            cliResult = await BrowseAsync(udid, cliCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            AppLog.Warn($"Cloud scan: ideviceinstaller timed out after {CloudCliTimeout.TotalSeconds:0}s; continuing with native instproxy.");
        }

        if (cliResult is not null)
        {
            var cliXml = ExtractPlist(cliResult.StdOut);
            if (cliXml is not null)
            {
                try
                {
                    var parsed = ParseListing(cliXml);
                    cliCount = parsed.Count;
                    foreach (var app in parsed)
                        MergeScannedApp(allByBundle, app);
                    hasUserListing = true;
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"Cloud scan: failed parsing ideviceinstaller XML ({ex.Message})");
                }
            }
            else
            {
                string plain = cliResult.StdOut;
                if (plain.Length == 0)
                {
                    try
                    {
                        using var plainCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        plainCts.CancelAfter(TimeSpan.FromSeconds(15));
                        plain = await PlainListAsync(udid, plainCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        AppLog.Warn("Cloud scan: plain app listing timed out; continuing with native instproxy.");
                    }
                }
                var parsed = ParsePlainListing(plain);
                cliCount = parsed.Count;
                foreach (var app in parsed)
                    MergeScannedApp(allByBundle, app);
                if (cliResult.Success || allByBundle.Count > 0)
                    hasUserListing = true;
            }
        }

        // 2. Native installation_proxy session: query User + Any with ShowPlaceholders=true
        // and ShowDemotedApps=true via both instproxy_lookup and instproxy_browse.
        // Each pass is individually time-bounded so a wedged iOS service never freezes the tab.
        var nativeListings = await QueryNativeCloudListingsAsync(udid, progress, totalSteps, () => allByBundle.Count, ct).ConfigureAwait(false);

        if (nativeListings.LookupUserXml is not null)
        {
            try
            {
                var parsed = ParseListing(nativeListings.LookupUserXml);
                lookupUserCount = parsed.Count;
                foreach (var app in parsed)
                    MergeScannedApp(allByBundle, app);
                hasUserListing = true;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Cloud scan: failed parsing native instproxy lookup (User) XML ({ex.Message})");
            }
        }

        if (nativeListings.BrowseUserXml is not null)
        {
            try
            {
                var parsed = ParseListing(nativeListings.BrowseUserXml);
                browseUserCount = parsed.Count;
                foreach (var app in parsed)
                    MergeScannedApp(allByBundle, app);
                hasUserListing = true;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Cloud scan: failed parsing native instproxy browse (User) XML ({ex.Message})");
            }
        }

        var systemBundles = nativeListings.SystemBundles;

        if (nativeListings.LookupAnyXml is not null)
        {
            try
            {
                var parsed = ParseListing(nativeListings.LookupAnyXml);
                foreach (var app in parsed)
                {
                    // From ApplicationType="Any", only merge non-Apple, non-system cloud placeholders
                    // so built-in Apple apps or system daemons never pollute the user app list.
                    if (!app.IsCloudPlaceholder) continue;
                    if (systemBundles.Contains(app.BundleId)) continue;
                    if (app.BundleId.StartsWith("com.apple.", StringComparison.OrdinalIgnoreCase)) continue;

                    MergeScannedApp(allByBundle, app);
                    lookupAnyCount++;
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Cloud scan: failed parsing native instproxy lookup (Any) XML ({ex.Message})");
            }
        }

        if (!hasUserListing)
            throw new InvalidOperationException("Could not read installed app listing from the connected device.");

        // 3. SpringBoard Home Screen icon layout fallback for restore placeholders that
        // installation_proxy does not expose at all on some iOS versions. Only run when at
        // least one user-app listing succeeded, otherwise installed apps would be misclassified.
        progress?.Report(new CloudScanProgress("L.OnDevice.Cloud.StageSpringBoard", 5, totalSteps, FoundAppsCount: allByBundle.Count));
        var sbXml = await TryReadSpringBoardIconStateXmlAsync(udid, ct).ConfigureAwait(false);
        if (sbXml is not null)
        {
            try
            {
                foreach (var iconApp in ParseSpringBoardIconState(sbXml))
                {
                    if (systemBundles.Contains(iconApp.BundleId))
                        continue;

                    if (allByBundle.ContainsKey(iconApp.BundleId))
                        continue;

                    allByBundle[iconApp.BundleId] = iconApp;
                    sbAddedCount++;
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Cloud scan: failed parsing SpringBoard icon state ({ex.Message})");
            }
        }

        var allUserApps = allByBundle.Values
            .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        var cloudApps = allUserApps
            .Where(a => a.IsCloudPlaceholder)
            .ToList();

        var ownerAppleId = DetectOwnerAppleId(cloudApps, allUserApps);

        AppLog.Info(
            $"Cloud scan {udid}: {cloudApps.Count} cloud app(s) out of {allUserApps.Count} user app(s) " +
            $"[cli={cliCount}, lookupUser={lookupUserCount}, browseUser={browseUserCount}, " +
            $"lookupAny={lookupAnyCount}, sb={sbAddedCount}]" +
            (ownerAppleId is not null ? $", owner Apple ID={ownerAppleId}" : ""));

        return new CloudScanDeviceResult
        {
            CloudApps = cloudApps,
            AllUserApps = allUserApps,
            DetectedOwnerAppleId = ownerAppleId,
        };
    }

    private static void MergeScannedApp(Dictionary<string, InstalledApp> map, InstalledApp candidate)
    {
        if (!map.TryGetValue(candidate.BundleId, out var existing))
        {
            map[candidate.BundleId] = candidate;
            return;
        }

        var merged = new InstalledApp
        {
            BundleId = existing.BundleId,
            Name = IsBetterName(candidate.Name, existing.BundleId, existing.Name) ? candidate.Name : existing.Name,
            Version = !string.IsNullOrWhiteSpace(existing.Version) ? existing.Version : candidate.Version,
            StoreItemId = existing.StoreItemId is > 0 ? existing.StoreItemId : candidate.StoreItemId,
            StoreAccount = existing.StoreAccount ?? candidate.StoreAccount,
            IsDemoted = existing.IsDemoted || candidate.IsDemoted,
            IsPlaceholder = existing.IsPlaceholder || candidate.IsPlaceholder,
            IsCloudPlaceholder = existing.IsCloudPlaceholder || candidate.IsCloudPlaceholder,
            PlaceholderFailureReason = existing.PlaceholderFailureReason ?? candidate.PlaceholderFailureReason,
        };
        map[candidate.BundleId] = merged;
    }

    private static bool IsBetterName(string candidateName, string bundleId, string existingName)
    {
        if (string.IsNullOrWhiteSpace(candidateName)) return false;
        if (string.IsNullOrWhiteSpace(existingName)) return true;
        if (string.Equals(existingName, bundleId, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(candidateName, bundleId, StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private sealed record NativeCloudListings(
        string? LookupUserXml,
        string? BrowseUserXml,
        string? LookupAnyXml,
        HashSet<string> SystemBundles);

    private async Task<NativeCloudListings> QueryNativeCloudListingsAsync(
        string udid,
        IProgress<CloudScanProgress>? progress,
        int totalSteps,
        Func<int> getFoundCount,
        CancellationToken ct)
    {
        var systemBundles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? lookupUserXml = null;
        string? browseUserXml = null;
        string? lookupAnyXml = null;

        try
        {
            NativeDevice.EnsureLoaded();
            var api = LibiMobileDevice.Instance;

            // Open lockdown + installation_proxy in a timed helper so USB hangs abort cleanly.
            var (opened, session) = await TryRunNativeWithTimeoutAsync<(iDeviceHandle Device, LockdownServiceDescriptorHandle Service, InstallationProxyClientHandle Client)?>(() =>
            {
                var openErr = NativeDevice.Open(udid, out var device);
                if (openErr != iDeviceError.Success)
                {
                    AppLog.Warn($"Cloud scan: NativeDevice.Open failed ({openErr})");
                    return null;
                }

                var lockErr = api.Lockdown.lockdownd_client_new_with_handshake(device, out var lockdown, "IPAStudio");
                if (lockErr != LockdownError.Success)
                {
                    device.Dispose();
                    AppLog.Warn($"Cloud scan: lockdownd handshake failed ({lockErr})");
                    return null;
                }

                LockdownServiceDescriptorHandle service;
                using (lockdown)
                {
                    var svcErr = api.Lockdown.lockdownd_start_service(
                        lockdown, "com.apple.mobile.installation_proxy", out service);
                    if (svcErr != LockdownError.Success)
                    {
                        device.Dispose();
                        AppLog.Warn($"Cloud scan: installation_proxy service start failed ({svcErr})");
                        return null;
                    }
                }

                var clientErr = api.InstallationProxy.instproxy_client_new(device, service, out var client);
                if (clientErr != InstallationProxyError.Success)
                {
                    service.Dispose();
                    device.Dispose();
                    AppLog.Warn($"Cloud scan: instproxy_client_new failed ({clientErr})");
                    return null;
                }

                return (device, service, client);
            }, CloudNativePassTimeout, "installation_proxy connect", ct, onAbandoned: t =>
            {
                _ = t.ContinueWith(done =>
                {
                    if (done.IsFaulted || done.IsCanceled || done.Result is not { } orphanedSession) return;
                    try { orphanedSession.Client.Dispose(); } catch { }
                    try { orphanedSession.Service.Dispose(); } catch { }
                    try { orphanedSession.Device.Dispose(); } catch { }
                }, TaskScheduler.Default);
            }).ConfigureAwait(false);

            if (!opened || session is null)
                return new NativeCloudListings(null, null, null, systemBundles);

            var (devHandle, svcHandle, clientHandle) = session.Value;
            var timedOut = false;
            var abandoned = false;

            void DeferHandleDisposal(Task abandonedTask)
            {
                abandoned = true;
                _ = abandonedTask.ContinueWith(_ =>
                {
                    try { clientHandle.Dispose(); } catch { }
                    try { svcHandle.Dispose(); } catch { }
                    try { devHandle.Dispose(); } catch { }
                }, TaskScheduler.Default);
            }

            try
            {
                ct.ThrowIfCancellationRequested();

                // Pass A: Lookup User + ShowPlaceholders + ShowDemotedApps
                progress?.Report(new CloudScanProgress("L.OnDevice.Cloud.StageNativeLookupUser", 2, totalSteps, FoundAppsCount: getFoundCount()));
                var (okA, resA) = await TryRunNativeWithTimeoutAsync(
                    () => TryInstproxyLookup(api, clientHandle, "User", showDemoted: true, showPlaceholders: true, CancellationToken.None),
                    CloudNativePassTimeout, "instproxy_lookup(User)", ct, DeferHandleDisposal).ConfigureAwait(false);
                if (!okA) { timedOut = true; }
                else
                {
                    lookupUserXml = resA;
                    if (lookupUserXml is null)
                    {
                        var (okA2, resA2) = await TryRunNativeWithTimeoutAsync(
                            () => TryInstproxyLookup(api, clientHandle, "User", showDemoted: false, showPlaceholders: true, CancellationToken.None),
                            CloudNativePassTimeout, "instproxy_lookup(User fallback)", ct, DeferHandleDisposal).ConfigureAwait(false);
                        if (!okA2) timedOut = true;
                        else lookupUserXml = resA2;
                    }
                }

                if (!timedOut)
                {
                    ct.ThrowIfCancellationRequested();
                    // Pass B: Browse User + ShowPlaceholders + ShowDemotedApps
                    progress?.Report(new CloudScanProgress("L.OnDevice.Cloud.StageNativeBrowseUser", 3, totalSteps, FoundAppsCount: getFoundCount()));
                    var (okB, resB) = await TryRunNativeWithTimeoutAsync(
                        () => TryInstproxyBrowse(api, clientHandle, "User", showDemoted: true, showPlaceholders: true, CancellationToken.None),
                        CloudNativePassTimeout, "instproxy_browse(User)", ct, DeferHandleDisposal).ConfigureAwait(false);
                    if (!okB) { timedOut = true; }
                    else
                    {
                        browseUserXml = resB;
                        if (browseUserXml is null)
                        {
                            var (okB2, resB2) = await TryRunNativeWithTimeoutAsync(
                                () => TryInstproxyBrowse(api, clientHandle, "User", showDemoted: true, showPlaceholders: false, CancellationToken.None),
                                CloudNativePassTimeout, "instproxy_browse(User fallback)", ct, DeferHandleDisposal).ConfigureAwait(false);
                            if (!okB2) timedOut = true;
                            else browseUserXml = resB2;
                        }
                    }
                }

                if (!timedOut)
                {
                    ct.ThrowIfCancellationRequested();
                    // Pass C: Lookup Any + ShowPlaceholders (catches placeholders whose ApplicationType != "User")
                    progress?.Report(new CloudScanProgress("L.OnDevice.Cloud.StageNativeLookupAny", 4, totalSteps, FoundAppsCount: getFoundCount()));
                    var (okC, resC) = await TryRunNativeWithTimeoutAsync(
                        () => TryInstproxyLookup(api, clientHandle, "Any", showDemoted: true, showPlaceholders: true, CancellationToken.None),
                        CloudNativePassTimeout, "instproxy_lookup(Any)", ct, DeferHandleDisposal).ConfigureAwait(false);
                    if (!okC) { timedOut = true; }
                    else
                    {
                        lookupAnyXml = resC;
                        if (lookupAnyXml is null)
                        {
                            var (okC2, resC2) = await TryRunNativeWithTimeoutAsync(
                                () => TryInstproxyLookup(api, clientHandle, "Any", showDemoted: false, showPlaceholders: true, CancellationToken.None),
                                CloudNativePassTimeout, "instproxy_lookup(Any fallback)", ct, DeferHandleDisposal).ConfigureAwait(false);
                            if (!okC2) timedOut = true;
                            else lookupAnyXml = resC2;
                        }
                    }
                }

                if (!timedOut)
                {
                    ct.ThrowIfCancellationRequested();
                    var (okSys, sysXml) = await TryRunNativeWithTimeoutAsync(
                        () => TryInstproxyBrowse(api, clientHandle, "System", showDemoted: false, showPlaceholders: false, CancellationToken.None),
                        CloudNativePassTimeout, "instproxy_browse(System)", ct, DeferHandleDisposal).ConfigureAwait(false);
                    if (okSys && sysXml is not null)
                    {
                        try
                        {
                            var doc = XDocument.Parse(sysXml);
                            foreach (var (dict, fallbackId) in ExtractListingAppDicts(doc))
                            {
                                var bundleId = PlistString(dict, "CFBundleIdentifier") ?? fallbackId;
                                if (!string.IsNullOrWhiteSpace(bundleId))
                                    systemBundles.Add(bundleId);
                            }
                        }
                        catch { /* ignore */ }
                    }
                }
            }
            finally
            {
                // Avoid disposing native handles that might still be referenced by a timed-out or cancelled call.
                // DeferHandleDisposal disposes them safely once the background native call actually returns.
                if (!timedOut && !abandoned)
                {
                    try { clientHandle.Dispose(); } catch { }
                    try { svcHandle.Dispose(); } catch { }
                    try { devHandle.Dispose(); } catch { }
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLog.Warn($"Cloud scan: native installation_proxy query failed ({ex.Message})");
        }

        return new NativeCloudListings(lookupUserXml, browseUserXml, lookupAnyXml, systemBundles);
    }

    private static string BuildInstproxyOptionsXml(string applicationType, bool showDemoted, bool showPlaceholders)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">");
        sb.AppendLine("<plist version=\"1.0\"><dict>");
        sb.Append("  <key>ApplicationType</key><string>")
          .Append(applicationType)
          .AppendLine("</string>");
        if (showDemoted)
            sb.AppendLine("  <key>ShowDemotedApps</key><true/>");
        if (showPlaceholders)
            sb.AppendLine("  <key>ShowPlaceholders</key><true/>");
        sb.AppendLine("</dict></plist>");
        return sb.ToString();
    }

    private static string? TryInstproxyBrowse(
        ILibiMobileDevice api,
        InstallationProxyClientHandle client,
        string applicationType,
        bool showDemoted,
        bool showPlaceholders,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var optXml = BuildInstproxyOptionsXml(applicationType, showDemoted, showPlaceholders);
        var optBytes = Encoding.UTF8.GetBytes(optXml);
        api.Plist.plist_from_xml(optXml, (uint)optBytes.Length, out var clientOptions);
        if (clientOptions.IsInvalid) return null;

        using (clientOptions)
        {
            var err = api.InstallationProxy.instproxy_browse(client, clientOptions, out var result);
            if (err != InstallationProxyError.Success || result.IsInvalid)
            {
                AppLog.Debug(() => $"instproxy_browse({applicationType}, demoted={showDemoted}, placeholders={showPlaceholders}) -> {err}");
                return null;
            }

            using (result)
            {
                return PlistHandleToUtf8Xml(result);
            }
        }
    }

    private static string? TryInstproxyLookup(
        ILibiMobileDevice api,
        InstallationProxyClientHandle client,
        string applicationType,
        bool showDemoted,
        bool showPlaceholders,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var optXml = BuildInstproxyOptionsXml(applicationType, showDemoted, showPlaceholders);
        var optBytes = Encoding.UTF8.GetBytes(optXml);
        api.Plist.plist_from_xml(optXml, (uint)optBytes.Length, out var clientOptions);
        if (clientOptions.IsInvalid) return null;

        using (clientOptions)
        {
            var err = api.InstallationProxy.instproxy_lookup(client, null!, clientOptions, out var result);
            if (err != InstallationProxyError.Success || result.IsInvalid)
            {
                AppLog.Debug(() => $"instproxy_lookup({applicationType}, demoted={showDemoted}, placeholders={showPlaceholders}) -> {err}");
                return null;
            }

            using (result)
            {
                return PlistHandleToUtf8Xml(result);
            }
        }
    }

    private async Task<string?> TryReadSpringBoardIconStateXmlAsync(string udid, CancellationToken ct)
    {
        var (ok, xml) = await TryRunNativeWithTimeoutAsync(() =>
        {
            try
            {
                NativeDevice.EnsureLoaded();
                var api = LibiMobileDevice.Instance;

                if (NativeDevice.Open(udid, out var device) != iDeviceError.Success)
                    return null;

                using (device)
                {
                    if (api.SpringBoardServices.sbservices_client_start_service(device, out var client, "IPAStudio")
                        != SpringBoardServicesError.Success)
                        return null;

                    using (client)
                    {
                        if (api.SpringBoardServices.sbservices_get_icon_state(client, out var state, "2")
                            != SpringBoardServicesError.Success || state.IsInvalid)
                            return null;

                        using (state)
                        {
                            return PlistHandleToUtf8Xml(state);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Debug(() => $"SpringBoard icon state skipped: {ex.Message}");
                return null;
            }
        }, CloudSpringBoardTimeout, "SpringBoard icon state", ct).ConfigureAwait(false);

        return ok ? xml : null;
    }

    private static string? PlistHandleToUtf8Xml(PlistHandle handle)
    {
        var ptr = IntPtr.Zero;
        uint len = 0;
        try
        {
            PlistNativeMethods.plist_to_xml(handle, out ptr, ref len);
            if (ptr == IntPtr.Zero || len == 0) return null;
            var bytes = new byte[len];
            Marshal.Copy(ptr, bytes, 0, (int)len);
            return Encoding.UTF8.GetString(bytes);
        }
        finally
        {
            if (ptr != IntPtr.Zero)
                PlistNativeMethods.plist_to_xml_free(ptr);
        }
    }

    /// <summary>
    /// Extracts app icons from SpringBoard's <c>sbservices_get_icon_state</c> plist XML.
    /// Filters out Apple system bundles (<c>com.apple.*</c>), web clips, bookmarks, and widgets.
    /// </summary>
    internal static IReadOnlyList<InstalledApp> ParseSpringBoardIconState(string xml)
    {
        var result = new List<InstalledApp>();
        if (string.IsNullOrWhiteSpace(xml)) return result;

        var doc = XDocument.Parse(xml);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dict in doc.Descendants("dict"))
        {
            var bundleId = PlistString(dict, "displayIdentifier") ?? PlistString(dict, "bundleIdentifier");
            if (string.IsNullOrWhiteSpace(bundleId) || !bundleId.Contains('.')) continue;
            if (bundleId.StartsWith("com.apple.", StringComparison.OrdinalIgnoreCase)) continue;

            var iconType = PlistString(dict, "iconType");
            if (!string.IsNullOrWhiteSpace(iconType) &&
                !string.Equals(iconType, "app", StringComparison.OrdinalIgnoreCase))
                continue;

            if (PlistString(dict, "widgetIdentifier") is not null ||
                PlistString(dict, "webClipURL") is not null)
                continue;

            if (!seen.Add(bundleId)) continue;

            var name = PlistString(dict, "displayName") ?? bundleId;
            result.Add(new InstalledApp
            {
                BundleId = bundleId,
                Name = name,
                IsPlaceholder = true,
                IsCloudPlaceholder = true,
            });
        }

        return result;
    }

    /// <summary>
    /// Picks the most likely device owner Apple ID from app store-purchase metadata,
    /// prioritizing cloud/offloaded apps first and falling back to all user apps.
    /// </summary>
    internal static string? DetectOwnerAppleId(
        IEnumerable<InstalledApp> cloudApps,
        IEnumerable<InstalledApp> allApps)
    {
        static string? MostFrequentEmail(IEnumerable<InstalledApp> apps) =>
            apps.Select(a => a.StoreAccount?.Trim())
                .Where(e => !string.IsNullOrWhiteSpace(e) && e!.Contains('@') && !e.Contains(' '))
                .GroupBy(e => e!, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .Select(g => g.First())
                .FirstOrDefault();

        return MostFrequentEmail(cloudApps) ?? MostFrequentEmail(allApps);
    }

    /// <summary>
    /// One installation_proxy browse, returning whatever the device reports by default.
    ///
    /// There is no attribute filter to pass: ideviceinstaller exposes no such option, and the
    /// letter that looks like one ("-a") selects the archive mode instead.
    /// </summary>
    private Task<ProcessResult> BrowseAsync(string udid, CancellationToken ct)
    {
        var args = DeviceTransport.TargetArgs(udid, "-l", "-o", "list_user", "-o", "xml");
        return _runner.RunAsync(_tools.IdeviceInstallerPath, args, closeStdin: true, ct: ct);
    }

    /// <summary>Start of the plist inside a tool's chatter, or null if there is none.</summary>
    private static string? ExtractPlist(string stdout)
    {
        var start = stdout.IndexOf("<?xml", StringComparison.Ordinal);
        if (start < 0) start = stdout.IndexOf("<plist", StringComparison.Ordinal);
        return start < 0 ? null : stdout[start..];
    }

    /// <summary>Apps described by an ideviceinstaller or instproxy XML listing.</summary>
    internal static List<InstalledApp> ParseListing(string xml)
    {
        var apps = new List<InstalledApp>();
        var doc = XDocument.Parse(xml);

        var appEntries = ExtractListingAppDicts(doc);

        // Only infer an offloaded app from a missing Path when the listing itself reports
        // Paths for normal apps (keeps synthetic/minimal XMLs from being misclassified).
        var hasAnyPath = appEntries.Any(e => PlistString(e.Dict, "Path") is not null);

        foreach (var (dict, fallbackBundleId) in appEntries)
        {
            var bundleId = PlistString(dict, "CFBundleIdentifier") ?? fallbackBundleId;
            if (string.IsNullOrWhiteSpace(bundleId)) continue;

            var appType = PlistString(dict, "ApplicationType");
            if (string.Equals(appType, "System", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(appType, "Internal", StringComparison.OrdinalIgnoreCase))
                continue;

            if (HasAppTag(dict, "hidden"))
                continue;

            // The store fields are read from the app's iTunes metadata blob first, since
            // that is where current iOS keeps them, and only then from plain plist keys as
            // older devices wrote them.
            var metadata = StoreMetadata(dict);

            var storeItemId = BinaryPlist.FindLong(metadata,
                                  "itemId", "item-id", "storeItemIdentifier")
                              ?? PlistLongDeep(dict,
                                     "ITunesMetadataItemId", "StoreItemIdentifier",
                                     "itemId", "item-id", "storeItemIdentifier");
            var storeAccount = BinaryPlist.FindString(metadata, "AppleID", "apple-id", "appleId")
                               ?? PlistStringDeep(dict,
                                      "ITunesMetadataAppleID", "AppleID", "appleId",
                                      "com.apple.iTunesStore.downloadInfo.accountInfo.AppleID");

            var isAppClip = PlistBool(dict, "IsAppClip") == true;
            var isDemoted = PlistBool(dict, "IsDemotedApp") == true;
            var isPlaceholder = PlistBool(dict, "IsPlaceholder") == true;
            var installType = PlistString(dict, "LSInstallType") ?? PlistString(dict, "InstallType");
            if (string.Equals(installType, "Placeholder", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(installType, "Demoted", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(installType, "Demote", StringComparison.OrdinalIgnoreCase))
                isPlaceholder = true;

            var failureReason = PlistFailureReason(dict, "PlaceholderFailureReason")
                                ?? PlistFailureReason(dict, "FailureReason");
            var hasPath = PlistString(dict, "Path") is not null;

            if (!isAppClip && !isDemoted && !isPlaceholder && hasAnyPath && !hasPath)
            {
                isDemoted = true;
            }

            var isCloud = !isAppClip && (isDemoted || isPlaceholder || !string.IsNullOrWhiteSpace(failureReason));

            apps.Add(new InstalledApp
            {
                BundleId = bundleId!,
                Name = PlistString(dict, "CFBundleDisplayName")
                       ?? PlistString(dict, "CFBundleName")
                       ?? BinaryPlist.FindString(metadata, "itemName")
                       ?? bundleId!,
                Version = PlistString(dict, "CFBundleShortVersionString")
                          ?? PlistString(dict, "CFBundleVersion"),
                StoreItemId = storeItemId,
                StoreAccount = storeAccount,
                IsDemoted = isDemoted,
                IsPlaceholder = isPlaceholder,
                IsCloudPlaceholder = isCloud,
                PlaceholderFailureReason = failureReason,
            });
        }

        return apps;
    }

    private static bool? PlistBool(XElement dict, string key)
    {
        var value = dict.Elements("key")
            .FirstOrDefault(k => string.Equals(k.Value.Trim(), key, StringComparison.OrdinalIgnoreCase))?
            .ElementsAfterSelf()
            .FirstOrDefault();
        if (value is null) return null;

        return value.Name.LocalName switch
        {
            "true" => true,
            "false" => false,
            "integer" when long.TryParse(value.Value.Trim(), out var n) => n != 0,
            "string" when bool.TryParse(value.Value.Trim(), out var b) => b,
            _ => null,
        };
    }

    /// <summary>
    /// The app's decoded iTunes metadata, or null when it reported none.
    ///
    /// The device hands this over as an opaque blob holding a nested property list, so it
    /// has to be decoded before the store id inside it can be read; treating it as plain
    /// plist elements finds nothing at all.
    /// </summary>
    private static object? StoreMetadata(XElement dict)
    {
        foreach (var value in DeepValues(dict, "iTunesMetadata"))
        {
            if (value.Name.LocalName != "data") continue;

            byte[] raw;
            try
            {
                raw = Convert.FromBase64String(value.Value);
            }
            catch (FormatException)
            {
                continue;
            }

            if (BinaryPlist.LooksBinary(raw))
            {
                var parsed = BinaryPlist.Parse(raw);
                if (parsed is not null) return parsed;
                continue;
            }

            // Some devices store the same metadata as a text plist. It is converted into the
            // same shape the binary reader produces so the fields are read one way only.
            try
            {
                var text = Encoding.UTF8.GetString(raw);
                var inner = ExtractPlist(text);
                if (inner is null) continue;

                var root = XDocument.Parse(inner).Root;
                var converted = root is null ? null : FromXmlPlist(root, 0);
                if (converted is not null) return converted;
            }
            catch (Exception)
            {
                // Not a plist we can read; the plain-key fallback still applies.
            }
        }

        return null;
    }

    /// <summary>
    /// A text plist turned into the dictionaries, lists and scalars that
    /// <see cref="BinaryPlist"/> yields, so both encodings are searched by the same code.
    /// </summary>
    private static object? FromXmlPlist(XElement node, int depth)
    {
        if (depth > 32) return null;

        switch (node.Name.LocalName)
        {
            case "plist":
                var first = node.Elements().FirstOrDefault();
                return first is null ? null : FromXmlPlist(first, depth + 1);

            case "dict":
                var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var key in node.Elements("key"))
                {
                    var value = key.ElementsAfterSelf().FirstOrDefault();
                    if (value is null) continue;
                    dict[key.Value.Trim()] = FromXmlPlist(value, depth + 1);
                }
                return dict;

            case "array":
                return node.Elements().Select(e => FromXmlPlist(e, depth + 1)).ToList();

            case "integer":
                return long.TryParse(node.Value.Trim(), out var number) ? number : null;

            case "true": return true;
            case "false": return false;

            // Everything else (string, real, date) is only ever read as text here.
            default:
                return node.Value.Trim();
        }
    }

    /// <summary>Plain (non-XML) listing, used when the XML mode is unsupported.</summary>
    private async Task<string> PlainListAsync(string udid, CancellationToken ct)
    {
        var result = await _runner.RunAsync(
            _tools.IdeviceInstallerPath,
            DeviceTransport.TargetArgs(udid, "-l"),
            closeStdin: true,
            ct: ct).ConfigureAwait(false);
        return result.StdOut;
    }

    /// <summary>Reads a &lt;key&gt;name&lt;/key&gt;&lt;string&gt;value&lt;/string&gt; pair.</summary>
    private static string? PlistString(XElement dict, string key)
    {
        var value = dict.Elements("key")
            .FirstOrDefault(k => k.Value == key)?
            .ElementsAfterSelf()
            .FirstOrDefault();
        return value?.Name.LocalName == "string" && !string.IsNullOrWhiteSpace(value.Value)
            ? value.Value.Trim()
            : null;
    }

    /// <summary>
    /// Reads a placeholder failure reason from either &lt;string&gt; (ignoring "0") or
    /// positive &lt;integer&gt; (ignoring 0, which means no failure on iOS MIBundleMetadata).
    /// </summary>
    private static string? PlistFailureReason(XElement dict, string key)
    {
        var value = dict.Elements("key")
            .FirstOrDefault(k => k.Value == key)?
            .ElementsAfterSelf()
            .FirstOrDefault();
        if (value is null) return null;

        if (value.Name.LocalName == "string")
        {
            var text = value.Value.Trim();
            if (text.Length == 0 || text == "0") return null;
            return text;
        }

        if (value.Name.LocalName == "integer" &&
            long.TryParse(value.Value.Trim(), out var code) && code > 0)
        {
            return code.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return null;
    }

    /// <summary>Checks whether &lt;key&gt;SBAppTags&lt;/key&gt;&lt;array&gt; contains <paramref name="tag"/>.</summary>
    private static bool HasAppTag(XElement dict, string tag)
    {
        var value = dict.Elements("key")
            .FirstOrDefault(k => k.Value == "SBAppTags")?
            .ElementsAfterSelf()
            .FirstOrDefault();
        if (value?.Name.LocalName != "array") return false;

        foreach (var item in value.Elements("string"))
        {
            if (string.Equals(item.Value.Trim(), tag, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Extracts top-level app dictionaries from either:
    /// - &lt;plist&gt;&lt;array&gt;&lt;dict&gt;...&lt;/dict&gt;&lt;/array&gt; (ideviceinstaller / instproxy_browse),
    /// - &lt;plist&gt;&lt;dict&gt;&lt;key&gt;bundleId&lt;/key&gt;&lt;dict&gt;...&lt;/dict&gt;&lt;/dict&gt; (instproxy_lookup),
    /// - or a single top-level app &lt;dict&gt; carrying CFBundleIdentifier.
    /// Avoids descending into nested PlugIns/Extensions dictionaries.
    /// </summary>
    private static List<(XElement Dict, string? FallbackBundleId)> ExtractListingAppDicts(XDocument doc)
    {
        var results = new List<(XElement Dict, string? FallbackBundleId)>();
        var rootChild = doc.Root?.Elements().FirstOrDefault();

        if (rootChild?.Name.LocalName == "array")
        {
            foreach (var d in rootChild.Elements("dict"))
                results.Add((d, null));
            return results;
        }

        if (rootChild?.Name.LocalName == "dict")
        {
            if (!string.IsNullOrEmpty(PlistString(rootChild, "CFBundleIdentifier")))
            {
                results.Add((rootChild, null));
                return results;
            }

            foreach (var key in rootChild.Elements("key"))
            {
                var next = key.ElementsAfterSelf().FirstOrDefault();
                if (next?.Name.LocalName == "dict")
                {
                    var keyId = key.Value.Trim();
                    results.Add((next, string.IsNullOrWhiteSpace(keyId) ? null : keyId));
                }
            }

            if (results.Count > 0)
                return results;
        }

        // Fallback for non-standard wrapper XMLs
        foreach (var d in doc.Descendants("dict"))
        {
            if (!string.IsNullOrEmpty(PlistString(d, "CFBundleIdentifier")))
                results.Add((d, null));
        }
        return results;
    }

    /// <summary>
    /// First of the given keys found anywhere inside the app dictionary, read as a positive
    /// number. Accepts a string value too: some iOS versions write the store id quoted.
    /// </summary>
    private static long? PlistLongDeep(XElement dict, params string[] keys)
    {
        foreach (var key in keys)
        {
            foreach (var value in DeepValues(dict, key))
            {
                var name = value.Name.LocalName;
                if (name is not ("integer" or "string")) continue;
                if (long.TryParse(value.Value.Trim(), out var parsed) && parsed > 0) return parsed;
            }
        }
        return null;
    }

    /// <summary>
    /// First of the given keys found anywhere inside the app dictionary, read as a
    /// non-empty string.
    /// </summary>
    private static string? PlistStringDeep(XElement dict, params string[] keys)
    {
        foreach (var key in keys)
        {
            foreach (var value in DeepValues(dict, key))
            {
                if (value.Name.LocalName != "string") continue;
                var text = value.Value.Trim();
                if (text.Length > 0) return text;
            }
        }
        return null;
    }

    /// <summary>
    /// Every value sitting after a &lt;key&gt; of that name, at any depth. Plain iteration
    /// rather than one lookup because the same key can appear both as an empty placeholder
    /// and as the real value, and only the filled one is of any use.
    /// </summary>
    private static IEnumerable<XElement> DeepValues(XElement dict, string key)
    {
        foreach (var element in dict.Descendants("key"))
        {
            if (!string.Equals(element.Value.Trim(), key, StringComparison.OrdinalIgnoreCase)) continue;

            var value = element.ElementsAfterSelf().FirstOrDefault();
            if (value is not null) yield return value;
        }
    }

    /// <summary>Reads an integer plist value.</summary>
    private static long? PlistLong(XElement dict, string key)
    {
        var value = dict.Elements("key")
            .FirstOrDefault(k => k.Value == key)?
            .ElementsAfterSelf()
            .FirstOrDefault();
        return value?.Name.LocalName == "integer" && long.TryParse(value.Value.Trim(), out var parsed)
            ? parsed
            : null;
    }

    /// <summary>
    /// Parses the plain «bundleid, "version", "name"» listing used by the fallback path.
    /// </summary>
    private static IReadOnlyList<InstalledApp> ParsePlainListing(string stdout)
    {
        var apps = new List<InstalledApp>();
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var idx = line.IndexOf(',');
            if (idx <= 0) continue;

            var bundleId = line[..idx].Trim();
            if (!bundleId.Contains('.') || bundleId.Contains(' ')) continue;

            var quoted = QuotedRegex().Matches(line[(idx + 1)..])
                .Select(m => m.Groups[1].Value)
                .ToList();

            apps.Add(new InstalledApp
            {
                BundleId = bundleId,
                Name = quoted.Count > 1 ? quoted[1] : bundleId,
                Version = quoted.Count > 0 ? quoted[0] : null,
            });
        }

        return apps
            .GroupBy(a => a.BundleId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static string? Truncate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim();
        return trimmed.Length <= 300 ? trimmed : trimmed[..300] + "…";
    }
}
