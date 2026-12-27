using IPAStudio.Core.Models;
using IPAStudio.Core.Services;

namespace IPAStudio.Core.Tests;

public static class V18160EnhancementsTests
{
    public static void RunAll()
    {
        TestDevicePhotoDownloadStateStoreRoundTripAndAtomic();
        TestDevicePhotoDownloadStateStoreRejectsInvalidOrComplete();
        TestPhotoServiceResolveTargetFileName();
        TestPhotoServiceResolveDestinationConflictPath();
        TestPhotoServiceComputeSafeResumeOffset();
        TestSettingsDefaultPromptOnDuplicatePhoto();
        TestInstalldCapFreshnessTtl();
        TestQueueVerificationIncludesDirectAndSingleApps();
        TestConvertPostExportFilesScopedOnly();
        TestFirmwareLogEntryErrorIncludesStopIcon();
        TestPhotoServiceIsTransportAfcError();
        TestPhotoExportCheckpointPreservesDestPath();
        Console.WriteLine("All V18160EnhancementsTests passed.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception($"Assertion failed: {message}");
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ipastudio_test_18160_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TestDevicePhotoDownloadStateStoreRoundTripAndAtomic()
    {
        var dir = CreateTempDir();
        try
        {
            var store = new DevicePhotoDownloadStateStore(dir);
            var state = new DevicePhotoPendingDownloadState
            {
                Udid = "00008110-0011223344556677",
                DeviceName = "iPhone 15 Pro",
                DestinationFolder = Path.Combine(dir, "export"),
                AlbumName = "Recents",
                ConversionMode = HeicExportConversionMode.PostTransfer,
                DeleteOriginalHeic = false,
                JpegQuality = 88,
                TotalCount = 3,
                DoneCount = 1,
                SkippedCount = 0,
                FailedCount = 0,
                CurrentIndex = 1,
                CurrentFileOffset = 524288,
                CurrentFileTotalBytes = 2097152,
                CurrentFileTempPath = Path.Combine(dir, "export", "IMG_0002.HEIC.part"),
                CurrentFileDestPath = Path.Combine(dir, "export", "IMG_0002 (1).jpg"),
                IsPaused = true,
                Queue =
                [
                    new PhotoItem { RemotePath = "/DCIM/100APPLE/IMG_0001.JPG", FileName = "IMG_0001.JPG", Album = "100APPLE" },
                    new PhotoItem { RemotePath = "/DCIM/100APPLE/IMG_0002.HEIC", FileName = "IMG_0002.HEIC", Album = "100APPLE", SizeBytes = 2097152 },
                    new PhotoItem { RemotePath = "/DCIM/100APPLE/IMG_0003.MOV", FileName = "IMG_0003.MOV", Album = "100APPLE", IsVideo = true },
                ],
                ExportedHeicPaths = [Path.Combine(dir, "export", "IMG_0001.HEIC")],
            };

            store.Save(state);
            var loaded = store.Load("00008110-0011223344556677");
            Assert(loaded is not null, "State should load back by UDID.");
            Assert(loaded!.DeviceName == "iPhone 15 Pro", "DeviceName mismatch.");
            Assert(loaded.CurrentIndex == 1, "CurrentIndex mismatch.");
            Assert(loaded.CurrentFileOffset == 524288, "CurrentFileOffset mismatch.");
            Assert(loaded.CurrentFileTotalBytes == 2097152, "CurrentFileTotalBytes mismatch.");
            Assert(loaded.CurrentFileDestPath == state.CurrentFileDestPath, "CurrentFileDestPath should round-trip.");
            Assert(loaded.IsPaused, "IsPaused should be preserved.");
            Assert(loaded.RemainingCount == 2, "RemainingCount should be 2.");
            Assert(loaded.Queue.Count == 3, "Queue count should be 3.");
            Assert(loaded.ExportedHeicPaths.Count == 1, "ExportedHeicPaths should round-trip.");
            Assert(loaded.ConversionMode == HeicExportConversionMode.PostTransfer, "ConversionMode mismatch.");
            Assert(loaded.JpegQuality == 88, "JpegQuality mismatch.");

            // Case-insensitive UDID lookup
            var loadedLower = store.Load("00008110-0011223344556677".ToLowerInvariant());
            Assert(loadedLower is not null, "UDID lookup should be case-insensitive.");

            // Different UDID gets its own file
            Assert(store.Load("DIFFERENT-UDID") is null, "Different UDID must not collide.");

            // No leftover .tmp files
            var tmps = Directory.GetFiles(dir, "*.tmp");
            Assert(tmps.Length == 0, "Atomic save must not leave .tmp files.");

            // Clear removes the state file
            store.Clear(state.Udid);
            Assert(store.Load(state.Udid) is null, "State should be null after Clear.");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static void TestDevicePhotoDownloadStateStoreRejectsInvalidOrComplete()
    {
        var dir = CreateTempDir();
        try
        {
            var store = new DevicePhotoDownloadStateStore(dir);
            var path = store.GetFilePath("udid-bad");
            File.WriteAllText(path, "{not valid json!!!");
            Assert(store.Load("udid-bad") is null, "Corrupt JSON must return null.");

            // Already complete state (CurrentIndex >= Queue.Count) returns null
            var complete = new DevicePhotoPendingDownloadState
            {
                Udid = "udid-done",
                DestinationFolder = dir,
                CurrentIndex = 1,
                TotalCount = 1,
                Queue = [new PhotoItem { RemotePath = "/DCIM/100APPLE/IMG_1.JPG", FileName = "IMG_1.JPG", Album = "100APPLE" }],
            };
            store.Save(complete);
            Assert(store.Load("udid-done") is null, "Completed state must return null on load.");

            // Empty queue returns null
            var empty = new DevicePhotoPendingDownloadState
            {
                Udid = "udid-empty",
                DestinationFolder = dir,
                Queue = [],
            };
            store.Save(empty);
            Assert(store.Load("udid-empty") is null, "Empty queue must return null.");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static void TestPhotoServiceResolveTargetFileName()
    {
        var heic = new PhotoItem { RemotePath = "/DCIM/100APPLE/IMG_1234.HEIC", FileName = "IMG_1234.HEIC", Album = "100APPLE" };
        var jpg = new PhotoItem { RemotePath = "/DCIM/100APPLE/IMG_5678.JPG", FileName = "IMG_5678.JPG", Album = "100APPLE" };

        Assert(PhotoService.ResolveTargetFileName(heic, HeicExportConversionMode.DuringTransfer) == "IMG_1234.jpg",
            "HEIC DuringTransfer should check .jpg target filename.");
        Assert(PhotoService.ResolveTargetFileName(heic, HeicExportConversionMode.PostTransfer) == "IMG_1234.HEIC",
            "HEIC PostTransfer should keep .HEIC target filename.");
        Assert(PhotoService.ResolveTargetFileName(heic, HeicExportConversionMode.Disabled) == "IMG_1234.HEIC",
            "HEIC Disabled should keep .HEIC target filename.");
        Assert(PhotoService.ResolveTargetFileName(jpg, HeicExportConversionMode.DuringTransfer) == "IMG_5678.JPG",
            "Non-HEIC should keep original filename.");
    }

    private static void TestPhotoServiceResolveDestinationConflictPath()
    {
        var dir = CreateTempDir();
        try
        {
            var existing = Path.Combine(dir, "IMG_0001.jpg");
            File.WriteAllText(existing, "existing");

            Assert(PhotoService.ResolveDestinationConflictPath(existing, PhotoConflictAction.Skip) is null,
                "Skip must return null.");
            Assert(PhotoService.ResolveDestinationConflictPath(existing, PhotoConflictAction.Replace) == existing,
                "Replace must return the existing path.");

            var kept = PhotoService.ResolveDestinationConflictPath(existing, PhotoConflictAction.KeepBoth);
            Assert(kept is not null && kept != existing, "KeepBoth must generate a unique path.");
            Assert(Path.GetFileName(kept) == "IMG_0001 (1).jpg", $"Unexpected KeepBoth name: {kept}");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static void TestPhotoServiceComputeSafeResumeOffset()
    {
        var dir = CreateTempDir();
        try
        {
            var part = Path.Combine(dir, "IMG_0001.HEIC.part");
            Assert(PhotoService.ComputeSafeResumeOffset(part, 1000, 500) == 0,
                "Missing .part file must restart from byte 0.");

            File.WriteAllBytes(part, Array.Empty<byte>());
            Assert(PhotoService.ComputeSafeResumeOffset(part, 1000, 500) == 0,
                "Empty .part file must restart from byte 0.");

            File.WriteAllBytes(part, new byte[600]);
            Assert(PhotoService.ComputeSafeResumeOffset(part, 1000, 500) == 500,
                "Should clamp to persisted offset when smaller than local file.");
            Assert(PhotoService.ComputeSafeResumeOffset(part, 1000, 800) == 600,
                "Should clamp to local file length when persisted offset exceeds file length.");
            Assert(PhotoService.ComputeSafeResumeOffset(part, 400, 400) == 0,
                "Remote file smaller than local .part must restart from byte 0.");
            Assert(PhotoService.ComputeSafeResumeOffset(part, 600, 600) == 600,
                "Exact match should allow finalizing already-downloaded temp file.");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static void TestSettingsDefaultPromptOnDuplicatePhoto()
    {
        var settings = new AppSettings();
        Assert(settings.PromptOnDuplicatePhoto, "PromptOnDuplicatePhoto must default to ON (true).");
    }

    private static void TestInstalldCapFreshnessTtl()
    {
        long t0 = 1_000_000;
        Assert(InstallService.IsInstalldCapFresh(t0, t0 + 10_000), "Cap within TTL should be fresh.");
        Assert(InstallService.IsInstalldCapFresh(t0, t0 + InstallService.InstalldCapCacheTtlMs - 1),
            "Cap 1ms before TTL should be fresh.");
        Assert(!InstallService.IsInstalldCapFresh(t0, t0 + InstallService.InstalldCapCacheTtlMs),
            "Cap at TTL boundary must be expired.");
        Assert(!InstallService.IsInstalldCapFresh(t0, t0 + InstallService.InstalldCapCacheTtlMs + 5_000),
            "Cap past TTL must be expired.");
    }

    private static void TestQueueVerificationIncludesDirectAndSingleApps()
    {
        var dir = CreateTempDir();
        try
        {
            var ipaPath = Path.Combine(dir, "app.ipa");
            File.WriteAllBytes(ipaPath, new byte[] { 1, 2, 3 });

            var device = new Device { Udid = "UDID-1", Name = "iPhone" };
            var directSingle = new QueueItem
            {
                App = new AppEntry { AppStoreId = 0, Name = "AppA", BundleId = "com.example.a", LocalIpaPath = ipaPath },
                TargetDevice = device,
                Stage = QueueStage.Done,
                IsDirectIpaInstall = true,
            };
            var storeSingle = new QueueItem
            {
                App = new AppEntry { AppStoreId = 1, Name = "AppB", BundleId = "com.example.b", LocalIpaPath = ipaPath },
                TargetDevice = device,
                Stage = QueueStage.Done,
                IsDirectIpaInstall = false,
            };

            // Direct single app MUST be verified even when InstallMode is DownloadOnly!
            var groupsDirectOnly = QueueService.GroupItemsForFastVerification(
                [directSingle], InstallMode.DownloadOnly);
            Assert(groupsDirectOnly.Count == 1 && groupsDirectOnly[0].Count() == 1,
                "Direct single IPA must be included in verification even in DownloadOnly mode.");

            // Non-direct app MUST be skipped in DownloadOnly mode.
            var groupsStoreDownloadOnly = QueueService.GroupItemsForFastVerification(
                [storeSingle], InstallMode.DownloadOnly);
            Assert(groupsStoreDownloadOnly.Count == 0,
                "Non-direct app must be skipped when InstallMode == DownloadOnly.");

            // Single non-direct app MUST be verified in DownloadAndInstall mode.
            var groupsStoreInstall = QueueService.GroupItemsForFastVerification(
                [storeSingle], InstallMode.DownloadAndInstall);
            Assert(groupsStoreInstall.Count == 1 && groupsStoreInstall[0].Count() == 1,
                "Single installed app must be verified (no >=2 restriction).");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static void TestConvertPostExportFilesScopedOnly()
    {
        var dir = CreateTempDir();
        try
        {
            var converter = new MediaConverterService();
            var unrelated = Path.Combine(dir, "preexisting.heic");
            File.WriteAllBytes(unrelated, new byte[] { 1, 2, 3, 4 });

            // Empty list must return 0 and leave unrelated file untouched
            var countEmpty = converter.ConvertPostExportFilesAsync([], deleteOriginals: true, quality: 90).GetAwaiter().GetResult();
            Assert(countEmpty == 0, "Empty source list must convert 0 files.");
            Assert(File.Exists(unrelated), "Unrelated HEIC must never be deleted.");

            // Non-existent path must return 0 and leave unrelated file untouched
            var countMissing = converter.ConvertPostExportFilesAsync([Path.Combine(dir, "missing.heic")], deleteOriginals: true, quality: 90).GetAwaiter().GetResult();
            Assert(countMissing == 0, "Missing source file must convert 0 files.");
            Assert(File.Exists(unrelated), "Unrelated HEIC must stay untouched.");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static void TestFirmwareLogEntryErrorIncludesStopIcon()
    {
        var stopEntry = new FirmwareLogEntry { Icon = "🛑", Message = "Disk full", Category = "All" };
        Assert(stopEntry.IsError, "🛑 entry must be classified as error.");

        var infoEntry = new FirmwareLogEntry { Icon = "🔄", Message = "Checked", Category = "All" };
        Assert(!infoEntry.IsError, "🔄 entry must not be classified as error.");
    }

    private static void TestPhotoServiceIsTransportAfcError()
    {
        // Disconnect / transport errors MUST preserve .part files & pause at current index.
        Assert(PhotoService.IsTransportAfcError(iMobileDevice.Afc.AfcError.MuxError), "MuxError must be transport error.");
        Assert(PhotoService.IsTransportAfcError(iMobileDevice.Afc.AfcError.ServiceNotConnected), "ServiceNotConnected must be transport error.");
        Assert(PhotoService.IsTransportAfcError(iMobileDevice.Afc.AfcError.ServiceClientFailed), "ServiceClientFailed must be transport error.");
        Assert(PhotoService.IsTransportAfcError(iMobileDevice.Afc.AfcError.OpTimeout), "OpTimeout must be transport error.");
        Assert(PhotoService.IsTransportAfcError(iMobileDevice.Afc.AfcError.IoError), "IoError must be transport error.");
        Assert(PhotoService.IsTransportAfcError(iMobileDevice.Afc.AfcError.OpInterrupted), "OpInterrupted must be transport error.");
        Assert(PhotoService.IsTransportAfcError(iMobileDevice.Afc.AfcError.EmptyResponse), "EmptyResponse must be transport error.");
        Assert(PhotoService.IsTransportAfcError(iMobileDevice.Afc.AfcError.IncompleteHeader), "IncompleteHeader must be transport error.");
        Assert(PhotoService.IsTransportAfcError(iMobileDevice.Afc.AfcError.OpHeaderInvalid), "OpHeaderInvalid must be transport error.");

        // Permanent per-file errors MUST NOT pause the entire queue.
        Assert(!PhotoService.IsTransportAfcError(iMobileDevice.Afc.AfcError.Success), "Success must not be transport error.");
        Assert(!PhotoService.IsTransportAfcError(iMobileDevice.Afc.AfcError.ObjectNotFound), "ObjectNotFound must not be transport error.");
        Assert(!PhotoService.IsTransportAfcError(iMobileDevice.Afc.AfcError.PermDenied), "PermDenied must not be transport error.");
        Assert(!PhotoService.IsTransportAfcError(iMobileDevice.Afc.AfcError.ObjectIsDir), "ObjectIsDir must not be transport error.");
        Assert(!PhotoService.IsTransportAfcError(iMobileDevice.Afc.AfcError.InvalidArg), "InvalidArg must not be transport error.");
        Assert(!PhotoService.IsTransportAfcError(iMobileDevice.Afc.AfcError.NoSpaceLeft), "NoSpaceLeft must not be transport error.");
    }

    private static void TestPhotoExportCheckpointPreservesDestPath()
    {
        var cp = new PhotoExportCheckpoint(
            CurrentIndex: 2,
            DoneCount: 2,
            SkippedCount: 0,
            FailedCount: 0,
            CurrentFileOffset: 4096,
            CurrentFileTotalBytes: 8192,
            CurrentFileTempPath: @"C:\tmp\IMG_0003 (1).jpg.part",
            IsPaused: true,
            ExportedHeicPaths: [],
            CurrentFileDestPath: @"C:\tmp\IMG_0003 (1).jpg");
        Assert(cp.CurrentFileDestPath == @"C:\tmp\IMG_0003 (1).jpg", "Checkpoint must preserve chosen destination path.");
        Assert(cp.IsPaused, "Checkpoint IsPaused must be true.");
    }
}
