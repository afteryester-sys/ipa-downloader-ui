using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using IPAStudio.Core.Models;

namespace IPAStudio.Core.Services;

public sealed class FirmwareDownloadService
{
    public const long WarningDiskBufferBytes = 5L * 1024 * 1024 * 1024; // 5 GB
    public const long CriticalDiskBufferBytes = 2L * 1024 * 1024 * 1024; // 2 GB
    private static readonly TimeSpan ReadStallTimeout = TimeSpan.FromSeconds(45);

    private readonly HttpClient _http;
    private readonly SemaphoreSlim _manifestGate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    public FirmwareDownloadService(HttpClient http) => _http = http;

    public static string BuildFileName(string deviceName, string version)
    {
        var os = deviceName.Contains("iPad", StringComparison.OrdinalIgnoreCase) ? "iPadOS" : "iOS";
        var raw = $"Apple {deviceName} {os} {version}.ipsw";
        return SanitizeFileName(raw);
    }

    private static string SanitizeFileName(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return string.Concat(raw.Select(c => invalid.Contains(c) ? '_' : c)).Trim();
    }

    /// <summary>
    /// Exact device-to-filename match so e.g. "iPhone 15" never matches "iPhone 15 Pro".
    /// Matches files produced by <see cref="BuildFileName"/>: "Apple {DeviceName} {iOS|iPadOS} {version}.ipsw".
    /// </summary>
    public static bool IsFileForDevice(string fileName, string deviceName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || string.IsNullOrWhiteSpace(deviceName)) return false;
        if (!fileName.EndsWith(".ipsw", StringComparison.OrdinalIgnoreCase)) return false;

        var sanitizedDevice = SanitizeFileName(deviceName);
        var iosPrefix = $"Apple {sanitizedDevice} iOS ";
        var ipadosPrefix = $"Apple {sanitizedDevice} iPadOS ";
        return fileName.StartsWith(iosPrefix, StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith(ipadosPrefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Evaluates whether the given hour falls inside the configured schedule window.</summary>
    public static bool IsWithinSchedule(bool enabled, int startHour, int endHour, int currentHour)
    {
        if (!enabled) return true;
        startHour = Math.Clamp(startHour, 0, 23);
        endHour = Math.Clamp(endHour, 0, 23);
        currentHour = Math.Clamp(currentHour, 0, 23);
        if (startHour == endHour) return true;
        return startHour < endHour
            ? currentHour >= startHour && currentHour < endHour
            : currentHour >= startHour || currentHour < endHour;
    }

    public static bool IsWithinScheduleNow(AppSettings settings) =>
        IsWithinSchedule(settings.FirmwareScheduleEnabled, settings.FirmwareScheduleStartHour,
            settings.FirmwareScheduleEndHour, DateTime.Now.Hour);

    /// <summary>
    /// Parses a firmware version string (e.g. "27.3.1", "18.2", "9.3.5") into a comparable Version
    /// so numeric sorting never places "9.3.5" above "27.3.1".
    /// </summary>
    public static Version ParseComparableVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return new Version(0, 0, 0, 0);
        var trimmed = version.Trim();
        var end = 0;
        while (end < trimmed.Length && (char.IsDigit(trimmed[end]) || trimmed[end] == '.'))
            end++;
        var numeric = end > 0 ? trimmed[..end].Trim('.') : "";
        if (string.IsNullOrEmpty(numeric)) return new Version(0, 0, 0, 0);
        if (!numeric.Contains('.')) numeric += ".0";
        if (Version.TryParse(numeric, out var parsed))
        {
            return new Version(
                Math.Max(0, parsed.Major),
                Math.Max(0, parsed.Minor),
                Math.Max(0, parsed.Build),
                Math.Max(0, parsed.Revision));
        }
        return new Version(0, 0, 0, 0);
    }

    public static bool IsDiskFullException(Exception ex)
    {
        const int hrDiskFull = unchecked((int)0x80070070);       // ERROR_DISK_FULL
        const int hrHandleDiskFull = unchecked((int)0x80070027); // ERROR_HANDLE_DISK_FULL
        Exception? cur = ex;
        while (cur is not null)
        {
            if (cur is InsufficientDiskSpaceException) return true;
            if (cur is IOException io && (io.HResult == hrDiskFull || io.HResult == hrHandleDiskFull))
                return true;
            cur = cur.InnerException;
        }
        return false;
    }

    public void DeleteTemporaryFiles(string destination)
    {
        if (string.IsNullOrWhiteSpace(destination)) return;
        var folder = Path.GetDirectoryName(destination);
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return;
        foreach (var path in Directory.EnumerateFiles(folder, Path.GetFileName(destination) + ".*"))
        {
            if (!path.EndsWith(".download.json", StringComparison.OrdinalIgnoreCase) &&
                !path.EndsWith(".download.json.tmp", StringComparison.OrdinalIgnoreCase) &&
                !path.Contains(".part", StringComparison.OrdinalIgnoreCase) &&
                !path.EndsWith(".assembling", StringComparison.OrdinalIgnoreCase)) continue;
            try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public void CleanupInvalidTemporaryFiles(string folder, TimeSpan? maxAge = null, bool skipRecentlyModified = false)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return;
        var cutoff = DateTime.UtcNow - (maxAge ?? TimeSpan.FromDays(14));
        var activeCutoff = DateTime.UtcNow - TimeSpan.FromMinutes(10);
        foreach (var manifestPath in Directory.EnumerateFiles(folder, "*.download.json"))
        {
            try
            {
                if (skipRecentlyModified && File.GetLastWriteTimeUtc(manifestPath) >= activeCutoff)
                    continue;

                var manifest = JsonSerializer.Deserialize<FirmwareDownloadManifest>(File.ReadAllText(manifestPath), JsonOptions);
                var expectedUnifiedPath = manifestPath[..^".download.json".Length] + ".part";
                var valid = manifest is not null && manifest.ExpectedLength > 0 && manifest.Segments.Count > 0 &&
                    manifest.Segments.All(s =>
                    {
                        if (string.IsNullOrWhiteSpace(s.PartPath))
                            return false;
                        if (s.Start < 0 || s.End < s.Start || s.End >= manifest.ExpectedLength || s.Downloaded < 0)
                            return false;
                        var segLen = s.End - s.Start + 1;
                        if (s.Downloaded > segLen)
                            return false;
                        if (!File.Exists(s.PartPath))
                            return true;
                        var partLen = new FileInfo(s.PartPath).Length;
                        var isUnified = string.Equals(s.PartPath, expectedUnifiedPath, StringComparison.OrdinalIgnoreCase);
                        // Unified .part files are pre-allocated to ExpectedLength; per-segment parts are <= segment size.
                        return isUnified
                            ? partLen <= manifest.ExpectedLength
                            : partLen <= segLen;
                    });
                if (!valid) DeleteTemporaryFiles(manifestPath[..^".download.json".Length]);
            }
            catch { try { DeleteTemporaryFiles(manifestPath[..^".download.json".Length]); } catch { } }
        }
        foreach (var path in Directory.EnumerateFiles(folder, "*.assembling"))
            try { if (File.GetLastWriteTimeUtc(path) < cutoff) File.Delete(path); } catch { }
        foreach (var path in Directory.EnumerateFiles(folder, "*.download.json.tmp"))
            try { if (File.GetLastWriteTimeUtc(path) < activeCutoff) File.Delete(path); } catch { }
        foreach (var path in Directory.EnumerateFiles(folder, "*.part*"))
            try
            {
                var marker = path.LastIndexOf(".part", StringComparison.OrdinalIgnoreCase);
                if (marker > 0 && !File.Exists(path[..marker] + ".download.json") && File.GetLastWriteTimeUtc(path) < cutoff) File.Delete(path);
            }
            catch { }
    }

    private static string? ResolveDriveRoot(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        var fullPath = Path.GetFullPath(folder);
        return Path.GetPathRoot(fullPath);
    }

    /// <summary>
    /// Computes live disk space metrics for the firmware destination drive and evaluates warning/critical thresholds.
    /// </summary>
    public static DiskSpaceMetrics GetDiskSpaceMetrics(
        string folder,
        long remainingDownloadBytes = 0,
        long warningBufferBytes = WarningDiskBufferBytes,
        long criticalBufferBytes = CriticalDiskBufferBytes)
    {
        remainingDownloadBytes = Math.Max(0, remainingDownloadBytes);
        long folderBytes = 0;
        if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly))
                {
                    if (file.EndsWith(".ipsw", StringComparison.OrdinalIgnoreCase)
                        || file.Contains(".part", StringComparison.OrdinalIgnoreCase)
                        || file.EndsWith(".assembling", StringComparison.OrdinalIgnoreCase))
                    {
                        try { folderBytes += new FileInfo(file).Length; } catch { }
                    }
                }
            }
            catch { }
        }

        try
        {
            var root = ResolveDriveRoot(folder);
            if (string.IsNullOrWhiteSpace(root))
                return new DiskSpaceMetrics("", -1, -1, folderBytes, remainingDownloadBytes, -1, 0, DiskSpaceLevel.Ok);

            var drive = new DriveInfo(root);
            var totalBytes = drive.TotalSize;
            var availableBytes = drive.AvailableFreeSpace;
            var usedPercent = totalBytes > 0 ? Math.Clamp((totalBytes - availableBytes) * 100d / totalBytes, 0, 100) : 0;
            var projectedFree = availableBytes - remainingDownloadBytes;

            var level = DiskSpaceLevel.Ok;
            if (availableBytes < criticalBufferBytes || (remainingDownloadBytes > 0 && projectedFree < criticalBufferBytes))
                level = DiskSpaceLevel.Critical;
            else if (availableBytes < warningBufferBytes || (remainingDownloadBytes > 0 && projectedFree < warningBufferBytes))
                level = DiskSpaceLevel.Warning;

            return new DiskSpaceMetrics(drive.Name, totalBytes, availableBytes, folderBytes,
                remainingDownloadBytes, projectedFree, usedPercent, level);
        }
        catch
        {
            return new DiskSpaceMetrics("", -1, -1, folderBytes, remainingDownloadBytes, -1, 0, DiskSpaceLevel.Ok);
        }
    }

    /// <summary>
    /// Checks whether the target drive has sufficient free space for the download plus a 2 GB safety buffer.
    /// </summary>
    public static bool CheckDiskSpace(string folder, long requiredBytes, out long availableBytes, out string driveName)
    {
        try
        {
            var root = ResolveDriveRoot(folder);
            var drive = new DriveInfo(root ?? Path.GetFullPath(folder));
            availableBytes = drive.AvailableFreeSpace;
            driveName = drive.Name;
            return availableBytes >= (Math.Max(0, requiredBytes) + CriticalDiskBufferBytes);
        }
        catch
        {
            availableBytes = -1;
            driveName = "";
            return true;
        }
    }

    /// <summary>
    /// Prunes local .ipsw files belonging strictly to the specified device that are not in <paramref name="keepFileNames"/>.
    /// Used right when a new download starts for that device so other devices' firmwares remain untouched.
    /// </summary>
    public int PruneObsoleteFirmwaresForDevice(string folder, FirmwareDevice device, IEnumerable<string> keepFileNames, out long freedBytes)
    {
        freedBytes = 0;
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) || string.IsNullOrWhiteSpace(device.Name))
            return 0;

        var keepSet = new HashSet<string>(
            keepFileNames.Where(n => !string.IsNullOrWhiteSpace(n)).Select(Path.GetFileName)!,
            StringComparer.OrdinalIgnoreCase);
        int deletedCount = 0;
        foreach (var file in Directory.EnumerateFiles(folder, "*.ipsw"))
        {
            var name = Path.GetFileName(file);
            if (!IsFileForDevice(name, device.Name) || keepSet.Contains(name))
                continue;
            try
            {
                var len = new FileInfo(file).Length;
                File.Delete(file);
                freedBytes += len;
                deletedCount++;
            }
            catch { }
        }
        return deletedCount;
    }

    /// <summary>
    /// Prunes local .ipsw files belonging to monitored models whose firmware version is no longer signed.
    /// Uses exact device-name prefix matching so "iPhone 15" never matches "iPhone 15 Pro".
    /// </summary>
    public int PruneObsoleteFirmwares(string folder, IEnumerable<FirmwareDevice> monitoredDevices, IEnumerable<string> activeSignedFileNames)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return 0;
        var activeSet = new HashSet<string>(activeSignedFileNames, StringComparer.OrdinalIgnoreCase);
        var devices = monitoredDevices.ToList();
        int deletedCount = 0;
        foreach (var file in Directory.EnumerateFiles(folder, "*.ipsw"))
        {
            var name = Path.GetFileName(file);
            bool isMonitored = devices.Any(d => IsFileForDevice(name, d.Name));
            if (isMonitored && !activeSet.Contains(name))
            {
                try
                {
                    File.Delete(file);
                    deletedCount++;
                }
                catch { }
            }
        }
        return deletedCount;
    }

    /// <summary>
    /// Lists downloads that were interrupted, read straight from the manifests left on disk.
    /// Used at startup to offer resuming instead of silently leaving half a firmware behind.
    /// </summary>
    public IReadOnlyList<FirmwarePendingDownload> FindPendingDownloads(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return Array.Empty<FirmwarePendingDownload>();
        var pending = new List<FirmwarePendingDownload>();
        foreach (var manifestPath in Directory.EnumerateFiles(folder, "*.download.json"))
        {
            try
            {
                var manifest = JsonSerializer.Deserialize<FirmwareDownloadManifest>(File.ReadAllText(manifestPath), JsonOptions);
                if (manifest is null || manifest.ExpectedLength <= 0 || manifest.Segments.Count == 0) continue;
                // The destination already existing means the run finished after the manifest
                // was written; there is nothing left to resume.
                if (File.Exists(manifest.DestinationPath) &&
                    new FileInfo(manifest.DestinationPath).Length == manifest.ExpectedLength) continue;
                var downloaded = manifest.Segments.Sum(s =>
                {
                    if (string.IsNullOrWhiteSpace(s.PartPath) || s.End < s.Start || s.Downloaded < 0) return 0L;
                    var expected = s.End - s.Start + 1;
                    if (s.PartPath.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                    {
                        return File.Exists(s.PartPath) ? Math.Clamp(s.Downloaded, 0, expected) : 0L;
                    }
                    var onDisk = File.Exists(s.PartPath) ? new FileInfo(s.PartPath).Length : 0;
                    return Math.Clamp(onDisk, 0, expected);
                });
                pending.Add(new FirmwarePendingDownload(manifestPath, manifest.DestinationPath,
                    Path.GetFileName(manifest.DestinationPath), manifest.Url, manifest.Sha1,
                    manifest.ExpectedLength, downloaded));
            }
            catch { /* a corrupt manifest is handled by CleanupInvalidTemporaryFiles */ }
        }
        return pending.OrderBy(p => p.FileName, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Resumes an interrupted download using only what its manifest recorded.</summary>
    public Task<string> ResumeAsync(
        FirmwarePendingDownload pending,
        int segmentCount,
        IProgress<FirmwareDownloadProgress>? progress,
        CancellationToken ct,
        bool verifyHash = true,
        SemaphoreSlim? assemblyGate = null,
        Action<DiskSpaceMetrics>? onDiskWarning = null,
        long criticalDiskBufferBytes = CriticalDiskBufferBytes)
    {
        var folder = Path.GetDirectoryName(pending.DestinationPath);
        if (string.IsNullOrWhiteSpace(folder)) throw new InvalidDataException("The interrupted download has no folder.");
        var firmware = new FirmwareRelease
        {
            Url = pending.Url,
            Sha1 = pending.Sha1,
            FileSize = pending.Total,
        };
        return DownloadToAsync(firmware, folder, pending.DestinationPath, segmentCount, progress, ct, verifyHash, assemblyGate, onDiskWarning, criticalDiskBufferBytes);
    }

    public Task<string> DownloadAsync(
        FirmwareDevice device,
        FirmwareRelease firmware,
        string folder,
        int segmentCount,
        IProgress<FirmwareDownloadProgress>? progress,
        CancellationToken ct,
        bool verifyHash = true,
        Action<DiskSpaceMetrics>? onDiskWarning = null,
        long criticalDiskBufferBytes = CriticalDiskBufferBytes) =>
        DownloadToAsync(firmware, folder, Path.Combine(folder, BuildFileName(device.Name, firmware.Version)),
            segmentCount, progress, ct, verifyHash, null, onDiskWarning, criticalDiskBufferBytes);

    public Task<string> DownloadToFileAsync(
        FirmwareRelease firmware,
        string destinationPath,
        int segmentCount,
        IProgress<FirmwareDownloadProgress>? progress,
        CancellationToken ct,
        bool verifyHash = true,
        SemaphoreSlim? assemblyGate = null,
        Action<DiskSpaceMetrics>? onDiskWarning = null,
        long criticalDiskBufferBytes = CriticalDiskBufferBytes) =>
        DownloadToAsync(firmware, Path.GetDirectoryName(destinationPath) ?? "", destinationPath, segmentCount, progress, ct, verifyHash, assemblyGate, onDiskWarning, criticalDiskBufferBytes);

    private async Task<string> DownloadToAsync(
        FirmwareRelease firmware,
        string folder,
        string destination,
        int segmentCount,
        IProgress<FirmwareDownloadProgress>? progress,
        CancellationToken ct,
        bool verifyHash = true,
        SemaphoreSlim? assemblyGate = null,
        Action<DiskSpaceMetrics>? onDiskWarning = null,
        long criticalDiskBufferBytes = CriticalDiskBufferBytes)
    {
        Directory.CreateDirectory(folder);
        segmentCount = Math.Clamp(segmentCount, 1, 16);
        criticalDiskBufferBytes = Math.Max(0, criticalDiskBufferBytes);
        var manifestPath = destination + ".download.json";

        // Skip recently modified manifests so parallel downloads in the same folder are never disturbed.
        CleanupInvalidTemporaryFiles(folder, skipRecentlyModified: true);
        using var headResponse = await SendWithReconnectAsync(() => new HttpRequestMessage(HttpMethod.Head, firmware.Url), ct).ConfigureAwait(false);
        headResponse.EnsureSuccessStatusCode();
        var length = headResponse.Content.Headers.ContentLength ?? firmware.FileSize;
        if (length <= 0) throw new InvalidDataException("The server did not report firmware size.");
        var acceptsRanges = headResponse.Headers.AcceptRanges.Contains("bytes")
            || !headResponse.Headers.AcceptRanges.Any(v => string.Equals(v, "none", StringComparison.OrdinalIgnoreCase));
        if (!acceptsRanges) segmentCount = 1;

        var headETag = headResponse.Headers.ETag?.Tag;
        var headLastModified = headResponse.Content.Headers.LastModified;
        var manifest = await LoadCompatibleManifestAsync(manifestPath, firmware.Url, destination, length, headETag, headLastModified, ct)
            .ConfigureAwait(false);
        if (manifest is null)
        {
            manifest = CreateManifest(firmware, destination, length, segmentCount, headResponse);
        }
        else if (!acceptsRanges)
        {
            // A server that cannot honor Range cannot safely resume an appended file.
            // Keep the final destination untouched, but restart its temporary segment.
            foreach (var stale in manifest.Segments)
                if (File.Exists(stale.PartPath)) try { File.Delete(stale.PartPath); } catch { }
            manifest = CreateManifest(firmware, destination, length, 1, headResponse);
        }

        var sharedPartPath = destination + ".part";
        var isUnifiedPart = manifest.Segments.All(s => string.Equals(s.PartPath, sharedPartPath, StringComparison.OrdinalIgnoreCase));

        long existingAllocatedBytes = 0;
        if (isUnifiedPart)
        {
            var partExists = File.Exists(sharedPartPath);
            var partLen = partExists ? new FileInfo(sharedPartPath).Length : 0;
            if (!partExists || partLen != length)
            {
                // Partial file is missing or wrong size: reset segment progress so we never skip
                // downloading missing ranges and silently produce a zero-filled corrupt file.
                foreach (var seg in manifest.Segments) seg.Downloaded = 0;
            }
            existingAllocatedBytes = partExists ? partLen : 0;
        }
        else
        {
            foreach (var seg in manifest.Segments)
            {
                var segExpected = seg.End - seg.Start + 1;
                var segLen = File.Exists(seg.PartPath) ? new FileInfo(seg.PartPath).Length : 0;
                seg.Downloaded = Math.Clamp(segLen, 0, segExpected);
                existingAllocatedBytes += seg.Downloaded;
            }
        }

        // Pre-flight disk check before allocating/extending temporary files on disk.
        var extraBytesNeeded = Math.Max(0, length - existingAllocatedBytes);
        var preMetrics = GetDiskSpaceMetrics(folder, extraBytesNeeded, WarningDiskBufferBytes, criticalDiskBufferBytes);
        if (preMetrics.IsAvailable)
        {
            if (preMetrics.Level == DiskSpaceLevel.Critical)
            {
                throw new InsufficientDiskSpaceException(
                    $"Insufficient disk space on {preMetrics.DriveName}: available {preMetrics.AvailableBytes / 1024d / 1024d / 1024d:F1} GB, required {extraBytesNeeded / 1024d / 1024d / 1024d:F1} GB.",
                    preMetrics.DriveName, preMetrics.AvailableBytes, extraBytesNeeded + criticalDiskBufferBytes);
            }
            if (preMetrics.Level == DiskSpaceLevel.Warning)
            {
                onDiskWarning?.Invoke(preMetrics);
            }
        }

        await SaveManifestAsync(manifestPath, manifest, null, ct).ConfigureAwait(false);

        if (isUnifiedPart)
        {
            if (!File.Exists(sharedPartPath) || new FileInfo(sharedPartPath).Length != length)
            {
                try
                {
                    await using var initFs = new FileStream(sharedPartPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);
                    initFs.SetLength(length);
                }
                catch (IOException ioEx) when (IsDiskFullException(ioEx))
                {
                    var m = GetDiskSpaceMetrics(folder, length, WarningDiskBufferBytes, criticalDiskBufferBytes);
                    throw new InsufficientDiskSpaceException(
                        $"Insufficient disk space on {m.DriveName} while allocating firmware file.",
                        m.DriveName, m.AvailableBytes, length + criticalDiskBufferBytes, ioEx);
                }
                catch (IOException)
                {
                    // Non-fatal pre-allocation failure (e.g. filesystem doesn't support SetLength).
                }
            }
        }

        long initialBytes = manifest.Segments.Sum(s => Math.Clamp(s.Downloaded, 0, s.End - s.Start + 1));
        long sessionBytes = 0;
        var flushedBytes = manifest.Segments.Select(s => Math.Clamp(s.Downloaded, 0, s.End - s.Start + 1)).ToArray();
        var segmentIndices = manifest.Segments.Select((s, i) => (Segment: s, Index: i)).ToList();

        if (initialBytes > 0)
        {
            progress?.Report(new FirmwareDownloadProgress(initialBytes, length, 0));
        }

        var lastReportSw = Stopwatch.StartNew();
        long lastReportedBytes = 0;
        long lastReportTimestampMs = 0;
        double smoothedSpeed = 0;
        var progressSync = new object();
        long lastSaveMs = 0;
        long lastDiskCheckMs = 0;
        int diskWarningRaised = preMetrics.Level == DiskSpaceLevel.Warning ? 1 : 0;

        try
        {
            await Parallel.ForEachAsync(segmentIndices, new ParallelOptions
            {
                MaxDegreeOfParallelism = segmentCount,
                CancellationToken = ct,
            }, async (entry, token) =>
            {
                var segment = entry.Segment;
                var segIndex = entry.Index;
                Directory.CreateDirectory(Path.GetDirectoryName(segment.PartPath)!);
                var expected = segment.End - segment.Start + 1;
                var isSegmentUnified = string.Equals(segment.PartPath, sharedPartPath, StringComparison.OrdinalIgnoreCase);
                if (!isSegmentUnified)
                {
                    var existing = File.Exists(segment.PartPath) ? new FileInfo(segment.PartPath).Length : 0;
                    segment.Downloaded = Math.Clamp(existing, 0, expected);
                    Interlocked.Exchange(ref flushedBytes[segIndex], segment.Downloaded);
                }
                if (segment.Downloaded >= expected) return;

                HttpResponseMessage response;
                bool restartedFromZero = false;
                while (true)
                {
                    var requestStart = segment.Start + segment.Downloaded;
                    response = await SendWithReconnectAsync(() =>
                    {
                        var request = new HttpRequestMessage(HttpMethod.Get, firmware.Url);
                        if (requestStart > 0 || segment.End < length - 1)
                            request.Headers.Range = new RangeHeaderValue(requestStart, segment.End);
                        if (!string.IsNullOrWhiteSpace(manifest.ETag) && segment.Downloaded > 0)
                            request.Headers.TryAddWithoutValidation("If-Range", manifest.ETag);
                        return request;
                    }, token).ConfigureAwait(false);

                    if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                    {
                        response.Dispose();
                        if (segment.Downloaded >= expected) return;
                        if (restartedFromZero)
                            throw new InvalidDataException("Server rejected byte range request (HTTP 416).");
                        restartedFromZero = true;
                        Interlocked.Add(ref sessionBytes, -segment.Downloaded);
                        segment.Downloaded = 0;
                        Interlocked.Exchange(ref flushedBytes[segIndex], 0);
                        continue;
                    }

                    if (segment.Downloaded > 0 && response.StatusCode != HttpStatusCode.PartialContent)
                    {
                        if (manifest.Segments.Count == 1 && response.StatusCode == HttpStatusCode.OK)
                        {
                            // Single-segment server ignored Range (or ETag invalidated If-Range):
                            // safely restart from byte 0 instead of appending at the middle offset.
                            Interlocked.Add(ref sessionBytes, -segment.Downloaded);
                            segment.Downloaded = 0;
                            Interlocked.Exchange(ref flushedBytes[segIndex], 0);
                            if (response.Headers.ETag?.Tag is { Length: > 0 } newTag)
                                manifest.ETag = newTag;
                            if (response.Content.Headers.LastModified.HasValue)
                                manifest.LastModified = response.Content.Headers.LastModified;
                            restartedFromZero = true;
                            break;
                        }
                        response.Dispose();
                        throw new InvalidDataException("Apple CDN did not honor the Range request; the partial file was kept.");
                    }

                    response.EnsureSuccessStatusCode();
                    break;
                }

                using (response)
                {
                    var fileMode = isSegmentUnified
                        ? FileMode.Open
                        : (segment.Downloaded == 0 || restartedFromZero ? FileMode.Create : FileMode.Append);
                    await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                    await using var output = isSegmentUnified
                        ? new FileStream(sharedPartPath, fileMode, FileAccess.Write, FileShare.ReadWrite, 2 * 1024 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess)
                        : new FileStream(segment.PartPath, fileMode, FileAccess.Write, FileShare.ReadWrite, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);

                    if (isSegmentUnified)
                    {
                        output.Seek(segment.Start + segment.Downloaded, SeekOrigin.Begin);
                    }

                    var buffer = new byte[2 * 1024 * 1024];

                    try
                    {
                        while (segment.Downloaded < expected)
                        {
                            int read;
                            using (var stallCts = CancellationTokenSource.CreateLinkedTokenSource(token))
                            {
                                stallCts.CancelAfter(ReadStallTimeout);
                                try
                                {
                                    read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, expected - segment.Downloaded)), stallCts.Token)
                                        .ConfigureAwait(false);
                                }
                                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                                {
                                    throw new IOException($"Firmware download stalled for {(int)ReadStallTimeout.TotalSeconds} seconds.");
                                }
                            }
                            if (read == 0) break;

                            try
                            {
                                await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                            }
                            catch (IOException ioEx) when (IsDiskFullException(ioEx))
                            {
                                var m = GetDiskSpaceMetrics(folder, 0, WarningDiskBufferBytes, criticalDiskBufferBytes);
                                throw new InsufficientDiskSpaceException(
                                    $"Insufficient disk space on {m.DriveName} while writing firmware.",
                                    m.DriveName, m.AvailableBytes, criticalDiskBufferBytes, ioEx);
                            }

                            segment.Downloaded += read;
                            Interlocked.Add(ref sessionBytes, read);

                            var currentTotalSession = Interlocked.Read(ref sessionBytes);
                            var nowMs = lastReportSw.ElapsedMilliseconds;

                            // Throttle UI progress updates to ~300ms intervals with Exponential Moving Average for speed
                            if (nowMs - Interlocked.Read(ref lastReportTimestampMs) >= 280)
                            {
                                lock (progressSync)
                                {
                                    var elapsedMs = lastReportSw.ElapsedMilliseconds;
                                    var deltaMs = elapsedMs - lastReportTimestampMs;
                                    if (deltaMs >= 250)
                                    {
                                        var deltaBytes = currentTotalSession - lastReportedBytes;
                                        var instantSpeed = deltaMs > 0 ? (deltaBytes * 1000.0) / deltaMs : 0;
                                        smoothedSpeed = smoothedSpeed <= 0 ? instantSpeed : (0.25 * instantSpeed + 0.75 * smoothedSpeed);
                                        lastReportedBytes = currentTotalSession;
                                        lastReportTimestampMs = elapsedMs;

                                        var downloaded = Math.Clamp(initialBytes + currentTotalSession, 0, length);
                                        progress?.Report(new FirmwareDownloadProgress(downloaded, length, Math.Max(0, smoothedSpeed)));
                                    }
                                }
                            }

                            // Periodic disk space safeguard check every ~1.5s while writing.
                            if (nowMs - Interlocked.Read(ref lastDiskCheckMs) >= 1500)
                            {
                                Interlocked.Exchange(ref lastDiskCheckMs, nowMs);
                                var liveMetrics = GetDiskSpaceMetrics(folder, 0, WarningDiskBufferBytes, criticalDiskBufferBytes);
                                if (liveMetrics.IsAvailable)
                                {
                                    if (liveMetrics.AvailableBytes < criticalDiskBufferBytes)
                                    {
                                        try { await output.FlushAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                                        Interlocked.Exchange(ref flushedBytes[segIndex], segment.Downloaded);
                                        await SaveManifestAsync(manifestPath, manifest, flushedBytes, CancellationToken.None).ConfigureAwait(false);
                                        throw new InsufficientDiskSpaceException(
                                            $"Download stopped: critically low disk space on {liveMetrics.DriveName} ({liveMetrics.AvailableBytes / 1024d / 1024d / 1024d:F1} GB free).",
                                            liveMetrics.DriveName, liveMetrics.AvailableBytes, criticalDiskBufferBytes);
                                    }
                                    if (liveMetrics.AvailableBytes < WarningDiskBufferBytes
                                        && Interlocked.CompareExchange(ref diskWarningRaised, 1, 0) == 0)
                                    {
                                        onDiskWarning?.Invoke(liveMetrics);
                                    }
                                }
                            }

                            if (nowMs - Interlocked.Read(ref lastSaveMs) >= 1200)
                            {
                                Interlocked.Exchange(ref lastSaveMs, nowMs);
                                await output.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                                Interlocked.Exchange(ref flushedBytes[segIndex], segment.Downloaded);
                                await SaveManifestAsync(manifestPath, manifest, flushedBytes, CancellationToken.None).ConfigureAwait(false);
                            }
                        }
                    }
                    finally
                    {
                        // Always flush buffered bytes to disk before updating flushedBytes/closing stream.
                        try
                        {
                            await output.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                            Interlocked.Exchange(ref flushedBytes[segIndex], segment.Downloaded);
                        }
                        catch { }
                    }
                    if (segment.Downloaded != expected) throw new EndOfStreamException("Firmware download ended before the segment was complete.");
                }
            }).ConfigureAwait(false);
        }
        catch (InsufficientDiskSpaceException)
        {
            try
            {
                await SaveManifestAsync(manifestPath, manifest, flushedBytes, CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
            throw;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            try
            {
                await SaveManifestAsync(manifestPath, manifest, flushedBytes, CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
            throw new OperationCanceledException(ct);
        }
        catch (Exception)
        {
            // Persist flushed progress on network/stream errors too so reconnect resumes from exact flushed byte.
            try
            {
                await SaveManifestAsync(manifestPath, manifest, flushedBytes, CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
            throw;
        }

        await SaveManifestAsync(manifestPath, manifest, flushedBytes, ct).ConfigureAwait(false);

        bool gateAcquired = false;
        try
        {
            if (assemblyGate is not null)
            {
                await assemblyGate.WaitAsync(ct).ConfigureAwait(false);
                gateAcquired = true;
            }

            var temp = destination + ".assembling";

            if (isUnifiedPart && File.Exists(sharedPartPath))
            {
                // Instant zero-copy path: file is already assembled directly during download!
                progress?.Report(new FirmwareDownloadProgress(length, length, 0, "assembling", 100));
                temp = sharedPartPath;
            }
            else if (manifest.Segments.Count == 1 && File.Exists(manifest.Segments[0].PartPath))
            {
                // Fast-path: single segment direct move (instantaneous, zero disk copy overhead)
                if (File.Exists(temp)) File.Delete(temp);
                File.Move(manifest.Segments[0].PartPath, temp, true);
            }
            else
            {
                progress?.Report(new FirmwareDownloadProgress(length, length, 0, "assembling", 0));
                var copyBuffer = new byte[8 * 1024 * 1024]; // 8 MB buffer for high throughput
                long assembledBytes = 0;
                var assembleSw = Stopwatch.StartNew();
                long lastAssembleReport = 0;
                long lastAssembleDiskCheckMs = 0;

                await using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 8 * 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    try { output.SetLength(length); } catch { }
                    foreach (var segment in manifest.Segments.OrderBy(s => s.Start))
                    {
                        await using var input = new FileStream(segment.PartPath, FileMode.Open, FileAccess.Read, FileShare.Read, 8 * 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        int read;
                        while ((read = await input.ReadAsync(copyBuffer.AsMemory(0, copyBuffer.Length), ct).ConfigureAwait(false)) > 0)
                        {
                            try
                            {
                                await output.WriteAsync(copyBuffer.AsMemory(0, read), ct).ConfigureAwait(false);
                            }
                            catch (IOException ioEx) when (IsDiskFullException(ioEx))
                            {
                                var m = GetDiskSpaceMetrics(folder, 0, WarningDiskBufferBytes, criticalDiskBufferBytes);
                                throw new InsufficientDiskSpaceException(
                                    $"Insufficient disk space on {m.DriveName} while assembling firmware.",
                                    m.DriveName, m.AvailableBytes, criticalDiskBufferBytes, ioEx);
                            }
                            assembledBytes += read;
                            var nowMs = assembleSw.ElapsedMilliseconds;
                            if (nowMs - lastAssembleReport >= 250)
                            {
                                lastAssembleReport = nowMs;
                                var pct = length > 0 ? (assembledBytes * 100.0 / length) : 100;
                                progress?.Report(new FirmwareDownloadProgress(length, length, 0, "assembling", pct));
                            }
                            if (nowMs - lastAssembleDiskCheckMs >= 1500)
                            {
                                lastAssembleDiskCheckMs = nowMs;
                                var asmMetrics = GetDiskSpaceMetrics(folder, 0, WarningDiskBufferBytes, criticalDiskBufferBytes);
                                if (asmMetrics.IsAvailable && asmMetrics.AvailableBytes < criticalDiskBufferBytes)
                                {
                                    throw new InsufficientDiskSpaceException(
                                        $"Assembly stopped: critically low disk space on {asmMetrics.DriveName} ({asmMetrics.AvailableBytes / 1024d / 1024d / 1024d:F1} GB free).",
                                        asmMetrics.DriveName, asmMetrics.AvailableBytes, criticalDiskBufferBytes);
                                }
                            }
                        }
                    }
                }
                progress?.Report(new FirmwareDownloadProgress(length, length, 0, "assembling", 100));
            }

            if (new FileInfo(temp).Length != length) throw new InvalidDataException("Downloaded firmware size does not match the API response.");
            if (verifyHash && !string.IsNullOrWhiteSpace(firmware.Sha1))
            {
                progress?.Report(new FirmwareDownloadProgress(length, length, 0, "verifying", 0));
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                await using var input = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read, 8 * 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var verifyBuffer = new byte[8 * 1024 * 1024];
                long hashedBytes = 0;
                var verifySw = Stopwatch.StartNew();
                long lastVerifyReport = 0;
                int read;
                while ((read = await input.ReadAsync(verifyBuffer.AsMemory(0, verifyBuffer.Length), ct).ConfigureAwait(false)) > 0)
                {
                    sha.AppendData(verifyBuffer, 0, read);
                    hashedBytes += read;
                    var nowMs = verifySw.ElapsedMilliseconds;
                    if (nowMs - lastVerifyReport >= 250)
                    {
                        lastVerifyReport = nowMs;
                        var pct = length > 0 ? (hashedBytes * 100.0 / length) : 100;
                        progress?.Report(new FirmwareDownloadProgress(length, length, 0, "verifying", pct));
                    }
                }
                var actual = Convert.ToHexString(sha.GetHashAndReset());
                if (!actual.Equals(firmware.Sha1, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Firmware SHA-1 verification failed. Partial files were kept for diagnosis.");
                progress?.Report(new FirmwareDownloadProgress(length, length, 0, "verifying", 100));
            }
            File.Move(temp, destination, true);
            foreach (var segment in manifest.Segments) { if (File.Exists(segment.PartPath) && !string.Equals(segment.PartPath, temp, StringComparison.OrdinalIgnoreCase)) File.Delete(segment.PartPath); }
            if (File.Exists(manifestPath)) File.Delete(manifestPath);
            progress?.Report(new FirmwareDownloadProgress(length, length, 0));
            return destination;
        }
        finally
        {
            if (gateAcquired)
            {
                assemblyGate!.Release();
            }
        }
    }

    private async Task<HttpResponseMessage> SendWithReconnectAsync(Func<HttpRequestMessage> requestFactory, CancellationToken ct)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            TimeSpan? retryAfterDelay = null;
            try
            {
                using var request = requestFactory();
                var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if ((int)response.StatusCode < 500
                    && response.StatusCode != HttpStatusCode.RequestTimeout
                    && response.StatusCode != HttpStatusCode.TooManyRequests)
                {
                    return response;
                }
                if (response.Headers.RetryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
                {
                    retryAfterDelay = delta > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : delta;
                }
                response.Dispose();
            }
            catch (Exception ex) when ((ex is HttpRequestException or IOException or TaskCanceledException) && !ct.IsCancellationRequested)
            {
                last = ex;
            }
            var delay = retryAfterDelay ?? TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, attempt)));
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
        throw new HttpRequestException("The firmware server is still unavailable after reconnect attempts.", last);
    }

    private static FirmwareDownloadManifest CreateManifest(FirmwareRelease fw, string path, long length, int count, HttpResponseMessage head)
    {
        var manifest = new FirmwareDownloadManifest
        {
            Url = fw.Url, DestinationPath = path, ExpectedLength = length, Sha1 = fw.Sha1,
            ETag = head.Headers.ETag?.Tag, LastModified = head.Content.Headers.LastModified,
        };
        var partSize = (long)Math.Ceiling(length / (double)count);
        var sharedPartPath = path + ".part";
        for (var i = 0; i < count; i++)
        {
            var start = i * partSize;
            var end = Math.Min(length - 1, start + partSize - 1);
            if (start <= end) manifest.Segments.Add(new FirmwareSegment { Start = start, End = end, PartPath = sharedPartPath });
        }
        return manifest;
    }

    internal static Task<FirmwareDownloadManifest?> LoadCompatibleManifestAsync(string path, string url, string destination, long length, CancellationToken ct) =>
        LoadCompatibleManifestAsync(path, url, destination, length, null, null, ct);

    internal static Task<FirmwareDownloadManifest?> LoadCompatibleManifestAsync(string path, string url, string destination, long length, string? expectedETag, CancellationToken ct) =>
        LoadCompatibleManifestAsync(path, url, destination, length, expectedETag, null, ct);

    internal static async Task<FirmwareDownloadManifest?> LoadCompatibleManifestAsync(string path, string url, string destination, long length, string? expectedETag, DateTimeOffset? expectedLastModified, CancellationToken ct)
    {
        if (!File.Exists(path)) return null;
        try
        {
            await using var stream = File.OpenRead(path);
            var value = await JsonSerializer.DeserializeAsync<FirmwareDownloadManifest>(stream, JsonOptions, ct).ConfigureAwait(false);
            if (value is null || value.Url != url || value.DestinationPath != destination || value.ExpectedLength != length) return null;
            if (value.Segments.Count == 0) return null;
            if (value.Segments.Any(s => string.IsNullOrWhiteSpace(s.PartPath) || s.Start < 0 || s.End < s.Start || s.End >= length || s.Downloaded < 0 || s.Downloaded > (s.End - s.Start + 1)))
                return null;
            // If both manifest and server report an ETag and they differ, the remote asset changed.
            if (!string.IsNullOrWhiteSpace(value.ETag) && !string.IsNullOrWhiteSpace(expectedETag))
            {
                if (!string.Equals(value.ETag, expectedETag, StringComparison.Ordinal))
                    return null;
            }
            else if (value.LastModified.HasValue && expectedLastModified.HasValue
                     && value.LastModified.Value != expectedLastModified.Value)
            {
                // Fallback when ETag is absent: Last-Modified change means the remote asset changed.
                return null;
            }
            return value;
        }
        catch { return null; }
    }

    private async Task SaveManifestAsync(string path, FirmwareDownloadManifest manifest, long[]? flushedSnapshot, CancellationToken ct)
    {
        await _manifestGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var toWrite = flushedSnapshot is null
                ? manifest
                : new FirmwareDownloadManifest
                {
                    Url = manifest.Url,
                    DestinationPath = manifest.DestinationPath,
                    ExpectedLength = manifest.ExpectedLength,
                    ETag = manifest.ETag,
                    LastModified = manifest.LastModified,
                    Sha1 = manifest.Sha1,
                    Segments = manifest.Segments.Select((s, i) => new FirmwareSegment
                    {
                        Start = s.Start,
                        End = s.End,
                        Downloaded = i < flushedSnapshot.Length
                            ? Math.Clamp(Interlocked.Read(ref flushedSnapshot[i]), 0, s.End - s.Start + 1)
                            : Math.Clamp(s.Downloaded, 0, s.End - s.Start + 1),
                        PartPath = s.PartPath,
                    }).ToList(),
                };

            var temp = path + ".tmp";
            await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, true))
            {
                await JsonSerializer.SerializeAsync(stream, toWrite, JsonOptions, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            File.Move(temp, path, true);
        }
        finally
        {
            _manifestGate.Release();
        }
    }
}
