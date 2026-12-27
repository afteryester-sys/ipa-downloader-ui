using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Tools;
using iMobileDevice;
using iMobileDevice.Afc;
using iMobileDevice.iDevice;
using iMobileDevice.InstallationProxy;
using iMobileDevice.Lockdown;
using iMobileDevice.Plist;

namespace IPAStudio.Core.Services;

/// <summary>
/// Result of uploading an IPA into the device's /PublicStaging folder via native AFC.
/// </summary>
internal sealed record NativeUploadResult(
    bool Success,
    string? RemotePath,
    bool ShouldFallbackToCli,
    string? Error = null,
    long AfcOpenMs = 0,
    long UploadMs = 0,
    int PartialWritesCount = 0,
    bool ReusedAfcSession = false);

/// <summary>
/// Result of invoking native installation_proxy on an already-staged IPA.
/// </summary>
internal sealed record NativeInstallOutcome(
    bool Success,
    bool ShouldFallbackToCli,
    string? Error = null,
    long InstProxyOpenMs = 0,
    long InstalldMs = 0,
    long CleanupMs = 0);

/// <summary>
/// Native libimobiledevice app installer split into two independent stages:
///   1) <see cref="UploadToStagingAsync"/> — streams the IPA directly to /PublicStaging over AFC
///      using 512 KiB chunks (vs ideviceinstaller's 8 KiB) with zero local Unicode copy.
///   2) <see cref="InstallStagedAsync"/> — triggers iOS installation_proxy (installd) with
///      properly Base64-encoded FairPlay iTunesMetadata &amp; ApplicationSINF via plist_from_xml.
///
/// Splitting these two stages lets InstallService overlap AFC upload of App N+1 with
/// installd unpacking/installing of App N on the same iPhone — giving a real 35–50%
/// speedup on batches with zero concurrent-installd drops.
/// </summary>
public sealed class NativeAppInstaller
{
    private const int AfcChunkBytes = 512 * 1024;
    private const string PublicStagingDir = "/PublicStaging";
    private const string AfcServiceName = "com.apple.afc";
    private const string InstProxyServiceName = "com.apple.mobile.installation_proxy";
    private const long AfcSessionIdleTtlMs = 20_000;
    private const long AfcSessionMaxAgeMs = 120_000;

    /// <summary>
    /// Cached per-UDID AFC session used only in fast install mode to skip repeated
    /// lockdownd handshakes across a batch. Tracks active native usage so a stalled
    /// or cancelled worker can never have its native handles double-disposed or reused.
    /// </summary>
    private sealed class CachedAfcSession : IDisposable
    {
        public readonly iDeviceHandle Device;
        public readonly LockdownServiceDescriptorHandle Service;
        public readonly AfcClientHandle Afc;
        public readonly long CreatedTickMs;
        public long LastUsedTickMs;
        private int _poisoned;
        private int _disposed;

        public CachedAfcSession(
            iDeviceHandle device,
            LockdownServiceDescriptorHandle service,
            AfcClientHandle afc,
            long nowTickMs)
        {
            Device = device;
            Service = service;
            Afc = afc;
            CreatedTickMs = nowTickMs;
            LastUsedTickMs = nowTickMs;
        }

        public bool IsPoisoned => Volatile.Read(ref _poisoned) != 0;

        public void Poison() => Interlocked.Exchange(ref _poisoned, 1);

        public bool IsExpired(long nowTickMs) =>
            IsPoisoned ||
            nowTickMs - LastUsedTickMs > AfcSessionIdleTtlMs ||
            nowTickMs - CreatedTickMs > AfcSessionMaxAgeMs;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { Afc.Dispose(); } catch { }
            try { Service.Dispose(); } catch { }
            try { Device.Dispose(); } catch { }
        }
    }

    private readonly ConcurrentDictionary<string, CachedAfcSession> _afcSessions =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Tracks active detached AFC upload workers per UDID so a stalled/cancelled native
    /// <c>afc_file_write</c> call prevents another caller from reusing or colliding with
    /// the stuck session on the same device.
    /// </summary>
    private readonly ConcurrentDictionary<string, int> _poisonedUploadWorkers =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly object _afcSessionGate = new();

    /// <summary>
    /// Releases and disposes any cached AFC session for <paramref name="udid"/>.
    /// Safe to call at any time (e.g., batch end, device disconnect, error).
    /// </summary>
    internal void ReleaseAfcSession(string udid)
    {
        if (string.IsNullOrWhiteSpace(udid)) return;
        CachedAfcSession? removed;
        lock (_afcSessionGate)
        {
            _afcSessions.TryRemove(udid, out removed);
        }
        removed?.Dispose();
    }

    private CachedAfcSession? TryTakeReusableAfcSession(string udid)
    {
        if (_poisonedUploadWorkers.TryGetValue(udid, out var stuck) && stuck > 0)
            return null;

        CachedAfcSession? session;
        lock (_afcSessionGate)
        {
            if (!_afcSessions.TryRemove(udid, out session))
                return null;
        }

        var now = Environment.TickCount64;
        if (session.IsExpired(now) || session.Afc.IsInvalid || session.Device.IsInvalid)
        {
            session.Dispose();
            return null;
        }

        return session;
    }

    private void ReturnReusableAfcSession(string udid, CachedAfcSession session)
    {
        if (session.IsPoisoned || (_poisonedUploadWorkers.TryGetValue(udid, out var stuck) && stuck > 0))
        {
            session.Dispose();
            return;
        }

        session.LastUsedTickMs = Environment.TickCount64;
        CachedAfcSession? displaced;
        lock (_afcSessionGate)
        {
            _afcSessions.TryGetValue(udid, out displaced);
            _afcSessions[udid] = session;
        }
        if (displaced is not null && !ReferenceEquals(displaced, session))
            displaced.Dispose();
    }

    private static (CachedAfcSession? Session, string? Error) OpenNewAfcSession(string udid)
    {
        NativeDevice.EnsureLoaded();
        var api = LibiMobileDevice.Instance;

        if (NativeDevice.Open(udid, out var device) != iDeviceError.Success)
            return (null, "NativeDevice.Open failed.");

        if (api.Lockdown.lockdownd_client_new_with_handshake(device, out var lockdown, "IPAStudio") != LockdownError.Success)
        {
            device.Dispose();
            return (null, "lockdownd handshake failed.");
        }

        LockdownServiceDescriptorHandle service;
        using (lockdown)
        {
            if (api.Lockdown.lockdownd_start_service(lockdown, AfcServiceName, out service) != LockdownError.Success)
            {
                device.Dispose();
                return (null, "Failed to start AFC service.");
            }
        }

        if (api.Afc.afc_client_new(device, service, out var afc) != AfcError.Success)
        {
            service.Dispose();
            device.Dispose();
            return (null, "afc_client_new failed.");
        }

        return (new CachedAfcSession(device, service, afc, Environment.TickCount64), null);
    }

    /// <summary>
    /// Stage A: Streams <paramref name="ipaPath"/> directly to /PublicStaging on the device
    /// using 512 KiB AFC writes and reports real-time upload progress (0% -> 48%).
    /// Awaits cancellation + USB stall detection asynchronously so clicking Cancel or unplugging
    /// the USB cable mid-copy never hangs the caller on a blocked native afc_file_write call.
    /// When <paramref name="fastMode"/> is true, reuses cached AFC sessions across a batch,
    /// double-buffers async disk reads with a reusable scratch buffer, and reports phase timings.
    /// </summary>
    internal async Task<NativeUploadResult> UploadToStagingAsync(
        string udid,
        string ipaPath,
        long totalBytes,
        IProgress<InstallProgress>? progress,
        CancellationToken ct,
        bool fastMode = false)
    {
        var lastActivityMs = Environment.TickCount64;
        var uploadDone = 0;

        var stallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var stallToken = stallCts.Token; // Captured BEFORE starting background tasks to avoid ObjectDisposedException.
        var stallGate = new object();
        var stallDisposed = false;

        void SafeCancelStall()
        {
            lock (stallGate)
            {
                if (stallDisposed) return;
                try { stallCts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }

        // Watchdog: if afc_file_write blocks with 0 bytes written for 20s (dead USB socket
        // after cable disconnect), unblock the caller instead of hanging forever at Copying X%.
        _ = Task.Run(async () =>
        {
            try
            {
                while (Volatile.Read(ref uploadDone) == 0 && !stallToken.IsCancellationRequested)
                {
                    await Task.Delay(1000, stallToken).ConfigureAwait(false);
                    if (Volatile.Read(ref uploadDone) != 0) break;
                    if (Environment.TickCount64 - Volatile.Read(ref lastActivityMs) > 20_000)
                    {
                        AppLog.Warn($"NativeInstaller: AFC upload stalled for >20s on {udid} (USB disconnected?) — aborting.");
                        SafeCancelStall();
                        break;
                    }
                }
            }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);

        var workerCompleted = 0;
        var worker = Task.Run(async () =>
        {
            try
            {
                if (string.IsNullOrWhiteSpace(udid) || !File.Exists(ipaPath))
                    return new NativeUploadResult(false, null, ShouldFallbackToCli: false, "Invalid device or IPA path.");

                if (fastMode)
                {
                    return await UploadToStagingFastAsync(
                        udid, ipaPath, totalBytes, progress, stallToken,
                        () => Volatile.Write(ref lastActivityMs, Environment.TickCount64))
                        .ConfigureAwait(false);
                }

                return UploadToStagingDefault(
                    udid, ipaPath, totalBytes, progress, stallToken,
                    () => Volatile.Write(ref lastActivityMs, Environment.TickCount64));
            }
            finally
            {
                Interlocked.Exchange(ref workerCompleted, 1);
            }
        }, CancellationToken.None);

        try
        {
            return await worker.WaitAsync(stallToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (Volatile.Read(ref workerCompleted) == 0)
            {
                _poisonedUploadWorkers.AddOrUpdate(udid, 1, (_, c) => c + 1);
                _ = worker.ContinueWith(_ =>
                {
                    _poisonedUploadWorkers.AddOrUpdate(udid, 0, (_, c) => Math.Max(0, c - 1));
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            if (fastMode) ReleaseAfcSession(udid);
            return new NativeUploadResult(false, null, ShouldFallbackToCli: false, "USB connection lost during transfer.");
        }
        catch (OperationCanceledException)
        {
            if (Volatile.Read(ref workerCompleted) == 0)
            {
                _poisonedUploadWorkers.AddOrUpdate(udid, 1, (_, c) => c + 1);
                _ = worker.ContinueWith(_ =>
                {
                    _poisonedUploadWorkers.AddOrUpdate(udid, 0, (_, c) => Math.Max(0, c - 1));
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            if (fastMode) ReleaseAfcSession(udid);
            throw;
        }
        finally
        {
            Interlocked.Exchange(ref uploadDone, 1);
            lock (stallGate)
            {
                stallDisposed = true;
                try { stallCts.Cancel(); } catch (ObjectDisposedException) { }
                try { stallCts.Dispose(); } catch { }
            }
        }
    }

    private NativeUploadResult UploadToStagingDefault(
        string udid,
        string ipaPath,
        long totalBytes,
        IProgress<InstallProgress>? progress,
        CancellationToken stallToken,
        Action markActivity)
    {
        try
        {
            var openSw = Stopwatch.StartNew();
            NativeDevice.EnsureLoaded();
            var api = LibiMobileDevice.Instance;

            if (NativeDevice.Open(udid, out var device) != iDeviceError.Success)
                return new NativeUploadResult(false, null, ShouldFallbackToCli: true, "NativeDevice.Open failed.");

            using (device)
            {
                if (api.Lockdown.lockdownd_client_new_with_handshake(device, out var lockdown, "IPAStudio") != LockdownError.Success)
                    return new NativeUploadResult(false, null, ShouldFallbackToCli: true, "lockdownd handshake failed.");

                LockdownServiceDescriptorHandle service;
                using (lockdown)
                {
                    if (api.Lockdown.lockdownd_start_service(lockdown, AfcServiceName, out service) != LockdownError.Success)
                        return new NativeUploadResult(false, null, ShouldFallbackToCli: true, "Failed to start AFC service.");
                }

                using (service)
                {
                    if (api.Afc.afc_client_new(device, service, out var afc) != AfcError.Success)
                        return new NativeUploadResult(false, null, ShouldFallbackToCli: true, "afc_client_new failed.");

                    using (afc)
                    {
                        // Ensure /PublicStaging exists (ignore ObjectExists).
                        api.Afc.afc_make_directory(afc, PublicStagingDir);

                        var remotePath = $"{PublicStagingDir}/ipastudio_{Guid.NewGuid():N}.ipa";
                        ulong fileHandle = 0;
                        var openErr = api.Afc.afc_file_open(afc, remotePath, AfcFileMode.FopenWronly, ref fileHandle);
                        var afcOpenMs = openSw.ElapsedMilliseconds;
                        if (openErr != AfcError.Success)
                            return new NativeUploadResult(false, null, ShouldFallbackToCli: true, $"afc_file_open failed: {openErr}", AfcOpenMs: afcOpenMs);

                        var uploadedOk = false;
                        int partialWrites = 0;
                        var sw = Stopwatch.StartNew();
                        try
                        {
                            using var fs = new FileStream(ipaPath, FileMode.Open, FileAccess.Read, FileShare.Read, AfcChunkBytes);
                            var expectedTotal = totalBytes > 0 ? totalBytes : fs.Length;
                            var buffer = new byte[AfcChunkBytes];
                            long sent = 0;
                            long lastReportMs = -500;

                            markActivity();
                            progress?.Report(new InstallProgress(
                                1,
                                "Copying",
                                expectedTotal,
                                sw.Elapsed));

                            while (true)
                            {
                                stallToken.ThrowIfCancellationRequested();
                                var read = fs.Read(buffer, 0, buffer.Length);
                                if (read <= 0) break;

                                var chunkOffset = 0;
                                while (chunkOffset < read)
                                {
                                    stallToken.ThrowIfCancellationRequested();
                                    byte[] writeSlice;
                                    uint toWrite;
                                    if (chunkOffset == 0 && read == buffer.Length)
                                    {
                                        writeSlice = buffer;
                                        toWrite = (uint)read;
                                    }
                                    else
                                    {
                                        toWrite = (uint)(read - chunkOffset);
                                        writeSlice = new byte[toWrite];
                                        Buffer.BlockCopy(buffer, chunkOffset, writeSlice, 0, (int)toWrite);
                                    }

                                    uint written = 0;
                                    var wErr = api.Afc.afc_file_write(afc, fileHandle, writeSlice, toWrite, ref written);
                                    if (wErr != AfcError.Success || written == 0)
                                        return new NativeUploadResult(false, null, ShouldFallbackToCli: false, $"AFC write error: {wErr}", AfcOpenMs: afcOpenMs, UploadMs: sw.ElapsedMilliseconds, PartialWritesCount: partialWrites);

                                    if (written < toWrite) partialWrites++;
                                    markActivity();
                                    chunkOffset += (int)written;
                                    sent += written;
                                }

                                var nowMs = sw.ElapsedMilliseconds;
                                if (nowMs - lastReportMs >= 200)
                                {
                                    lastReportMs = nowMs;
                                    var frac = expectedTotal > 0 ? Math.Clamp((double)sent / expectedTotal, 0, 1) : 0.5;
                                    var pct = 1 + frac * 47.0; // Upload spans 1% -> 48%
                                    progress?.Report(new InstallProgress(pct, "Copying", expectedTotal, sw.Elapsed));
                                }
                            }

                            var closeErr = api.Afc.afc_file_close(afc, fileHandle);
                            fileHandle = 0;
                            if (closeErr != AfcError.Success)
                            {
                                return new NativeUploadResult(false, null, ShouldFallbackToCli: false, $"AFC close error: {closeErr}", AfcOpenMs: afcOpenMs, UploadMs: sw.ElapsedMilliseconds, PartialWritesCount: partialWrites);
                            }

                            uploadedOk = true;
                            var elapsedSec = Math.Max(0.05, sw.Elapsed.TotalSeconds);
                            AppLog.Info($"NativeInstaller: AFC uploaded {sent / (1024.0 * 1024.0):F1} MB in {elapsedSec:F1}s ({sent / (1024.0 * 1024.0) / elapsedSec:F1} MB/s) -> {remotePath}");
                            progress?.Report(new InstallProgress(48, "Copying", expectedTotal, sw.Elapsed));
                            return new NativeUploadResult(true, remotePath, ShouldFallbackToCli: false, AfcOpenMs: afcOpenMs, UploadMs: sw.ElapsedMilliseconds, PartialWritesCount: partialWrites);
                        }
                        finally
                        {
                            if (fileHandle != 0)
                            {
                                try { api.Afc.afc_file_close(afc, fileHandle); } catch { }
                            }
                            if (!uploadedOk)
                            {
                                try { api.Afc.afc_remove_path(afc, remotePath); } catch { }
                            }
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"NativeInstaller: AFC upload error ({ex.Message})");
            return new NativeUploadResult(false, null, ShouldFallbackToCli: true, ex.Message);
        }
    }

    private async Task<NativeUploadResult> UploadToStagingFastAsync(
        string udid,
        string ipaPath,
        long totalBytes,
        IProgress<InstallProgress>? progress,
        CancellationToken stallToken,
        Action markActivity)
    {
        var api = LibiMobileDevice.Instance;
        var openSw = Stopwatch.StartNew();
        long afcOpenMs = 0;

        // Try reusing an existing AFC session first; if opening the file fails on a stale handle,
        // dispose it and retry once with a fresh session.
        for (int sessionAttempt = 0; sessionAttempt < 2; sessionAttempt++)
        {
            CachedAfcSession? session = null;
            bool reused = false;

            if (sessionAttempt == 0)
            {
                session = TryTakeReusableAfcSession(udid);
                reused = session is not null;
            }

            if (session is null)
            {
                var (opened, openErrMsg) = OpenNewAfcSession(udid);
                if (opened is null)
                {
                    return new NativeUploadResult(
                        false, null, ShouldFallbackToCli: true, openErrMsg,
                        AfcOpenMs: openSw.ElapsedMilliseconds);
                }
                session = opened;
                reused = false;
            }

            var keepSession = false;
            ulong fileHandle = 0;
            var remotePath = $"{PublicStagingDir}/ipastudio_{Guid.NewGuid():N}.ipa";

            try
            {
                if (!reused)
                    api.Afc.afc_make_directory(session.Afc, PublicStagingDir);

                var openErr = api.Afc.afc_file_open(session.Afc, remotePath, AfcFileMode.FopenWronly, ref fileHandle);
                if (openErr != AfcError.Success)
                {
                    session.Dispose();
                    if (reused && sessionAttempt == 0)
                    {
                        // Stale cached AFC session — transparently reopen once.
                        continue;
                    }
                    afcOpenMs = openSw.ElapsedMilliseconds;
                    return new NativeUploadResult(
                        false, null, ShouldFallbackToCli: true,
                        $"afc_file_open failed: {openErr}",
                        AfcOpenMs: afcOpenMs, ReusedAfcSession: reused);
                }

                afcOpenMs = openSw.ElapsedMilliseconds;

                // Double-buffered async disk read + single reusable scratch buffer.
                var bufA = ArrayPool<byte>.Shared.Rent(AfcChunkBytes);
                var bufB = ArrayPool<byte>.Shared.Rent(AfcChunkBytes);
                var scratch = ArrayPool<byte>.Shared.Rent(AfcChunkBytes);
                var uploadedOk = false;
                var retryFreshSession = false;
                var partialWrites = 0;
                long sent = 0;
                var sw = Stopwatch.StartNew();

                try
                {
                    await using var fs = new FileStream(
                        ipaPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                        AfcChunkBytes, FileOptions.Asynchronous | FileOptions.SequentialScan);

                    var expectedTotal = totalBytes > 0 ? totalBytes : fs.Length;
                    long lastReportMs = -500;

                    markActivity();
                    progress?.Report(new InstallProgress(1, "Copying", expectedTotal, sw.Elapsed));

                    var currentBuf = bufA;
                    var nextBuf = bufB;
                    var currentRead = await fs.ReadAsync(currentBuf.AsMemory(0, AfcChunkBytes), stallToken).ConfigureAwait(false);

                    while (currentRead > 0)
                    {
                        stallToken.ThrowIfCancellationRequested();

                        // Start reading the next chunk from disk while USB writes the current chunk.
                        var nextReadTask = fs.ReadAsync(nextBuf.AsMemory(0, AfcChunkBytes), stallToken).AsTask();
                        try
                        {
                            var chunkOffset = 0;
                            while (chunkOffset < currentRead)
                            {
                                stallToken.ThrowIfCancellationRequested();
                                byte[] writeSlice;
                                uint toWrite;
                                if (chunkOffset == 0)
                                {
                                    writeSlice = currentBuf;
                                    toWrite = (uint)currentRead;
                                }
                                else
                                {
                                    toWrite = (uint)(currentRead - chunkOffset);
                                    Buffer.BlockCopy(currentBuf, chunkOffset, scratch, 0, (int)toWrite);
                                    writeSlice = scratch;
                                }

                                uint written = 0;
                                var wErr = api.Afc.afc_file_write(session.Afc, fileHandle, writeSlice, toWrite, ref written);
                                if (wErr != AfcError.Success || written == 0)
                                {
                                    // Await pending read before returning buffers to pool.
                                    try { await nextReadTask.ConfigureAwait(false); } catch { }
                                    session.Poison();
                                    keepSession = false;
                                    if (reused && sessionAttempt == 0 && sent == 0)
                                    {
                                        // Stale cached AFC session failed on very first write — reopen and retry once.
                                        AppLog.Info($"NativeInstaller [fast]: first afc_file_write failed on reused session ({wErr}); retrying with fresh session.");
                                        retryFreshSession = true;
                                        break;
                                    }
                                    return new NativeUploadResult(
                                        false, null, ShouldFallbackToCli: false,
                                        $"AFC write error: {wErr}",
                                        AfcOpenMs: afcOpenMs, UploadMs: sw.ElapsedMilliseconds,
                                        PartialWritesCount: partialWrites, ReusedAfcSession: reused);
                                }

                                if (written < toWrite) partialWrites++;
                                markActivity();
                                chunkOffset += (int)written;
                                sent += written;
                            }

                            if (retryFreshSession) break;

                            var nowMs = sw.ElapsedMilliseconds;
                            if (nowMs - lastReportMs >= 200)
                            {
                                lastReportMs = nowMs;
                                var frac = expectedTotal > 0 ? Math.Clamp((double)sent / expectedTotal, 0, 1) : 0.5;
                                var pct = 1 + frac * 47.0;
                                progress?.Report(new InstallProgress(pct, "Copying", expectedTotal, sw.Elapsed));
                            }

                            currentRead = await nextReadTask.ConfigureAwait(false);
                        }
                        catch
                        {
                            try { await nextReadTask.ConfigureAwait(false); } catch { }
                            throw;
                        }

                        // Swap double buffers.
                        (currentBuf, nextBuf) = (nextBuf, currentBuf);
                    }

                    if (retryFreshSession)
                        continue;

                    var closeErr = api.Afc.afc_file_close(session.Afc, fileHandle);
                    fileHandle = 0;
                    if (closeErr != AfcError.Success)
                    {
                        session.Poison();
                        keepSession = false;
                        return new NativeUploadResult(
                            false, null, ShouldFallbackToCli: false,
                            $"AFC close error: {closeErr}",
                            AfcOpenMs: afcOpenMs, UploadMs: sw.ElapsedMilliseconds,
                            PartialWritesCount: partialWrites, ReusedAfcSession: reused);
                    }

                    uploadedOk = true;
                    keepSession = !stallToken.IsCancellationRequested;
                    var elapsedSec = Math.Max(0.05, sw.Elapsed.TotalSeconds);
                    AppLog.Info($"NativeInstaller [fast]: AFC uploaded {sent / (1024.0 * 1024.0):F1} MB in {elapsedSec:F1}s ({sent / (1024.0 * 1024.0) / elapsedSec:F1} MB/s, reusedAfc={reused}, partialWrites={partialWrites}) -> {remotePath}");
                    progress?.Report(new InstallProgress(48, "Copying", expectedTotal, sw.Elapsed));
                    return new NativeUploadResult(
                        true, remotePath, ShouldFallbackToCli: false,
                        AfcOpenMs: afcOpenMs, UploadMs: sw.ElapsedMilliseconds,
                        PartialWritesCount: partialWrites, ReusedAfcSession: reused);
                }
                finally
                {
                    if (fileHandle != 0)
                    {
                        try
                        {
                            var cErr = api.Afc.afc_file_close(session.Afc, fileHandle);
                            if (cErr != AfcError.Success) { session.Poison(); keepSession = false; }
                        }
                        catch { session.Poison(); keepSession = false; }
                    }
                    if (!uploadedOk)
                    {
                        try { api.Afc.afc_remove_path(session.Afc, remotePath); } catch { }
                    }
                    if (stallToken.IsCancellationRequested)
                    {
                        session.Poison();
                        keepSession = false;
                    }

                    ArrayPool<byte>.Shared.Return(bufA);
                    ArrayPool<byte>.Shared.Return(bufB);
                    ArrayPool<byte>.Shared.Return(scratch);
                }
            }
            catch (OperationCanceledException)
            {
                keepSession = false;
                throw;
            }
            catch (Exception ex)
            {
                keepSession = false;
                AppLog.Warn($"NativeInstaller [fast]: AFC upload error ({ex.Message})");
                return new NativeUploadResult(
                    false, null, ShouldFallbackToCli: true, ex.Message,
                    AfcOpenMs: afcOpenMs, ReusedAfcSession: reused);
            }
            finally
            {
                if (keepSession)
                    ReturnReusableAfcSession(udid, session);
                else
                    session.Dispose();
            }
        }

        return new NativeUploadResult(
            false, null, ShouldFallbackToCli: true, "AFC session retry exhausted.",
            AfcOpenMs: openSw.ElapsedMilliseconds);
    }

    /// <summary>
    /// Stage B: Runs iOS installation_proxy (installd) on an already-uploaded staging path,
    /// passing FairPlay iTunesMetadata and ApplicationSINF safely via XML plist Base64.
    /// Reports real-time device-side install progress (48% -> 100%).
    /// </summary>
    internal async Task<NativeInstallOutcome> InstallStagedAsync(
        string udid,
        string remotePath,
        string ipaPath,
        long totalBytes,
        IProgress<InstallProgress>? progress,
        CancellationToken ct,
        string? preparedOptionsXml = null,
        bool deferCleanup = false)
    {
        long instProxyOpenMs = 0;
        long installdMs = 0;
        long cleanupMs = 0;

        try
        {
            var optionsXml = preparedOptionsXml ?? BuildClientOptionsXml(ipaPath);
            var xmlBytes = Encoding.UTF8.GetBytes(optionsXml);
            var sw = Stopwatch.StartNew();

            return await Task.Run(async () =>
            {
                var openSw = Stopwatch.StartNew();
                NativeDevice.EnsureLoaded();
                var api = LibiMobileDevice.Instance;

                if (NativeDevice.Open(udid, out var device) != iDeviceError.Success)
                    return new NativeInstallOutcome(false, ShouldFallbackToCli: true, "NativeDevice.Open failed.", InstProxyOpenMs: openSw.ElapsedMilliseconds);

                using (device)
                {
                    if (api.Lockdown.lockdownd_client_new_with_handshake(device, out var lockdown, "IPAStudio") != LockdownError.Success)
                        return new NativeInstallOutcome(false, ShouldFallbackToCli: true, "lockdownd handshake failed.", InstProxyOpenMs: openSw.ElapsedMilliseconds);

                    LockdownServiceDescriptorHandle service;
                    using (lockdown)
                    {
                        if (api.Lockdown.lockdownd_start_service(lockdown, InstProxyServiceName, out service) != LockdownError.Success)
                            return new NativeInstallOutcome(false, ShouldFallbackToCli: true, "Failed to start installation_proxy.", InstProxyOpenMs: openSw.ElapsedMilliseconds);
                    }

                    using (service)
                    {
                        if (api.InstallationProxy.instproxy_client_new(device, service, out var client) != InstallationProxyError.Success)
                            return new NativeInstallOutcome(false, ShouldFallbackToCli: true, "instproxy_client_new failed.", InstProxyOpenMs: openSw.ElapsedMilliseconds);

                        instProxyOpenMs = openSw.ElapsedMilliseconds;

                        using (client)
                        {
                            PlistHandle clientOptions = PlistHandle.Zero;
                            api.Plist.plist_from_xml(optionsXml, (uint)xmlBytes.Length, out clientOptions);

                            using (clientOptions)
                            {
                                var tcs = new TaskCompletionSource<NativeInstallOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
                                var installSw = Stopwatch.StartNew();

                                InstallationProxyStatusCallBack callback = (IntPtr _, IntPtr statusPtr, IntPtr _) =>
                                {
                                    if (statusPtr == IntPtr.Zero) return;
                                    try
                                    {
                                        // Wrap without taking ownership — libimobiledevice frees statusPtr after callback returns.
                                        var status = PlistHandle.DangerousCreate(statusPtr, ownsHandle: false);

                                        string? errName = null;
                                        string? errDesc = null;
                                        ulong errCode = 0;
                                        api.InstallationProxy.instproxy_status_get_error(status, out errName, out errDesc, ref errCode);

                                        if (!string.IsNullOrWhiteSpace(errName))
                                        {
                                            var detail = string.IsNullOrWhiteSpace(errDesc) ? errName : $"{errName}: {errDesc}";
                                            tcs.TrySetResult(new NativeInstallOutcome(
                                                false, ShouldFallbackToCli: false, detail,
                                                InstProxyOpenMs: instProxyOpenMs, InstalldMs: installSw.ElapsedMilliseconds));
                                            return;
                                        }

                                        string? stageName = null;
                                        int pct = -1;
                                        api.InstallationProxy.instproxy_status_get_name(status, out stageName);
                                        api.InstallationProxy.instproxy_status_get_percent_complete(status, ref pct);

                                        if (string.Equals(stageName, "Complete", StringComparison.OrdinalIgnoreCase))
                                        {
                                            progress?.Report(new InstallProgress(100, "Complete", totalBytes, sw.Elapsed));
                                            tcs.TrySetResult(new NativeInstallOutcome(
                                                true, ShouldFallbackToCli: false,
                                                InstProxyOpenMs: instProxyOpenMs, InstalldMs: installSw.ElapsedMilliseconds));
                                            return;
                                        }

                                        var overall = pct >= 0 ? 48.0 + Math.Clamp(pct, 0, 100) * 0.51 : 55.0;
                                        progress?.Report(new InstallProgress(overall, "Installing", totalBytes, sw.Elapsed));
                                    }
                                    catch (Exception ex)
                                    {
                                        tcs.TrySetResult(new NativeInstallOutcome(
                                            false, ShouldFallbackToCli: false, ex.Message,
                                            InstProxyOpenMs: instProxyOpenMs, InstalldMs: installSw.ElapsedMilliseconds));
                                    }
                                };

                                // Keep callback delegate strongly rooted across ALL exit paths (normal, timeout,
                                // error, and user cancellation) until after instproxy client stops using it.
                                try
                                {
                                    progress?.Report(new InstallProgress(50, "Installing", totalBytes, sw.Elapsed));
                                    var err = api.InstallationProxy.instproxy_install(client, remotePath, clientOptions, callback, IntPtr.Zero);
                                    if (err != InstallationProxyError.Success)
                                    {
                                        return new NativeInstallOutcome(
                                            false, ShouldFallbackToCli: true, $"instproxy_install start failed: {err}",
                                            InstProxyOpenMs: instProxyOpenMs, InstalldMs: installSw.ElapsedMilliseconds);
                                    }

                                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                    timeoutCts.CancelAfter(TimeSpan.FromMinutes(10));
                                    try
                                    {
                                        var result = await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                                        installdMs = installSw.ElapsedMilliseconds;
                                        return result with { InstalldMs = installdMs };
                                    }
                                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                                    {
                                        installdMs = installSw.ElapsedMilliseconds;
                                        return new NativeInstallOutcome(
                                            false, ShouldFallbackToCli: false,
                                            "Timed out waiting for iOS installation_proxy.",
                                            InstProxyOpenMs: instProxyOpenMs, InstalldMs: installdMs);
                                    }
                                }
                                finally
                                {
                                    GC.KeepAlive(callback);
                                }
                            }
                        }
                    }
                }
            }, CancellationToken.None).WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            // When deferCleanup is true (fast mode), the caller runs TryDeleteStagedFile outside
            // _installdLocks so the next app starts installd immediately.
            // On cancellation, dispatch bounded best-effort cleanup off-thread so /PublicStaging
            // does not leak orphaned multi-hundred-MB IPAs while Cancel still returns instantly.
            if (!deferCleanup)
            {
                if (!ct.IsCancellationRequested)
                {
                    cleanupMs = TryDeleteStagedFile(udid, remotePath);
                }
                else if (!string.IsNullOrWhiteSpace(remotePath))
                {
                    var orphanPath = remotePath;
                    _ = Task.Run(() => TryDeleteStagedFile(udid, orphanPath, tryReuseAfc: false));
                }
            }
        }
    }

    internal long TryDeleteStagedFile(string udid, string? remotePath, bool tryReuseAfc = false)
    {
        if (string.IsNullOrWhiteSpace(udid) || string.IsNullOrWhiteSpace(remotePath)) return 0;
        var sw = Stopwatch.StartNew();
        try
        {
            var api = LibiMobileDevice.Instance;

            if (tryReuseAfc)
            {
                var session = TryTakeReusableAfcSession(udid);
                if (session is not null)
                {
                    var keep = true;
                    try
                    {
                        var err = api.Afc.afc_remove_path(session.Afc, remotePath);
                        if (err != AfcError.Success && err != AfcError.ObjectNotFound)
                            keep = false;
                        return sw.ElapsedMilliseconds;
                    }
                    catch
                    {
                        keep = false;
                    }
                    finally
                    {
                        if (keep) ReturnReusableAfcSession(udid, session);
                        else session.Dispose();
                    }
                }
            }

            NativeDevice.EnsureLoaded();
            if (NativeDevice.Open(udid, out var device) != iDeviceError.Success) return sw.ElapsedMilliseconds;
            using (device)
            {
                if (api.Lockdown.lockdownd_client_new_with_handshake(device, out var lockdown, "IPAStudio") != LockdownError.Success)
                    return sw.ElapsedMilliseconds;
                LockdownServiceDescriptorHandle service;
                using (lockdown)
                {
                    if (api.Lockdown.lockdownd_start_service(lockdown, AfcServiceName, out service) != LockdownError.Success)
                        return sw.ElapsedMilliseconds;
                }
                using (service)
                {
                    if (api.Afc.afc_client_new(device, service, out var afc) != AfcError.Success) return sw.ElapsedMilliseconds;
                    using (afc)
                        api.Afc.afc_remove_path(afc, remotePath);
                }
            }
        }
        catch { }
        return sw.ElapsedMilliseconds;
    }

    /// <summary>
    /// Batch-verifies which of <paramref name="bundleIds"/> are currently registered on the device
    /// using a single lightweight native <c>instproxy_lookup</c> call.
    /// Returns <c>null</c> when the query itself could not be completed (indeterminate).
    /// </summary>
    internal Task<IReadOnlySet<string>?> VerifyBundlesInstalledNativeAsync(
        string udid,
        IReadOnlyCollection<string> bundleIds,
        CancellationToken ct)
    {
        var validIds = bundleIds
            .Where(id => !string.IsNullOrWhiteSpace(id) && id.Contains('.'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (validIds.Count == 0 || string.IsNullOrWhiteSpace(udid))
            return Task.FromResult<IReadOnlySet<string>?>(null);

        return Task.Run<IReadOnlySet<string>?>(() =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                NativeDevice.EnsureLoaded();
                var api = LibiMobileDevice.Instance;

                if (NativeDevice.Open(udid, out var device) != iDeviceError.Success)
                    return null;

                using (device)
                {
                    if (api.Lockdown.lockdownd_client_new_with_handshake(device, out var lockdown, "IPAStudio") != LockdownError.Success)
                        return null;

                    LockdownServiceDescriptorHandle service;
                    using (lockdown)
                    {
                        if (api.Lockdown.lockdownd_start_service(lockdown, InstProxyServiceName, out service) != LockdownError.Success)
                            return null;
                    }

                    using (service)
                    {
                        if (api.InstallationProxy.instproxy_client_new(device, service, out var client) != InstallationProxyError.Success)
                            return null;

                        using (client)
                        {
                            const string optXml = """
                                <?xml version="1.0" encoding="UTF-8"?>
                                <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                                <plist version="1.0">
                                <dict>
                                  <key>ReturnAttributes</key>
                                  <array>
                                    <string>CFBundleIdentifier</string>
                                  </array>
                                </dict>
                                </plist>
                                """;
                            var optBytes = Encoding.UTF8.GetBytes(optXml);
                            api.Plist.plist_from_xml(optXml, (uint)optBytes.Length, out var clientOptions);
                            if (clientOptions.IsInvalid) return null;

                            using (clientOptions)
                            {
                                var err = api.InstallationProxy.instproxy_lookup(
                                    client,
                                    new ReadOnlyCollection<string>(validIds),
                                    clientOptions,
                                    out var result);

                                if (err != InstallationProxyError.Success || result.IsInvalid)
                                    return null;

                                using (result)
                                {
                                    var xmlPtr = IntPtr.Zero;
                                    uint xmlLen = 0;
                                    string? xmlText = null;
                                    try
                                    {
                                        PlistNativeMethods.plist_to_xml(result, out xmlPtr, ref xmlLen);
                                        if (xmlPtr != IntPtr.Zero && xmlLen > 0)
                                        {
                                            var bytes = new byte[xmlLen];
                                            Marshal.Copy(xmlPtr, bytes, 0, (int)xmlLen);
                                            xmlText = Encoding.UTF8.GetString(bytes);
                                        }
                                    }
                                    finally
                                    {
                                        if (xmlPtr != IntPtr.Zero)
                                            PlistNativeMethods.plist_to_xml_free(xmlPtr);
                                    }
                                    if (string.IsNullOrWhiteSpace(xmlText))
                                        return null;

                                    var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                    var doc = XDocument.Parse(xmlText);
                                    var rootDict = doc.Root?.Element("dict");
                                    if (rootDict is null) return null;

                                    var children = rootDict.Elements().ToList();
                                    for (int i = 0; i < children.Count; i++)
                                    {
                                        if (children[i].Name == "key" && !string.IsNullOrWhiteSpace(children[i].Value))
                                            found.Add(children[i].Value.Trim());
                                    }
                                    return found;
                                }
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppLog.Debug(() => $"NativeInstaller: batch instproxy_lookup failed: {ex.Message}");
                return null;
            }
        }, ct);
    }

    /// <summary>
    /// Builds the XML client_options plist for instproxy_install by extracting iTunesMetadata.plist
    /// and the main app's SC_Info/*.sinf from the IPA ZIP in a single fast pass.
    /// Uses Base64 &lt;data&gt; inside XML plist to completely bypass imobiledevice-net's
    /// string-marshaling bug on plist_new_data(String, ulong).
    /// </summary>
    internal static string BuildClientOptionsXml(string ipaPath)
    {
        byte[]? metadataBytes = null;
        byte[]? sinfBytes = null;

        try
        {
            using var zip = ZipFile.OpenRead(ipaPath);
            ZipArchiveEntry? bestSinf = null;

            foreach (var entry in zip.Entries)
            {
                var name = entry.FullName.Replace('\\', '/');

                if (metadataBytes is null &&
                    string.Equals(name, "iTunesMetadata.plist", StringComparison.OrdinalIgnoreCase) &&
                    entry.Length is > 0 and < 4 * 1024 * 1024)
                {
                    metadataBytes = ReadEntryBytes(entry);
                    continue;
                }

                // Main app SC_Info/*.sinf sits at Payload/<App>.app/SC_Info/<Bin>.sinf (4 path segments).
                if (name.StartsWith("Payload/", StringComparison.OrdinalIgnoreCase) &&
                    name.EndsWith(".sinf", StringComparison.OrdinalIgnoreCase) &&
                    name.Contains("/SC_Info/", StringComparison.OrdinalIgnoreCase) &&
                    entry.Length is > 0 and < 2 * 1024 * 1024)
                {
                    var depth = name.Count(c => c == '/');
                    // Prefer top-level app SC_Info (depth == 3: Payload/X.app/SC_Info/X.sinf) over PlugIns/Frameworks.
                    if (bestSinf is null ||
                        (depth == 3 && bestSinf.FullName.Replace('\\', '/').Count(c => c == '/') != 3))
                    {
                        bestSinf = entry;
                    }
                }
            }

            if (bestSinf is not null)
                sinfBytes = ReadEntryBytes(bestSinf);
        }
        catch (Exception ex)
        {
            AppLog.Info($"NativeInstaller: could not extract FairPlay metadata ({ex.Message}); proceeding with default options.");
        }

        return IpaLicense.BuildClientOptionsXmlFromBytes(metadataBytes, sinfBytes);
    }

    private static byte[] ReadEntryBytes(ZipArchiveEntry entry)
    {
        using var s = entry.Open();
        using var ms = new MemoryStream((int)Math.Min(entry.Length, int.MaxValue));
        s.CopyTo(ms);
        return ms.ToArray();
    }
}
