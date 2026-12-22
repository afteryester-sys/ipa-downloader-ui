using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IPAStudio.Core.Models;
using IPAStudio.Core.Services;
using IPAStudio.Core.Tools;

namespace IPAStudio.Core.Tests;

public static class FirmwareTests
{
    public static void RunAll()
    {
        TestIsFileForDeviceExactMatching();
        TestPruneObsoleteFirmwaresForDevice();
        TestPruneObsoleteFirmwaresNoSubstringCollision();
        TestScheduleEvaluation();
        TestDiskSpaceMetricsAndThresholds();
        TestDiskFullExceptionDetection();
        TestDownloadAndResumeMultiSegment().GetAwaiter().GetResult();
        TestResumeAfterDeletedUnifiedPartFile().GetAwaiter().GetResult();
        TestResumeSingleSegmentServerIgnoresRange().GetAwaiter().GetResult();
        TestResumeMultiSegmentServerIgnoresRangeThrows().GetAwaiter().GetResult();
        TestResumeDiscardsStaleETagManifest().GetAwaiter().GetResult();
        TestResumeHandles416Gracefully().GetAwaiter().GetResult();
        TestResumeDiscardsStaleLastModifiedWhenETagMissing().GetAwaiter().GetResult();
        TestSendWithReconnectRetries429().GetAwaiter().GetResult();
        TestParseComparableVersion();
        TestDownloadRejectsInsufficientDiskSpace().GetAwaiter().GetResult();
        TestCleanupRejectsNegativeDownloadedAndSkipsRecent();
        TestFindPendingDownloadsMissingPartReturnsZero();
        TestSettingsAtomicPersistenceAndBackupRecovery();
        TestSettingsConcurrentSavesStayValid();
        TestPersistedJobIsUserPausedRoundTrip();
        Console.WriteLine("All FirmwareTests passed.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception($"Assertion failed: {message}");
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "IPAStudio_FwTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CleanupDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }

    private static void TestIsFileForDeviceExactMatching()
    {
        Assert(FirmwareDownloadService.IsFileForDevice("Apple iPhone 15 iOS 18.2.ipsw", "iPhone 15"), "Exact iPhone 15 match");
        Assert(!FirmwareDownloadService.IsFileForDevice("Apple iPhone 15 Pro iOS 18.2.ipsw", "iPhone 15"), "iPhone 15 must NOT match iPhone 15 Pro");
        Assert(!FirmwareDownloadService.IsFileForDevice("Apple iPhone 15 Pro Max iOS 18.2.ipsw", "iPhone 15"), "iPhone 15 must NOT match iPhone 15 Pro Max");
        Assert(!FirmwareDownloadService.IsFileForDevice("Apple iPhone 15 Plus iOS 18.2.ipsw", "iPhone 15"), "iPhone 15 must NOT match iPhone 15 Plus");
        Assert(FirmwareDownloadService.IsFileForDevice("Apple iPhone 15 Pro iOS 18.2.ipsw", "iPhone 15 Pro"), "Exact iPhone 15 Pro match");
        Assert(!FirmwareDownloadService.IsFileForDevice("Apple iPhone 15 Pro Max iOS 18.2.ipsw", "iPhone 15 Pro"), "iPhone 15 Pro must NOT match Pro Max");
        Assert(FirmwareDownloadService.IsFileForDevice("Apple iPad Air iPadOS 18.1.ipsw", "iPad Air"), "Exact iPadOS match");
        Assert(!FirmwareDownloadService.IsFileForDevice("Apple iPhone 15 iOS 18.2.ipsw.part", "iPhone 15"), "Must ignore .part files");
        Assert(!FirmwareDownloadService.IsFileForDevice("random.ipsw", "iPhone 15"), "Must ignore unrelated ipsw");
        Console.WriteLine("  [PASS] TestIsFileForDeviceExactMatching");
    }

    private static void TestPruneObsoleteFirmwaresForDevice()
    {
        var dir = CreateTempDir();
        try
        {
            var dev17 = new FirmwareDevice { Name = "iPhone 17", Identifier = "iPhone18,1" };
            var f17Old = Path.Combine(dir, FirmwareDownloadService.BuildFileName("iPhone 17", "27.3"));
            var f17New = Path.Combine(dir, FirmwareDownloadService.BuildFileName("iPhone 17", "27.3.1"));
            var f17Pro = Path.Combine(dir, FirmwareDownloadService.BuildFileName("iPhone 17 Pro", "27.3"));
            var f16Old = Path.Combine(dir, FirmwareDownloadService.BuildFileName("iPhone 16", "27.3"));

            File.WriteAllBytes(f17Old, new byte[1024]);
            File.WriteAllBytes(f17New, new byte[2048]);
            File.WriteAllBytes(f17Pro, new byte[4096]);
            File.WriteAllBytes(f16Old, new byte[8192]);

            using var http = new HttpClient();
            var svc = new FirmwareDownloadService(http);

            var deleted = svc.PruneObsoleteFirmwaresForDevice(dir, dev17, new[] { Path.GetFileName(f17New) }, out var freed);
            Assert(deleted == 1, $"Expected 1 deleted file, got {deleted}");
            Assert(freed == 1024, $"Expected 1024 freed bytes, got {freed}");
            Assert(!File.Exists(f17Old), "Old iPhone 17 firmware should be deleted");
            Assert(File.Exists(f17New), "New iPhone 17 firmware must be kept");
            Assert(File.Exists(f17Pro), "iPhone 17 Pro firmware must NOT be touched");
            Assert(File.Exists(f16Old), "iPhone 16 firmware must NOT be touched");

            // Missing folder is a safe no-op
            var deletedMissing = svc.PruneObsoleteFirmwaresForDevice(Path.Combine(dir, "nope"), dev17, Array.Empty<string>(), out var freedMissing);
            Assert(deletedMissing == 0 && freedMissing == 0, "Missing folder should delete nothing");
            Console.WriteLine("  [PASS] TestPruneObsoleteFirmwaresForDevice");
        }
        finally { CleanupDir(dir); }
    }

    private static void TestPruneObsoleteFirmwaresNoSubstringCollision()
    {
        var dir = CreateTempDir();
        try
        {
            var f15 = Path.Combine(dir, FirmwareDownloadService.BuildFileName("iPhone 15", "18.1"));
            var f15Pro = Path.Combine(dir, FirmwareDownloadService.BuildFileName("iPhone 15 Pro", "18.1"));
            File.WriteAllBytes(f15, new byte[128]);
            File.WriteAllBytes(f15Pro, new byte[128]);

            using var http = new HttpClient();
            var svc = new FirmwareDownloadService(http);
            var deleted = svc.PruneObsoleteFirmwares(dir, new[] { new FirmwareDevice { Name = "iPhone 15" } }, Array.Empty<string>());
            Assert(deleted == 1, $"Expected 1 deleted, got {deleted}");
            Assert(!File.Exists(f15), "iPhone 15 old file should be deleted");
            Assert(File.Exists(f15Pro), "iPhone 15 Pro file must NOT be deleted by iPhone 15 rule");
            Console.WriteLine("  [PASS] TestPruneObsoleteFirmwaresNoSubstringCollision");
        }
        finally { CleanupDir(dir); }
    }

    private static void TestScheduleEvaluation()
    {
        // Disabled => always allowed
        Assert(FirmwareDownloadService.IsWithinSchedule(false, 2, 4, 15), "Disabled schedule allows all hours");

        // Daytime window 9..17
        Assert(!FirmwareDownloadService.IsWithinSchedule(true, 9, 17, 8), "8 outside 9..17");
        Assert(FirmwareDownloadService.IsWithinSchedule(true, 9, 17, 9), "9 inclusive inside 9..17");
        Assert(FirmwareDownloadService.IsWithinSchedule(true, 9, 17, 16), "16 inside 9..17");
        Assert(!FirmwareDownloadService.IsWithinSchedule(true, 9, 17, 17), "17 exclusive outside 9..17");

        // Overnight window 22..6
        Assert(!FirmwareDownloadService.IsWithinSchedule(true, 22, 6, 21), "21 outside 22..6");
        Assert(FirmwareDownloadService.IsWithinSchedule(true, 22, 6, 22), "22 inside 22..6");
        Assert(FirmwareDownloadService.IsWithinSchedule(true, 22, 6, 0), "0 inside 22..6");
        Assert(FirmwareDownloadService.IsWithinSchedule(true, 22, 6, 5), "5 inside 22..6");
        Assert(!FirmwareDownloadService.IsWithinSchedule(true, 22, 6, 6), "6 outside 22..6");
        Assert(!FirmwareDownloadService.IsWithinSchedule(true, 22, 6, 12), "12 outside 22..6");

        // Midnight window 0..6
        Assert(FirmwareDownloadService.IsWithinSchedule(true, 0, 6, 0), "0 inside 0..6");
        Assert(FirmwareDownloadService.IsWithinSchedule(true, 0, 6, 5), "5 inside 0..6");
        Assert(!FirmwareDownloadService.IsWithinSchedule(true, 0, 6, 6), "6 outside 0..6");
        Assert(!FirmwareDownloadService.IsWithinSchedule(true, 0, 6, 23), "23 outside 0..6");

        // Equal start/end => 24h open
        Assert(FirmwareDownloadService.IsWithinSchedule(true, 0, 0, 14), "0..0 is 24h open");
        Console.WriteLine("  [PASS] TestScheduleEvaluation");
    }

    private static void TestDiskSpaceMetricsAndThresholds()
    {
        var dir = CreateTempDir();
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "a.ipsw"), new byte[1000]);
            File.WriteAllBytes(Path.Combine(dir, "b.ipsw.part"), new byte[500]);
            File.WriteAllBytes(Path.Combine(dir, "c.ipsw.assembling"), new byte[250]);
            File.WriteAllBytes(Path.Combine(dir, "ignore.txt"), new byte[9999]);

            var ok = FirmwareDownloadService.GetDiskSpaceMetrics(dir, 0, warningBufferBytes: 1, criticalBufferBytes: 1);
            Assert(ok.IsAvailable, "Disk metrics should be available for temp dir");
            Assert(ok.FirmwaresFolderBytes == 1750, $"Expected 1750 firmware bytes, got {ok.FirmwaresFolderBytes}");
            Assert(ok.Level == DiskSpaceLevel.Ok, $"Expected Ok, got {ok.Level}");

            var warn = FirmwareDownloadService.GetDiskSpaceMetrics(dir, 0,
                warningBufferBytes: ok.AvailableBytes + 1024,
                criticalBufferBytes: Math.Max(1, ok.AvailableBytes / 2));
            Assert(warn.Level == DiskSpaceLevel.Warning, $"Expected Warning, got {warn.Level}");

            var crit = FirmwareDownloadService.GetDiskSpaceMetrics(dir, 0,
                warningBufferBytes: ok.AvailableBytes + 2048,
                criticalBufferBytes: ok.AvailableBytes + 1024);
            Assert(crit.Level == DiskSpaceLevel.Critical, $"Expected Critical, got {crit.Level}");

            var projectedCrit = FirmwareDownloadService.GetDiskSpaceMetrics(dir,
                remainingDownloadBytes: ok.AvailableBytes,
                warningBufferBytes: 1024,
                criticalBufferBytes: 512);
            Assert(projectedCrit.Level == DiskSpaceLevel.Critical, "Projected free below critical must trigger Critical");
            Console.WriteLine("  [PASS] TestDiskSpaceMetricsAndThresholds");
        }
        finally { CleanupDir(dir); }
    }

    private static void TestDiskFullExceptionDetection()
    {
        var diskFull = new IOException("No space") { HResult = unchecked((int)0x80070070) };
        var handleFull = new IOException("No space") { HResult = unchecked((int)0x80070027) };
        var wrapped = new Exception("Outer", diskFull);
        var unrelated = new IOException("Locked") { HResult = unchecked((int)0x80070020) };
        var custom = new InsufficientDiskSpaceException("Disk full");

        Assert(FirmwareDownloadService.IsDiskFullException(diskFull), "Should detect ERROR_DISK_FULL");
        Assert(FirmwareDownloadService.IsDiskFullException(handleFull), "Should detect ERROR_HANDLE_DISK_FULL");
        Assert(FirmwareDownloadService.IsDiskFullException(wrapped), "Should detect wrapped ERROR_DISK_FULL");
        Assert(FirmwareDownloadService.IsDiskFullException(custom), "Should detect InsufficientDiskSpaceException");
        Assert(!FirmwareDownloadService.IsDiskFullException(unrelated), "Should NOT treat sharing violation as disk full");
        Console.WriteLine("  [PASS] TestDiskFullExceptionDetection");
    }

    private sealed class MockRangeHandler : HttpMessageHandler
    {
        private readonly byte[] _data;
        public string ETag { get; set; } = "\"v1\"";
        public bool HonorRange { get; set; } = true;
        public int? FailAfterBytesPerRequest { get; set; }
        public int Return416OnceCount { get; set; }
        public int GetRequests { get; private set; }
        public int RangeRequests { get; private set; }

        public MockRangeHandler(byte[] data) => _data = data;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Head)
            {
                var head = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Array.Empty<byte>())
                };
                head.Content.Headers.ContentLength = _data.Length;
                head.Headers.ETag = new EntityTagHeaderValue(ETag);
                if (HonorRange) head.Headers.AcceptRanges.Add("bytes");
                else head.Headers.AcceptRanges.Add("none");
                return Task.FromResult(head);
            }

            GetRequests++;
            var range = request.Headers.Range?.Ranges.FirstOrDefault();

            if (Return416OnceCount > 0 && range is not null)
            {
                Return416OnceCount--;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));
            }

            if (HonorRange && range is not null)
            {
                RangeRequests++;
                var start = (int)(range.From ?? 0);
                var end = (int)(range.To ?? (_data.Length - 1));
                end = Math.Min(end, _data.Length - 1);
                if (start < 0 || start > end)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));

                var sliceLen = end - start + 1;
                var slice = _data.AsSpan(start, sliceLen).ToArray();
                var resp = new HttpResponseMessage(HttpStatusCode.PartialContent);
                if (FailAfterBytesPerRequest.HasValue && FailAfterBytesPerRequest.Value < slice.Length)
                {
                    resp.Content = new StreamContent(new TruncatingStream(slice, FailAfterBytesPerRequest.Value));
                    resp.Content.Headers.ContentLength = slice.Length;
                }
                else
                {
                    resp.Content = new ByteArrayContent(slice);
                }
                resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, _data.Length);
                resp.Headers.ETag = new EntityTagHeaderValue(ETag);
                return Task.FromResult(resp);
            }

            var full = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(_data)
            };
            full.Headers.ETag = new EntityTagHeaderValue(ETag);
            return Task.FromResult(full);
        }
    }

    private sealed class TruncatingStream : MemoryStream
    {
        private readonly int _limit;
        private int _sent;
        public TruncatingStream(byte[] data, int limit) : base(data) => _limit = limit;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_sent >= _limit)
                return ValueTask.FromException<int>(new IOException("Simulated connection drop"));
            var toRead = Math.Min(buffer.Length, _limit - _sent);
            var n = base.Read(buffer.Span[..toRead]);
            _sent += n;
            return ValueTask.FromResult(n);
        }
    }

    private static byte[] MakePayload(int size)
    {
        var data = new byte[size];
        new Random(42).NextBytes(data);
        return data;
    }

    private static string ComputeSha1(byte[] data) =>
        Convert.ToHexString(SHA1.HashData(data));

    private static async Task TestDownloadAndResumeMultiSegment()
    {
        var dir = CreateTempDir();
        try
        {
            var payload = MakePayload(512 * 1024);
            var sha1 = ComputeSha1(payload);
            var dest = Path.Combine(dir, "Apple iPhone 17 iOS 27.3.1.ipsw");
            var fw = new FirmwareRelease { Url = "https://example.test/fw.ipsw", FileSize = payload.Length, Sha1 = sha1 };

            // First attempt drops mid-stream
            var handler = new MockRangeHandler(payload) { FailAfterBytesPerRequest = 64 * 1024 };
            using var http = new HttpClient(handler);
            var svc = new FirmwareDownloadService(http);

            bool threw = false;
            try
            {
                await svc.DownloadToFileAsync(fw, dest, 4, null, CancellationToken.None, verifyHash: true, criticalDiskBufferBytes: 0);
            }
            catch (IOException)
            {
                threw = true;
            }
            Assert(threw, "First attempt should throw on simulated connection drop");
            Assert(File.Exists(dest + ".download.json"), "Manifest must be preserved after network drop");
            Assert(File.Exists(dest + ".part"), "Unified .part file must be preserved after network drop");

            var pending = svc.FindPendingDownloads(dir);
            Assert(pending.Count == 1, $"Expected 1 pending download, got {pending.Count}");
            Assert(pending[0].Downloaded > 0 && pending[0].Downloaded < payload.Length,
                $"Expected partial progress preserved, got {pending[0].Downloaded}/{payload.Length}");

            // Resume completes cleanly with Range requests and valid SHA-1
            handler.FailAfterBytesPerRequest = null;
            var saved = await svc.ResumeAsync(pending[0], 4, null, CancellationToken.None, verifyHash: true, criticalDiskBufferBytes: 0);
            Assert(saved == dest && File.Exists(dest), "Final file must exist after resume");
            Assert(File.ReadAllBytes(dest).SequenceEqual(payload), "Resumed payload must match byte-for-byte");
            Assert(!File.Exists(dest + ".download.json"), "Manifest must be deleted after completion");
            Assert(!File.Exists(dest + ".part"), ".part must be deleted/moved after completion");
            Console.WriteLine("  [PASS] TestDownloadAndResumeMultiSegment");
        }
        finally { CleanupDir(dir); }
    }

    private static async Task TestResumeAfterDeletedUnifiedPartFile()
    {
        var dir = CreateTempDir();
        try
        {
            var payload = MakePayload(256 * 1024);
            var sha1 = ComputeSha1(payload);
            var dest = Path.Combine(dir, "Apple iPhone 17 iOS 27.3.1.ipsw");
            var fw = new FirmwareRelease { Url = "https://example.test/fw.ipsw", FileSize = payload.Length, Sha1 = sha1 };

            // Create a stale manifest claiming half of every segment is already downloaded,
            // while the .part file itself is MISSING on disk!
            var partPath = dest + ".part";
            var manifest = new FirmwareDownloadManifest
            {
                Url = fw.Url,
                DestinationPath = dest,
                ExpectedLength = payload.Length,
                ETag = "\"v1\"",
                Sha1 = sha1,
                Segments = new List<FirmwareSegment>
                {
                    new() { Start = 0, End = payload.Length - 1, Downloaded = payload.Length / 2, PartPath = partPath }
                }
            };
            File.WriteAllText(dest + ".download.json", JsonSerializer.Serialize(manifest));

            var handler = new MockRangeHandler(payload);
            using var http = new HttpClient(handler);
            var svc = new FirmwareDownloadService(http);

            var saved = await svc.DownloadToFileAsync(fw, dest, 1, null, CancellationToken.None, verifyHash: true, criticalDiskBufferBytes: 0);
            Assert(File.ReadAllBytes(saved).SequenceEqual(payload), "Missing .part must reset segment progress and re-download cleanly");
            Console.WriteLine("  [PASS] TestResumeAfterDeletedUnifiedPartFile");
        }
        finally { CleanupDir(dir); }
    }

    private static async Task TestResumeSingleSegmentServerIgnoresRange()
    {
        var dir = CreateTempDir();
        try
        {
            var payload = MakePayload(128 * 1024);
            var sha1 = ComputeSha1(payload);
            var dest = Path.Combine(dir, "Apple iPhone 17 iOS 27.3.1.ipsw");
            var fw = new FirmwareRelease { Url = "https://example.test/fw.ipsw", FileSize = payload.Length, Sha1 = sha1 };

            // Pre-create partial file and manifest claiming 50% downloaded
            var partPath = dest + ".part";
            var partial = new byte[payload.Length];
            Array.Copy(payload, partial, payload.Length / 2);
            File.WriteAllBytes(partPath, partial);
            var manifest = new FirmwareDownloadManifest
            {
                Url = fw.Url,
                DestinationPath = dest,
                ExpectedLength = payload.Length,
                ETag = "\"v1\"",
                Sha1 = sha1,
                Segments = new List<FirmwareSegment>
                {
                    new() { Start = 0, End = payload.Length - 1, Downloaded = payload.Length / 2, PartPath = partPath }
                }
            };
            File.WriteAllText(dest + ".download.json", JsonSerializer.Serialize(manifest));

            // Server sends Accept-Ranges: none or returns 200 OK instead of 206
            var handler = new MockRangeHandler(payload) { HonorRange = false };
            using var http = new HttpClient(handler);
            var svc = new FirmwareDownloadService(http);

            var saved = await svc.DownloadToFileAsync(fw, dest, 1, null, CancellationToken.None, verifyHash: true, criticalDiskBufferBytes: 0);
            Assert(File.ReadAllBytes(saved).SequenceEqual(payload), "Single-segment 200 OK fallback must restart from byte 0 without corruption");
            Console.WriteLine("  [PASS] TestResumeSingleSegmentServerIgnoresRange");
        }
        finally { CleanupDir(dir); }
    }

    private static async Task TestResumeMultiSegmentServerIgnoresRangeThrows()
    {
        var dir = CreateTempDir();
        try
        {
            var payload = MakePayload(128 * 1024);
            var sha1 = ComputeSha1(payload);
            var dest = Path.Combine(dir, "Apple iPhone 17 iOS 27.3.1.ipsw");
            var fw = new FirmwareRelease { Url = "https://example.test/fw.ipsw", FileSize = payload.Length, Sha1 = sha1 };

            var partPath = dest + ".part";
            File.WriteAllBytes(partPath, new byte[payload.Length]);
            var manifest = new FirmwareDownloadManifest
            {
                Url = fw.Url,
                DestinationPath = dest,
                ExpectedLength = payload.Length,
                ETag = "\"v1\"",
                Sha1 = sha1,
                Segments = new List<FirmwareSegment>
                {
                    new() { Start = 0, End = (payload.Length / 2) - 1, Downloaded = 1024, PartPath = partPath },
                    new() { Start = payload.Length / 2, End = payload.Length - 1, Downloaded = 1024, PartPath = partPath }
                }
            };
            File.WriteAllText(dest + ".download.json", JsonSerializer.Serialize(manifest));

            // HEAD says bytes supported, but GET returns 200 OK (simulated proxy ignoring Range)
            var handler = new Force200OnGetHandler(payload);
            using var http = new HttpClient(handler);
            var svc = new FirmwareDownloadService(http);

            bool threwInvalidData = false;
            try
            {
                await svc.DownloadToFileAsync(fw, dest, 2, null, CancellationToken.None, verifyHash: true, criticalDiskBufferBytes: 0);
            }
            catch (InvalidDataException)
            {
                threwInvalidData = true;
            }
            Assert(threwInvalidData, "Multi-segment resume must throw InvalidDataException if server returns 200 OK");
            Assert(File.Exists(partPath), "Partial file must be kept on Range mismatch");
            Console.WriteLine("  [PASS] TestResumeMultiSegmentServerIgnoresRangeThrows");
        }
        finally { CleanupDir(dir); }
    }

    private sealed class Force200OnGetHandler : HttpMessageHandler
    {
        private readonly byte[] _data;
        public Force200OnGetHandler(byte[] data) => _data = data;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.Method == HttpMethod.Head ? new ByteArrayContent(Array.Empty<byte>()) : new ByteArrayContent(_data)
            };
            resp.Content.Headers.ContentLength = _data.Length;
            resp.Headers.AcceptRanges.Add("bytes");
            resp.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
            return Task.FromResult(resp);
        }
    }

    private static async Task TestResumeDiscardsStaleETagManifest()
    {
        var dir = CreateTempDir();
        try
        {
            var oldPayload = MakePayload(64 * 1024);
            var newPayload = new byte[64 * 1024];
            new Random(999).NextBytes(newPayload);

            var dest = Path.Combine(dir, "Apple iPhone 17 iOS 27.3.1.ipsw");
            var fw = new FirmwareRelease { Url = "https://example.test/fw.ipsw", FileSize = newPayload.Length, Sha1 = ComputeSha1(newPayload) };
            var partPath = dest + ".part";
            File.WriteAllBytes(partPath, oldPayload);

            var manifest = new FirmwareDownloadManifest
            {
                Url = fw.Url,
                DestinationPath = dest,
                ExpectedLength = oldPayload.Length,
                ETag = "\"old-etag\"",
                Sha1 = ComputeSha1(oldPayload),
                Segments = new List<FirmwareSegment>
                {
                    new() { Start = 0, End = oldPayload.Length - 1, Downloaded = oldPayload.Length / 2, PartPath = partPath }
                }
            };
            File.WriteAllText(dest + ".download.json", JsonSerializer.Serialize(manifest));

            var handler = new MockRangeHandler(newPayload) { ETag = "\"new-etag\"" };
            using var http = new HttpClient(handler);
            var svc = new FirmwareDownloadService(http);

            var saved = await svc.DownloadToFileAsync(fw, dest, 1, null, CancellationToken.None, verifyHash: true, criticalDiskBufferBytes: 0);
            Assert(File.ReadAllBytes(saved).SequenceEqual(newPayload), "ETag mismatch must discard old partial data and fetch fresh payload");
            Console.WriteLine("  [PASS] TestResumeDiscardsStaleETagManifest");
        }
        finally { CleanupDir(dir); }
    }

    private static async Task TestResumeHandles416Gracefully()
    {
        var dir = CreateTempDir();
        try
        {
            var payload = MakePayload(64 * 1024);
            var dest = Path.Combine(dir, "Apple iPhone 17 iOS 27.3.1.ipsw");
            var fw = new FirmwareRelease { Url = "https://example.test/fw.ipsw", FileSize = payload.Length, Sha1 = ComputeSha1(payload) };

            var handler = new MockRangeHandler(payload) { Return416OnceCount = 1 };
            using var http = new HttpClient(handler);
            var svc = new FirmwareDownloadService(http);

            var saved = await svc.DownloadToFileAsync(fw, dest, 2, null, CancellationToken.None, verifyHash: true, criticalDiskBufferBytes: 0);
            Assert(File.ReadAllBytes(saved).SequenceEqual(payload), "HTTP 416 must reset segment and finish cleanly");
            Console.WriteLine("  [PASS] TestResumeHandles416Gracefully");
        }
        finally { CleanupDir(dir); }
    }

    private static async Task TestResumeDiscardsStaleLastModifiedWhenETagMissing()
    {
        var dir = CreateTempDir();
        try
        {
            var oldPayload = MakePayload(64 * 1024);
            var newPayload = new byte[64 * 1024];
            new Random(777).NextBytes(newPayload);

            var dest = Path.Combine(dir, "Apple iPhone 17 iOS 27.3.1.ipsw");
            var fw = new FirmwareRelease { Url = "https://example.test/fw.ipsw", FileSize = newPayload.Length, Sha1 = ComputeSha1(newPayload) };
            var partPath = dest + ".part";
            File.WriteAllBytes(partPath, oldPayload);

            var manifest = new FirmwareDownloadManifest
            {
                Url = fw.Url,
                DestinationPath = dest,
                ExpectedLength = oldPayload.Length,
                ETag = null,
                LastModified = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
                Sha1 = ComputeSha1(oldPayload),
                Segments = new List<FirmwareSegment>
                {
                    new() { Start = 0, End = oldPayload.Length - 1, Downloaded = oldPayload.Length / 2, PartPath = partPath }
                }
            };
            File.WriteAllText(dest + ".download.json", JsonSerializer.Serialize(manifest));

            var handler = new LastModifiedOnlyHandler(newPayload, new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero));
            using var http = new HttpClient(handler);
            var svc = new FirmwareDownloadService(http);

            var saved = await svc.DownloadToFileAsync(fw, dest, 1, null, CancellationToken.None, verifyHash: true, criticalDiskBufferBytes: 0);
            Assert(File.ReadAllBytes(saved).SequenceEqual(newPayload), "Last-Modified mismatch without ETag must discard old partial data and fetch fresh payload");
            Console.WriteLine("  [PASS] TestResumeDiscardsStaleLastModifiedWhenETagMissing");
        }
        finally { CleanupDir(dir); }
    }

    private sealed class LastModifiedOnlyHandler : HttpMessageHandler
    {
        private readonly byte[] _data;
        private readonly DateTimeOffset _lastModified;
        public LastModifiedOnlyHandler(byte[] data, DateTimeOffset lastModified)
        {
            _data = data;
            _lastModified = lastModified;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Head)
            {
                var head = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Array.Empty<byte>())
                };
                head.Content.Headers.ContentLength = _data.Length;
                head.Content.Headers.LastModified = _lastModified;
                head.Headers.AcceptRanges.Add("bytes");
                return Task.FromResult(head);
            }

            var range = request.Headers.Range?.Ranges.FirstOrDefault();
            if (range is not null)
            {
                var start = (int)(range.From ?? 0);
                var end = Math.Min((int)(range.To ?? (_data.Length - 1)), _data.Length - 1);
                var slice = _data.AsSpan(start, end - start + 1).ToArray();
                var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(slice)
                };
                resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, _data.Length);
                resp.Content.Headers.LastModified = _lastModified;
                return Task.FromResult(resp);
            }

            var full = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_data) };
            full.Content.Headers.LastModified = _lastModified;
            return Task.FromResult(full);
        }
    }

    private static async Task TestSendWithReconnectRetries429()
    {
        var dir = CreateTempDir();
        try
        {
            var payload = MakePayload(32 * 1024);
            var dest = Path.Combine(dir, "Apple iPhone 17 iOS 27.3.1.ipsw");
            var fw = new FirmwareRelease { Url = "https://example.test/fw.ipsw", FileSize = payload.Length, Sha1 = ComputeSha1(payload) };

            var handler = new RateLimitOnceHandler(payload);
            using var http = new HttpClient(handler);
            var svc = new FirmwareDownloadService(http);

            var saved = await svc.DownloadToFileAsync(fw, dest, 1, null, CancellationToken.None, verifyHash: true, criticalDiskBufferBytes: 0);
            Assert(handler.RateLimitHits == 1, $"Expected 1 HTTP 429 retry, got {handler.RateLimitHits}");
            Assert(File.ReadAllBytes(saved).SequenceEqual(payload), "Download must succeed after retrying HTTP 429");
            Console.WriteLine("  [PASS] TestSendWithReconnectRetries429");
        }
        finally { CleanupDir(dir); }
    }

    private sealed class RateLimitOnceHandler : HttpMessageHandler
    {
        private readonly byte[] _data;
        public int RateLimitHits { get; private set; }
        public RateLimitOnceHandler(byte[] data) => _data = data;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get && RateLimitHits == 0)
            {
                RateLimitHits++;
                var tooMany = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                tooMany.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMilliseconds(50));
                return Task.FromResult(tooMany);
            }
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.Method == HttpMethod.Head ? new ByteArrayContent(Array.Empty<byte>()) : new ByteArrayContent(_data)
            };
            resp.Content.Headers.ContentLength = _data.Length;
            resp.Headers.AcceptRanges.Add("bytes");
            return Task.FromResult(resp);
        }
    }

    private static void TestParseComparableVersion()
    {
        var v27_3_1 = FirmwareDownloadService.ParseComparableVersion("27.3.1");
        var v27_3 = FirmwareDownloadService.ParseComparableVersion("27.3");
        var v18_2 = FirmwareDownloadService.ParseComparableVersion("18.2");
        var v9_3_5 = FirmwareDownloadService.ParseComparableVersion("9.3.5");
        var vEmpty = FirmwareDownloadService.ParseComparableVersion("");
        var vNull = FirmwareDownloadService.ParseComparableVersion(null);
        var vBeta = FirmwareDownloadService.ParseComparableVersion("27.4 beta 1");

        Assert(v27_3_1 > v27_3, "27.3.1 > 27.3");
        Assert(v27_3 > v18_2, "27.3 > 18.2");
        Assert(v18_2 > v9_3_5, "18.2 > 9.3.5 (numeric, not string!)");
        Assert(vBeta > v27_3_1, "27.4 beta 1 > 27.3.1");
        Assert(vEmpty == new Version(0, 0, 0, 0) && vNull == new Version(0, 0, 0, 0), "Empty/null parse to 0.0.0.0");
        Console.WriteLine("  [PASS] TestParseComparableVersion");
    }

    private static async Task TestDownloadRejectsInsufficientDiskSpace()
    {
        var dir = CreateTempDir();
        try
        {
            var payload = MakePayload(16 * 1024);
            var dest = Path.Combine(dir, "Apple iPhone 17 iOS 27.3.1.ipsw");
            var fw = new FirmwareRelease { Url = "https://example.test/fw.ipsw", FileSize = payload.Length };
            var handler = new MockRangeHandler(payload);
            using var http = new HttpClient(handler);
            var svc = new FirmwareDownloadService(http);

            var driveInfo = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir))!);
            var impossibleReserve = driveInfo.AvailableFreeSpace + 1024 * 1024;

            bool threwDiskFull = false;
            try
            {
                await svc.DownloadToFileAsync(fw, dest, 2, null, CancellationToken.None, verifyHash: false, criticalDiskBufferBytes: impossibleReserve);
            }
            catch (InsufficientDiskSpaceException)
            {
                threwDiskFull = true;
            }
            Assert(threwDiskFull, "Must throw InsufficientDiskSpaceException before allocating when disk reserve is not met");
            Console.WriteLine("  [PASS] TestDownloadRejectsInsufficientDiskSpace");
        }
        finally { CleanupDir(dir); }
    }

    private static void TestCleanupRejectsNegativeDownloadedAndSkipsRecent()
    {
        var dir = CreateTempDir();
        try
        {
            var badDest = Path.Combine(dir, "bad.ipsw");
            var badManifest = new FirmwareDownloadManifest
            {
                Url = "https://example.test/bad.ipsw",
                DestinationPath = badDest,
                ExpectedLength = 1000,
                Segments = new List<FirmwareSegment>
                {
                    new() { Start = 0, End = 999, Downloaded = -10, PartPath = badDest + ".part" }
                }
            };
            var badManifestPath = badDest + ".download.json";
            File.WriteAllText(badManifestPath, JsonSerializer.Serialize(badManifest));

            using var http = new HttpClient();
            var svc = new FirmwareDownloadService(http);

            // With skipRecentlyModified: true, recent manifest is untouched
            svc.CleanupInvalidTemporaryFiles(dir, skipRecentlyModified: true);
            Assert(File.Exists(badManifestPath), "Recent manifest should be skipped when skipRecentlyModified=true");

            // With skipRecentlyModified: false, negative Downloaded manifest is removed
            svc.CleanupInvalidTemporaryFiles(dir, skipRecentlyModified: false);
            Assert(!File.Exists(badManifestPath), "Manifest with negative Downloaded must be removed");
            Console.WriteLine("  [PASS] TestCleanupRejectsNegativeDownloadedAndSkipsRecent");
        }
        finally { CleanupDir(dir); }
    }

    private static void TestFindPendingDownloadsMissingPartReturnsZero()
    {
        var dir = CreateTempDir();
        try
        {
            var dest = Path.Combine(dir, "Apple iPhone 17 iOS 27.3.1.ipsw");
            var manifest = new FirmwareDownloadManifest
            {
                Url = "https://example.test/fw.ipsw",
                DestinationPath = dest,
                ExpectedLength = 10000,
                Segments = new List<FirmwareSegment>
                {
                    new() { Start = 0, End = 9999, Downloaded = 5000, PartPath = dest + ".part" }
                }
            };
            File.WriteAllText(dest + ".download.json", JsonSerializer.Serialize(manifest));

            using var http = new HttpClient();
            var svc = new FirmwareDownloadService(http);
            var pending = svc.FindPendingDownloads(dir);
            Assert(pending.Count == 1, "Expected 1 pending entry");
            Assert(pending[0].Downloaded == 0, $"Missing .part file must report 0 downloaded, got {pending[0].Downloaded}");
            Console.WriteLine("  [PASS] TestFindPendingDownloadsMissingPartReturnsZero");
        }
        finally { CleanupDir(dir); }
    }

    private static void TestSettingsAtomicPersistenceAndBackupRecovery()
    {
        var dir = CreateTempDir();
        try
        {
            var tools = new ToolLocator { DataFolderOverride = dir, AppsFolder = Path.Combine(dir, "Apps") };
            var settings = new SettingsService(tools);

            // First save (creates primary)
            settings.Current.FirmwareFolder = Path.Combine(dir, "Firmwares");
            settings.Current.FirmwareScheduleEnabled = true;
            settings.Current.FirmwareScheduleStartHour = 2;
            settings.Current.FirmwareScheduleEndHour = 7;
            settings.Current.FirmwareDownloadSequential = true;
            settings.Current.FirmwareAutoDeleteObsolete = true;
            settings.Current.FirmwareAutoResumePending = false;
            settings.Current.FirmwareAutoDismissHistory = true;
            settings.Current.FirmwareVerifyHash = false;
            settings.Current.FirmwareDownloadThreads = 8;
            settings.Current.FirmwareCheckIntervalIsMinutes = true;
            settings.Current.FirmwareCheckIntervalMinutes = 45;
            settings.Save();

            // Second save (creates .bak from valid primary)
            settings.Current.FirmwareScheduleEndHour = 8;
            settings.Save();
            Assert(File.Exists(tools.SettingsFile + ".bak"), "Second save must create .bak file");

            // Normal reload verifies every single firmware setting survives
            var reloaded = new SettingsService(tools);
            reloaded.Load();
            Assert(reloaded.Current.FirmwareScheduleEnabled, "ScheduleEnabled must persist");
            Assert(reloaded.Current.FirmwareScheduleStartHour == 2, "ScheduleStartHour must persist");
            Assert(reloaded.Current.FirmwareScheduleEndHour == 8, "ScheduleEndHour must persist");
            Assert(reloaded.Current.FirmwareDownloadSequential, "Sequential must persist");
            Assert(reloaded.Current.FirmwareAutoDeleteObsolete, "AutoDeleteObsolete must persist");
            Assert(!reloaded.Current.FirmwareAutoResumePending, "AutoResumePending must persist");
            Assert(reloaded.Current.FirmwareAutoDismissHistory, "AutoDismissHistory must persist");
            Assert(!reloaded.Current.FirmwareVerifyHash, "VerifyHash must persist");
            Assert(reloaded.Current.FirmwareDownloadThreads == 8, "Threads must persist");
            Assert(reloaded.Current.FirmwareCheckIntervalIsMinutes, "IntervalIsMinutes must persist");
            Assert(reloaded.Current.FirmwareCheckIntervalMinutes == 45, "IntervalMinutes must persist");

            // Corrupt primary file => must recover from .bak!
            File.WriteAllText(tools.SettingsFile, "{ truncated corrupt json");
            var recovered = new SettingsService(tools);
            recovered.Load();
            Assert(recovered.Current.FirmwareScheduleEnabled, "Must recover ScheduleEnabled from .bak");
            Assert(recovered.Current.FirmwareScheduleStartHour == 2, "Must recover ScheduleStartHour from .bak");
            Assert(recovered.Current.FirmwareDownloadSequential, "Must recover Sequential from .bak");
            Assert(recovered.Current.FirmwareDownloadThreads == 8, "Must recover Threads from .bak");

            // Missing primary => recovers from .bak
            File.Delete(tools.SettingsFile);
            var recoveredMissing = new SettingsService(tools);
            recoveredMissing.Load();
            Assert(recoveredMissing.Current.FirmwareScheduleEnabled, "Must recover from .bak when primary is missing");

            // Corrupt primary with no .bak => saves .corrupt copy
            File.Delete(tools.SettingsFile + ".bak");
            File.WriteAllText(tools.SettingsFile, "not json at all");
            var noBackup = new SettingsService(tools);
            noBackup.Load();
            Assert(File.Exists(tools.SettingsFile + ".corrupt"), "Corrupt file should be preserved as .corrupt when no backup exists");

            Console.WriteLine("  [PASS] TestSettingsAtomicPersistenceAndBackupRecovery");
        }
        finally { CleanupDir(dir); }
    }

    private static void TestSettingsConcurrentSavesStayValid()
    {
        var dir = CreateTempDir();
        try
        {
            var tools = new ToolLocator { DataFolderOverride = dir, AppsFolder = Path.Combine(dir, "Apps") };
            var settings = new SettingsService(tools);
            settings.Current.FirmwareScheduleEnabled = true;

            Parallel.For(0, 32, i =>
            {
                settings.Current.FirmwareCheckIntervalMinutes = 10 + i;
                settings.Save();
            });

            var check = new SettingsService(tools);
            check.Load();
            Assert(check.Current.FirmwareScheduleEnabled, "Concurrent saves must preserve settings");
            var raw = File.ReadAllText(tools.SettingsFile);
            var parsed = JsonSerializer.Deserialize<AppSettings>(raw);
            Assert(parsed is not null, "Final settings.json must remain valid JSON after concurrent writes");
            Console.WriteLine("  [PASS] TestSettingsConcurrentSavesStayValid");
        }
        finally { CleanupDir(dir); }
    }

    private static void TestPersistedJobIsUserPausedRoundTrip()
    {
        var job = new PersistedFirmwareJob
        {
            DeviceName = "iPhone 17",
            DeviceIdentifier = "iPhone18,1",
            FirmwareVersion = "27.3.1",
            BuildId = "24D50",
            DestinationPath = @"C:\fw\test.ipsw",
            IsUserPaused = true,
            Downloaded = 123,
            Total = 456,
        };
        var json = JsonSerializer.Serialize(job);
        var roundTrip = JsonSerializer.Deserialize<PersistedFirmwareJob>(json);
        Assert(roundTrip is not null && roundTrip.IsUserPaused, "IsUserPaused must survive JSON round-trip");
        Console.WriteLine("  [PASS] TestPersistedJobIsUserPausedRoundTrip");
    }
}
