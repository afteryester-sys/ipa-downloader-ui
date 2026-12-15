using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using IPAStudio.Core.Models;

namespace IPAStudio.Core.Services;

public sealed class FirmwareDownloadService
{
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _manifestGate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public FirmwareDownloadService(HttpClient http) => _http = http;

    public static string BuildFileName(string deviceName, string version)
    {
        var os = deviceName.Contains("iPad", StringComparison.OrdinalIgnoreCase) ? "iPadOS" : "iOS";
        var raw = $"Apple {deviceName} {os} {version}.ipsw";
        var invalid = Path.GetInvalidFileNameChars();
        return string.Concat(raw.Select(c => invalid.Contains(c) ? '_' : c)).Trim();
    }

    public void DeleteTemporaryFiles(string destination)
    {
        if (string.IsNullOrWhiteSpace(destination)) return;
        var folder = Path.GetDirectoryName(destination);
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return;
        foreach (var path in Directory.EnumerateFiles(folder, Path.GetFileName(destination) + ".*"))
        {
            if (!path.EndsWith(".download.json", StringComparison.OrdinalIgnoreCase) &&
                !path.Contains(".part", StringComparison.OrdinalIgnoreCase) &&
                !path.EndsWith(".assembling", StringComparison.OrdinalIgnoreCase)) continue;
            try { File.Delete(path); } catch (IOException) { }
        }
    }

    public void CleanupInvalidTemporaryFiles(string folder, TimeSpan? maxAge = null)
    {
        if (!Directory.Exists(folder)) return;
        var cutoff = DateTime.UtcNow - (maxAge ?? TimeSpan.FromDays(14));
        foreach (var manifestPath in Directory.EnumerateFiles(folder, "*.download.json"))
        {
            try
            {
                var manifest = JsonSerializer.Deserialize<FirmwareDownloadManifest>(File.ReadAllText(manifestPath), JsonOptions);
                var expectedUnifiedPath = manifestPath[..^".download.json".Length] + ".part";
                var valid = manifest is not null && manifest.ExpectedLength > 0 && manifest.Segments.Count > 0 &&
                    manifest.Segments.All(s =>
                    {
                        if (s.Start < 0 || s.End < s.Start || s.End >= manifest.ExpectedLength)
                            return false;
                        if (!File.Exists(s.PartPath))
                            return true;
                        var partLen = new FileInfo(s.PartPath).Length;
                        var isUnified = string.Equals(s.PartPath, expectedUnifiedPath, StringComparison.OrdinalIgnoreCase);
                        // Unified .part files are pre-allocated to ExpectedLength; per-segment parts are <= segment size.
                        return isUnified
                            ? partLen <= manifest.ExpectedLength && s.Downloaded <= (s.End - s.Start + 1)
                            : partLen <= (s.End - s.Start + 1);
                    });
                if (!valid) DeleteTemporaryFiles(manifestPath[..^".download.json".Length]);
            }
            catch { try { DeleteTemporaryFiles(manifestPath[..^".download.json".Length]); } catch { } }
        }
        foreach (var path in Directory.EnumerateFiles(folder, "*.assembling"))
            try { if (File.GetLastWriteTimeUtc(path) < cutoff) File.Delete(path); } catch { }
        foreach (var path in Directory.EnumerateFiles(folder, "*.part*"))
            try
            {
                var marker = path.LastIndexOf(".part", StringComparison.OrdinalIgnoreCase);
                if (marker > 0 && !File.Exists(path[..marker] + ".download.json") && File.GetLastWriteTimeUtc(path) < cutoff) File.Delete(path);
            }
            catch { }
    }

    /// <summary>
    /// Checks whether the target drive has sufficient free space for the download plus a 2 GB safety buffer.
    /// </summary>
    public static bool CheckDiskSpace(string folder, long requiredBytes, out long availableBytes, out string driveName)
    {
        try
        {
            var fullPath = Path.GetFullPath(folder);
            var root = Path.GetPathRoot(fullPath);
            var drive = new DriveInfo(root ?? fullPath);
            availableBytes = drive.AvailableFreeSpace;
            driveName = drive.Name;
            return availableBytes >= (requiredBytes + 2_147_483_648L);
        }
        catch
        {
            availableBytes = -1;
            driveName = "";
            return true;
        }
    }

    /// <summary>
    /// Prunes local .ipsw files belonging to monitored models whose firmware version is no longer signed.
    /// </summary>
    public int PruneObsoleteFirmwares(string folder, IEnumerable<FirmwareDevice> monitoredDevices, IEnumerable<string> activeSignedFileNames)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return 0;
        var activeSet = new HashSet<string>(activeSignedFileNames, StringComparer.OrdinalIgnoreCase);
        int deletedCount = 0;
        foreach (var file in Directory.EnumerateFiles(folder, "*.ipsw"))
        {
            var name = Path.GetFileName(file);
            bool isMonitored = monitoredDevices.Any(d => name.Contains(d.Name, StringComparison.OrdinalIgnoreCase));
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
                    var expected = s.End - s.Start + 1;
                    if (s.PartPath.EndsWith(".part", StringComparison.OrdinalIgnoreCase) && File.Exists(s.PartPath))
                    {
                        return Math.Clamp(s.Downloaded, 0, expected);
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
        SemaphoreSlim? assemblyGate = null)
    {
        var folder = Path.GetDirectoryName(pending.DestinationPath);
        if (string.IsNullOrWhiteSpace(folder)) throw new InvalidDataException("The interrupted download has no folder.");
        var firmware = new FirmwareRelease
        {
            Url = pending.Url,
            Sha1 = pending.Sha1,
            FileSize = pending.Total,
        };
        return DownloadToAsync(firmware, folder, pending.DestinationPath, segmentCount, progress, ct, verifyHash, assemblyGate);
    }

    public Task<string> DownloadAsync(
        FirmwareDevice device,
        FirmwareRelease firmware,
        string folder,
        int segmentCount,
        IProgress<FirmwareDownloadProgress>? progress,
        CancellationToken ct,
        bool verifyHash = true) =>
        DownloadToAsync(firmware, folder, Path.Combine(folder, BuildFileName(device.Name, firmware.Version)),
            segmentCount, progress, ct, verifyHash);

    public Task<string> DownloadToFileAsync(
        FirmwareRelease firmware,
        string destinationPath,
        int segmentCount,
        IProgress<FirmwareDownloadProgress>? progress,
        CancellationToken ct,
        bool verifyHash = true,
        SemaphoreSlim? assemblyGate = null) =>
        DownloadToAsync(firmware, Path.GetDirectoryName(destinationPath) ?? "", destinationPath, segmentCount, progress, ct, verifyHash, assemblyGate);

    private async Task<string> DownloadToAsync(
        FirmwareRelease firmware,
        string folder,
        string destination,
        int segmentCount,
        IProgress<FirmwareDownloadProgress>? progress,
        CancellationToken ct,
        bool verifyHash = true,
        SemaphoreSlim? assemblyGate = null)
    {
        Directory.CreateDirectory(folder);
        segmentCount = Math.Clamp(segmentCount, 1, 8);
        var manifestPath = destination + ".download.json";

        CleanupInvalidTemporaryFiles(folder);
        using var headResponse = await SendWithReconnectAsync(() => new HttpRequestMessage(HttpMethod.Head, firmware.Url), ct).ConfigureAwait(false);
        headResponse.EnsureSuccessStatusCode();
        var length = headResponse.Content.Headers.ContentLength ?? firmware.FileSize;
        if (length <= 0) throw new InvalidDataException("The server did not report firmware size.");
        var acceptsRanges = headResponse.Headers.AcceptRanges.Contains("bytes")
            || !headResponse.Headers.AcceptRanges.Any(v => string.Equals(v, "none", StringComparison.OrdinalIgnoreCase));
        if (!acceptsRanges) segmentCount = 1;

        var manifest = await LoadCompatibleManifestAsync(manifestPath, firmware.Url, destination, length, ct)
            .ConfigureAwait(false) ?? CreateManifest(firmware, destination, length, segmentCount, headResponse);
        if (!acceptsRanges)
        {
            // A server that cannot honor Range cannot safely resume an appended file.
            // Keep the final destination untouched, but restart its temporary segment.
            foreach (var stale in manifest.Segments)
                if (File.Exists(stale.PartPath)) File.Delete(stale.PartPath);
            manifest = CreateManifest(firmware, destination, length, 1, headResponse);
        }
        await SaveManifestAsync(manifestPath, manifest, ct).ConfigureAwait(false);

        var sharedPartPath = destination + ".part";
        var isUnifiedPart = manifest.Segments.All(s => string.Equals(s.PartPath, sharedPartPath, StringComparison.OrdinalIgnoreCase));

        if (isUnifiedPart)
        {
            if (!File.Exists(sharedPartPath) || new FileInfo(sharedPartPath).Length != length)
            {
                await using var initFs = new FileStream(sharedPartPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);
                try { initFs.SetLength(length); } catch { }
            }
        }

        var started = Stopwatch.StartNew();
        long initialBytes = manifest.Segments.Sum(s => Math.Min(s.Downloaded, s.End - s.Start + 1));
        long sessionBytes = 0;

        var lastReportSw = Stopwatch.StartNew();
        long lastReportedBytes = 0;
        long lastReportTimestampMs = 0;
        double smoothedSpeed = 0;
        var progressSync = new object();
        long lastSaveMs = 0;

        try
        {
            await Parallel.ForEachAsync(manifest.Segments, new ParallelOptions
            {
                MaxDegreeOfParallelism = segmentCount,
                CancellationToken = ct,
            }, async (segment, token) =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(segment.PartPath)!);
                var expected = segment.End - segment.Start + 1;
                var isSegmentUnified = string.Equals(segment.PartPath, sharedPartPath, StringComparison.OrdinalIgnoreCase);
                if (!isSegmentUnified)
                {
                    var existing = File.Exists(segment.PartPath) ? new FileInfo(segment.PartPath).Length : 0;
                    segment.Downloaded = Math.Clamp(existing, 0, expected);
                }
                if (segment.Downloaded >= expected) return;

                using var response = await SendWithReconnectAsync(() =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, firmware.Url);
                    request.Headers.Range = new RangeHeaderValue(segment.Start + segment.Downloaded, segment.End);
                    if (!string.IsNullOrWhiteSpace(manifest.ETag)) request.Headers.TryAddWithoutValidation("If-Range", manifest.ETag);
                    return request;
                }, token).ConfigureAwait(false);
                if (segmentCount > 1 && response.StatusCode != HttpStatusCode.PartialContent)
                    throw new InvalidDataException("Apple CDN did not honor the Range request; the partial file was kept.");
                response.EnsureSuccessStatusCode();

                await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                await using var output = isSegmentUnified
                    ? new FileStream(sharedPartPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 2 * 1024 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess)
                    : new FileStream(segment.PartPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);

                if (isSegmentUnified)
                {
                    output.Seek(segment.Start + segment.Downloaded, SeekOrigin.Begin);
                }

                var buffer = new byte[2 * 1024 * 1024];

                try
                {
                    while (segment.Downloaded < expected)
                    {
                        var read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, expected - segment.Downloaded)), token)
                            .ConfigureAwait(false);
                        if (read == 0) break;
                        await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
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

                                    var downloaded = initialBytes + currentTotalSession;
                                    progress?.Report(new FirmwareDownloadProgress(downloaded, length, smoothedSpeed));
                                }
                            }
                        }

                        if (nowMs - Interlocked.Read(ref lastSaveMs) >= 1200)
                        {
                            Interlocked.Exchange(ref lastSaveMs, nowMs);
                            await output.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                            await SaveManifestAsync(manifestPath, manifest, CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                }
                finally
                {
                    // Always flush buffered bytes to disk before closing/saving manifest on pause or error.
                    try { await output.FlushAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                }
                if (segment.Downloaded != expected) throw new EndOfStreamException("Firmware download ended before the segment was complete.");
            }).ConfigureAwait(false);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            try
            {
                await SaveManifestAsync(manifestPath, manifest, CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
            throw new OperationCanceledException(ct);
        }

        await SaveManifestAsync(manifestPath, manifest, ct).ConfigureAwait(false);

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

                await using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 8 * 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    try { output.SetLength(length); } catch { }
                    foreach (var segment in manifest.Segments.OrderBy(s => s.Start))
                    {
                        await using var input = new FileStream(segment.PartPath, FileMode.Open, FileAccess.Read, FileShare.Read, 8 * 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        int read;
                        while ((read = await input.ReadAsync(copyBuffer.AsMemory(0, copyBuffer.Length), ct).ConfigureAwait(false)) > 0)
                        {
                            await output.WriteAsync(copyBuffer.AsMemory(0, read), ct).ConfigureAwait(false);
                            assembledBytes += read;
                            var nowMs = assembleSw.ElapsedMilliseconds;
                            if (nowMs - lastAssembleReport >= 250)
                            {
                                lastAssembleReport = nowMs;
                                var pct = length > 0 ? (assembledBytes * 100.0 / length) : 100;
                                progress?.Report(new FirmwareDownloadProgress(length, length, 0, "assembling", pct));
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
            try
            {
                using var request = requestFactory();
                var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if ((int)response.StatusCode < 500 && response.StatusCode != HttpStatusCode.RequestTimeout) return response;
                response.Dispose();
            }
            catch (Exception ex) when ((ex is HttpRequestException or IOException or TaskCanceledException) && !ct.IsCancellationRequested)
            {
                last = ex;
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, attempt))), ct).ConfigureAwait(false);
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

    internal static async Task<FirmwareDownloadManifest?> LoadCompatibleManifestAsync(string path, string url, string destination, long length, CancellationToken ct)
    {
        if (!File.Exists(path)) return null;
        try
        {
            await using var stream = File.OpenRead(path);
            var value = await JsonSerializer.DeserializeAsync<FirmwareDownloadManifest>(stream, JsonOptions, ct).ConfigureAwait(false);
            if (value is null || value.Url != url || value.DestinationPath != destination || value.ExpectedLength != length) return null;
            if (value.Segments.Count == 0) return null;
            return value;
        }
        catch { return null; }
    }

    private async Task SaveManifestAsync(string path, FirmwareDownloadManifest manifest, CancellationToken ct)
    {
        await _manifestGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var temp = path + ".tmp";
            await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, true))
                await JsonSerializer.SerializeAsync(stream, manifest, JsonOptions, ct).ConfigureAwait(false);
            File.Move(temp, path, true);
        }
        finally
        {
            _manifestGate.Release();
        }
    }
}
