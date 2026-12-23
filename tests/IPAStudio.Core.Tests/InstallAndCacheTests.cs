namespace IPAStudio.Core.Tests;

using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using IPAStudio.Core.Services;
using IPAStudio.Core.Tools;

/// <summary>
/// Unit and integration tests for:
///  - NativeAppInstaller client options XML plist generation (iTunesMetadata &amp; ApplicationSINF Base64)
///  - CleanupService selective per-category scanning, default selection flags, and partial cleanup
/// </summary>
public static class InstallAndCacheTests
{
    public static void RunAll()
    {
        TestBuildClientOptionsXmlWithMetadataAndSinf();
        TestBuildClientOptionsXmlWithoutOptionalFiles();
        TestFastInstallSettingDefaultsAndPersistence();
        TestSinglePassInspectAndBuildClientOptions();
        TestStagingByteBudgetConcurrencyAndOversizedBypass();
        TestAdaptiveInstalldConcurrencyRules();
        TestJohnsonsRuleBatchOrdering();
        TestSelectiveCacheCleanupPreservesUnselectedGroups();
        TestFirmwareUnifiedPartResumePreservesDownloadedBytes();
    }

    private static void TestBuildClientOptionsXmlWithMetadataAndSinf()
    {
        var tempIpa = Path.Combine(Path.GetTempPath(), $"ipastudio-test-{Guid.NewGuid():N}.ipa");
        try
        {
            var fakeMeta = new byte[] { 0x62, 0x70, 0x6C, 0x69, 0x73, 0x74, 0x30, 0x30, 0x00, 0xFF };
            var fakeSinf = new byte[] { 0x00, 0x01, 0x02, 0x73, 0x69, 0x6E, 0x66, 0xDE, 0xAD, 0xBE, 0xEF };

            using (var zip = ZipFile.Open(tempIpa, ZipArchiveMode.Create))
            {
                var metaEntry = zip.CreateEntry("iTunesMetadata.plist");
                using (var s = metaEntry.Open()) s.Write(fakeMeta, 0, fakeMeta.Length);

                var sinfEntry = zip.CreateEntry("Payload/Sample.app/SC_Info/Sample.sinf");
                using (var s = sinfEntry.Open()) s.Write(fakeSinf, 0, fakeSinf.Length);
            }

            var xml = NativeAppInstaller.BuildClientOptionsXml(tempIpa);
            var doc = XDocument.Parse(xml);
            var dict = doc.Root?.Element("dict") ?? throw new Exception("Missing <dict> in plist XML");
            var elements = dict.Elements().ToList();

            string? GetValue(string key)
            {
                for (int i = 0; i < elements.Count - 1; i += 2)
                {
                    if (elements[i].Name == "key" && elements[i].Value == key)
                        return elements[i + 1].Value;
                }
                return null;
            }

            AssertEqual(GetValue("iTunesMetadata"), Convert.ToBase64String(fakeMeta), "iTunesMetadata Base64 matches raw binary");
            AssertEqual(GetValue("ApplicationSINF"), Convert.ToBase64String(fakeSinf), "ApplicationSINF Base64 matches raw binary");
        }
        finally
        {
            try { File.Delete(tempIpa); } catch { }
        }
    }

    private static void TestBuildClientOptionsXmlWithoutOptionalFiles()
    {
        var tempIpa = Path.Combine(Path.GetTempPath(), $"ipastudio-test-plain-{Guid.NewGuid():N}.ipa");
        try
        {
            using (var zip = ZipFile.Open(tempIpa, ZipArchiveMode.Create))
            {
                var info = zip.CreateEntry("Payload/Plain.app/Info.plist");
                using var w = new StreamWriter(info.Open(), Encoding.UTF8);
                w.Write("<plist/>");
            }

            var xml = NativeAppInstaller.BuildClientOptionsXml(tempIpa);
            var doc = XDocument.Parse(xml);
            var keys = doc.Descendants("key").Select(k => k.Value).ToList();

            AssertEqual(doc.Root?.Element("dict") is not null, true, "Empty options XML has valid <dict>");
            AssertEqual(keys.Contains("iTunesMetadata"), false, "No iTunesMetadata when absent");
            AssertEqual(keys.Contains("ApplicationSINF"), false, "No ApplicationSINF when absent");
        }
        finally
        {
            try { File.Delete(tempIpa); } catch { }
        }
    }

    private static void TestFastInstallSettingDefaultsAndPersistence()
    {
        var fresh = new AppSettings();
        AssertEqual(fresh.FastInstallFormat, false, "FastInstallFormat defaults to false");
        AssertEqual(fresh.MaxParallelInstallsPerDevice, 1, "MaxParallelInstallsPerDevice default stays 1");

        // Legacy settings JSON without FastInstallFormat must deserialize as false
        var legacy = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("{\"Language\":\"ru\"}");
        AssertEqual(legacy is not null && !legacy.FastInstallFormat, true, "Legacy settings JSON defaults FastInstallFormat to false");

        // Round-trip true -> false
        var tempRoot = Path.Combine(Path.GetTempPath(), $"ipastudio-settings-fast-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var tools = new ToolLocator();
            var settingsPath = tools.SettingsFile;
            // Use isolated JSON round-trip to avoid mutating the user's real settings file
            var enabled = new AppSettings { FastInstallFormat = true };
            var json = System.Text.Json.JsonSerializer.Serialize(enabled);
            var file = Path.Combine(tempRoot, "settings.json");
            File.WriteAllText(file, json);
            var loaded = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(file));
            AssertEqual(loaded is not null && loaded.FastInstallFormat, true, "FastInstallFormat=true round-trips via JSON");
            _ = settingsPath;
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
        // Round-trip through SettingsService.Save() / Load() on an isolated temp directory.
        var tempDataDir = Path.Combine(Path.GetTempPath(), $"ipastudio-fast-settings-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDataDir);
        try
        {
            var tools = new ToolLocator { DataFolderOverride = tempDataDir };
            var svc1 = new SettingsService(tools);
            svc1.Load();
            AssertEqual(svc1.Current.FastInstallFormat, false, "SettingsService default FastInstallFormat is false");
            AssertEqual(svc1.FastInstallFormat, false, "SettingsService.FastInstallFormat getter is false by default");
            svc1.Current.FastInstallFormat = true;
            svc1.Save();

            var svc2 = new SettingsService(tools);
            svc2.Load();
            AssertEqual(svc2.Current.FastInstallFormat, true, "SettingsService persists FastInstallFormat=true");
            AssertEqual(svc2.FastInstallFormat, true, "SettingsService getter reflects persisted FastInstallFormat=true");
        }
        finally
        {
            try { if (Directory.Exists(tempDataDir)) Directory.Delete(tempDataDir, recursive: true); } catch { }
        }
    }

    private static void TestSinglePassInspectAndBuildClientOptions()
    {
        var tempIpa = Path.Combine(Path.GetTempPath(), $"ipastudio-singlepass-{Guid.NewGuid():N}.ipa");
        try
        {
            var metaXml = "<plist><dict><key>appleId</key><string>test@example.com</string></dict></plist>";
            var metaBytes = Encoding.UTF8.GetBytes(metaXml);
            var mainSinf = new byte[] { 0x10, 0x20, 0x30, 0x40, 0x50 };
            var pluginSinf = new byte[] { 0xAA, 0xBB };
            var payload = new byte[4096];

            using (var zip = ZipFile.Open(tempIpa, ZipArchiveMode.Create))
            {
                using (var s = zip.CreateEntry("iTunesMetadata.plist").Open()) s.Write(metaBytes);
                using (var s = zip.CreateEntry("Payload/Demo.app/PlugIns/Ext.appex/SC_Info/Ext.sinf").Open()) s.Write(pluginSinf);
                using (var s = zip.CreateEntry("Payload/Demo.app/SC_Info/Demo.sinf").Open()) s.Write(mainSinf);
                using (var s = zip.CreateEntry("Payload/Demo.app/Demo").Open()) s.Write(payload);
            }

            var legacyLicense = IpaLicense.Inspect(tempIpa);
            var legacyXml = NativeAppInstaller.BuildClientOptionsXml(tempIpa);
            var singlePass = IpaLicense.InspectAndBuildClientOptionsCached(tempIpa);

            AssertEqual(singlePass.License.HasMetadata, legacyLicense.HasMetadata, "Single-pass HasMetadata matches");
            AssertEqual(singlePass.License.SinfCount, legacyLicense.SinfCount, "Single-pass SinfCount matches");
            AssertEqual(singlePass.License.AppleId, legacyLicense.AppleId, "Single-pass AppleId matches");
            AssertEqual(singlePass.ClientOptionsXml, legacyXml, "Single-pass ClientOptionsXml matches legacy byte-for-byte");
            AssertEqual(singlePass.EntryCount, 4, "Single-pass EntryCount accurate");
            AssertEqual(singlePass.UncompressedSizeBytes >= payload.Length, true, "Single-pass UncompressedSizeBytes populated");

            // Rewrite with different size and verify cache returns new content
            File.Delete(tempIpa);
            using (var zip = ZipFile.Open(tempIpa, ZipArchiveMode.Create))
            {
                using (var s = zip.CreateEntry("Payload/Signed.app/embedded.mobileprovision").Open()) s.Write(new byte[] { 1, 2, 3 });
                using (var s = zip.CreateEntry("Payload/Signed.app/Signed").Open()) s.Write(new byte[8192]);
            }
            var updated = IpaLicense.InspectAndBuildClientOptionsCached(tempIpa);
            AssertEqual(updated.License.HasProvisioningProfile, true, "Cache updates when IPA changes");
            AssertEqual(updated.License.IsDefinitelyUnlicensed, false, "Provisioning profile keeps signed IPA allowed");
        }
        finally
        {
            try { File.Delete(tempIpa); } catch { }
        }
    }

    private static void TestStagingByteBudgetConcurrencyAndOversizedBypass()
    {
        const long mb = 1024L * 1024L;
        const long gb = 1024L * mb;
        var budget = new InstallService.StagingByteBudget();

        // Free space = 3.5 GiB -> usable staging budget = 2.0 GiB (after 1.5 GiB safety reserve)
        var freeDisk = (long)(3.5 * gb);
        var l1 = budget.AcquireAsync(1200 * mb, freeDisk, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
        var l2 = budget.AcquireAsync(700 * mb, freeDisk, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
        AssertEqual(budget.InFlightCount, 2, "Two leases fit inside 2 GiB budget");
        AssertEqual(budget.ReservedBytes, 1900 * mb, "Reserved bytes tracked accurately");

        // Third lease of 500 MB exceeds 2 GiB -> must wait
        var waiting = budget.AcquireAsync(500 * mb, freeDisk, System.Threading.CancellationToken.None);
        AssertEqual(waiting.IsCompleted, false, "Third lease waits when budget exceeded");

        // Cancelling a waiter cleans up without leaking
        using var cancelCts = new System.Threading.CancellationTokenSource();
        var cancelledWait = budget.AcquireAsync(500 * mb, freeDisk, cancelCts.Token);
        cancelCts.Cancel();
        var threwCancel = false;
        try { cancelledWait.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { threwCancel = true; }
        AssertEqual(threwCancel, true, "Cancelled waiter throws OperationCanceledException");

        // Releasing l1 unblocks waiting lease
        l1.Dispose();
        var l3 = waiting.GetAwaiter().GetResult();
        AssertEqual(budget.InFlightCount, 2, "Waiting lease acquired after space freed");
        l2.Dispose();
        l3.Dispose();
        AssertEqual(budget.InFlightCount, 0, "All leases released cleanly");
        AssertEqual(budget.ReservedBytes, 0L, "Reserved bytes returned to zero");

        // Unknown free disk (-1) caps at 2 files even if tiny
        var u1 = budget.AcquireAsync(10 * mb, -1, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
        var u2 = budget.AcquireAsync(10 * mb, -1, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
        var u3 = budget.AcquireAsync(10 * mb, -1, System.Threading.CancellationToken.None);
        AssertEqual(u3.IsCompleted, false, "Unknown free disk caps staged files at 2");
        u1.Dispose();
        var u3Lease = u3.GetAwaiter().GetResult();
        u2.Dispose();
        u3Lease.Dispose();

        // Single oversized IPA (5 GiB) proceeds without deadlock when InFlightCount == 0
        var huge = budget.AcquireAsync(5 * gb, freeDisk, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
        AssertEqual(budget.InFlightCount, 1, "Oversized single IPA bypasses budget when idle");
        huge.Dispose();
    }

    private static void TestAdaptiveInstalldConcurrencyRules()
    {
        const long gb = 1024L * 1024L * 1024L;

        AssertEqual(
            InstallService.ComputeAdaptiveInstalldConcurrency(isNetworkLink: true, "iPhone16,1", "18.1", 50 * gb, 2),
            1, "Wi-Fi forces installd=1");
        AssertEqual(
            InstallService.ComputeAdaptiveInstalldConcurrency(isNetworkLink: false, "iPhone16,1", "14.8", 50 * gb, 2),
            1, "iOS < 15 forces installd=1");
        AssertEqual(
            InstallService.ComputeAdaptiveInstalldConcurrency(isNetworkLink: false, "iPhone16,1", "", 50 * gb, 2),
            1, "Unknown iOS forces installd=1");
        AssertEqual(
            InstallService.ComputeAdaptiveInstalldConcurrency(isNetworkLink: false, "iPhone10,6", "16.7", 50 * gb, 2),
            1, "Older iPhone X (iPhone10,6) forces installd=1");
        AssertEqual(
            InstallService.ComputeAdaptiveInstalldConcurrency(isNetworkLink: false, "iPad7,5", "17.0", 50 * gb, 2),
            1, "Older iPad (iPad7,5) forces installd=1");
        AssertEqual(
            InstallService.ComputeAdaptiveInstalldConcurrency(isNetworkLink: false, "iPhone15,2", "17.4", 2 * gb, 2),
            1, "Low free disk (< 4 GiB) forces installd=1");
        AssertEqual(
            InstallService.ComputeAdaptiveInstalldConcurrency(isNetworkLink: false, "iPhone16,1", "18.1", 20 * gb, 1),
            2, "Newer USB iOS 15+ iPhone enables installd=2 even if slider was 1");
        AssertEqual(
            InstallService.ComputeAdaptiveInstalldConcurrency(isNetworkLink: false, "iPad14,5", "17.0", -1, 4),
            2, "Newer USB iPad with unknown disk allows installd=2 and caps slider at 2");
    }

    private static void TestJohnsonsRuleBatchOrdering()
    {
        var empty = InstallService.OrderBatchByJohnsonsRule(
            Array.Empty<(string Name, long U, long I)>(), x => x.U, x => x.I);
        AssertEqual(empty.Count, 0, "Johnson's rule handles empty input");

        var single = InstallService.OrderBatchByJohnsonsRule(
            new[] { ("A", 10L, 20L) }, x => x.Item2, x => x.Item3);
        AssertEqual(single.Count, 1, "Johnson's rule handles single item");

        // Classic jobs:
        //   SmallComplex: u=5,  i=30  -> Group 1 (u<=i), u=5
        //   MedBalanced:  u=15, i=15  -> Group 1 (u<=i), u=15
        //   HugeMedia:    u=80, i=10  -> Group 2 (u>i),  i=10
        //   BigApp:       u=50, i=25  -> Group 2 (u>i),  i=25
        // Expected optimal order: SmallComplex, MedBalanced, BigApp, HugeMedia
        var jobs = new[]
        {
            ("HugeMedia", 80L, 10L),
            ("MedBalanced", 15L, 15L),
            ("BigApp", 50L, 25L),
            ("SmallComplex", 5L, 30L),
        };
        var ordered = InstallService.OrderBatchByJohnsonsRule(jobs, x => x.Item2, x => x.Item3)
            .Select(x => x.Item1)
            .ToArray();

        AssertEqual(string.Join(",", ordered), "SmallComplex,MedBalanced,BigApp,HugeMedia",
            "Johnson's rule orders group1 ascending by upload then group2 descending by install");
    }

    private static void TestSelectiveCacheCleanupPreservesUnselectedGroups()
    {
        var root = Path.Combine(Path.GetTempPath(), $"ipastudio-cache-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var group1Dir = Path.Combine(root, "icons");
            var group2Dir = Path.Combine(root, "apps");
            Directory.CreateDirectory(group1Dir);
            Directory.CreateDirectory(group2Dir);

            var iconFile = Path.Combine(group1Dir, "icon1.png");
            var ipaFile = Path.Combine(group2Dir, "KeepMe.ipa");
            File.WriteAllBytes(iconFile, new byte[128]);
            File.WriteAllBytes(ipaFile, new byte[256]);

            var selectedGroup = new CleanupGroup
            {
                Key = "L.Cache.Item.Icons",
                Path = group1Dir,
                Files = new[] { iconFile },
                Bytes = 128,
                DefaultSelected = true,
            };
            var unselectedGroup = new CleanupGroup
            {
                Key = "L.Cache.Item.Apps",
                Path = group2Dir,
                Files = new[] { ipaFile },
                Bytes = 256,
                DefaultSelected = false,
            };

            AssertEqual(selectedGroup.DefaultSelected, true, "Icons group selected by default");
            AssertEqual(unselectedGroup.DefaultSelected, false, "Apps group unselected by default");

            // Clean only the selected group
            var tools = new ToolLocator();
            var cleanup = new CleanupService(tools);
            var partialReport = new CleanupReport { Groups = new[] { selectedGroup } };
            var result = cleanup.CleanAsync(partialReport).GetAwaiter().GetResult();

            AssertEqual(result.DeletedFiles, 1, "Exactly 1 file deleted");
            AssertEqual(result.FreedBytes, 128L, "128 bytes freed");
            AssertEqual(File.Exists(iconFile), false, "Selected icon file removed");
            AssertEqual(File.Exists(ipaFile), true, "Unselected IPA file preserved");

            // Verify ScanAsync marks Apps and Models as DefaultSelected = false
            var fullScan = cleanup.ScanAsync().GetAwaiter().GetResult();
            var appsGroup = fullScan.Groups.FirstOrDefault(g => g.Key == "L.Cache.Item.Apps");
            var modelsGroup = fullScan.Groups.FirstOrDefault(g => g.Key == "L.Cache.Item.Models");
            var iconsGroup = fullScan.Groups.FirstOrDefault(g => g.Key == "L.Cache.Item.Icons");

            AssertEqual(appsGroup is not null && !appsGroup.DefaultSelected, true, "ScanAsync marks Apps DefaultSelected=false");
            AssertEqual(modelsGroup is not null && !modelsGroup.DefaultSelected, true, "ScanAsync marks Models DefaultSelected=false");
            AssertEqual(iconsGroup is not null && iconsGroup.DefaultSelected, true, "ScanAsync marks Icons DefaultSelected=true");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static void TestFirmwareUnifiedPartResumePreservesDownloadedBytes()
    {
        var root = Path.Combine(Path.GetTempPath(), $"ipastudio-fw-resume-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var dest = Path.Combine(root, "Apple iPhone 18 Pro iOS 27.3.ipsw");
            var partPath = dest + ".part";
            var manifestPath = dest + ".download.json";

            // Simulate an 8 MB unified .part file split across 4 segments with 3 MB already downloaded
            const long totalBytes = 8 * 1024 * 1024;
            using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            {
                fs.SetLength(totalBytes);
            }

            var manifest = new IPAStudio.Core.Models.FirmwareDownloadManifest
            {
                Url = "https://updates.cdn-apple.com/test/sample.ipsw",
                DestinationPath = dest,
                ExpectedLength = totalBytes,
                ETag = "\"old-cdn-edge-etag\"",
                Segments = new System.Collections.Generic.List<IPAStudio.Core.Models.FirmwareSegment>
                {
                    new() { Start = 0, End = 2 * 1024 * 1024 - 1, Downloaded = 1_500_000, PartPath = partPath },
                    new() { Start = 2 * 1024 * 1024, End = 4 * 1024 * 1024 - 1, Downloaded = 1_000_000, PartPath = partPath },
                    new() { Start = 4 * 1024 * 1024, End = 6 * 1024 * 1024 - 1, Downloaded = 500_000, PartPath = partPath },
                    new() { Start = 6 * 1024 * 1024, End = totalBytes - 1, Downloaded = 0, PartPath = partPath },
                }
            };
            File.WriteAllText(manifestPath, System.Text.Json.JsonSerializer.Serialize(manifest));

            using var http = new System.Net.Http.HttpClient();
            var svc = new FirmwareDownloadService(http);

            // Must NOT delete the unified .part file or manifest even though partLen (8 MB) > segment size (2 MB)
            svc.CleanupInvalidTemporaryFiles(root);
            AssertEqual(File.Exists(partPath), true, "Unified .part file preserved by CleanupInvalidTemporaryFiles");
            AssertEqual(File.Exists(manifestPath), true, "Download manifest preserved by CleanupInvalidTemporaryFiles");

            // Must report exact 3,000,000 downloaded bytes
            var pending = svc.FindPendingDownloads(root);
            AssertEqual(pending.Count, 1, "Pending download found");
            AssertEqual(pending[0].Downloaded, 3_000_000L, "Exact downloaded byte count preserved");

            // Must still load manifest even if Apple CDN edge POP returns a different ETag on resume
            var loaded = FirmwareDownloadService.LoadCompatibleManifestAsync(
                manifestPath, manifest.Url, dest, totalBytes, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
            AssertEqual(loaded is not null, true, "Compatible manifest loaded regardless of CDN ETag drift");
            AssertEqual(loaded!.Segments.Sum(s => s.Downloaded), 3_000_000L, "All segment byte offsets preserved on resume");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static void AssertEqual<T>(T actual, T expected, string message)
    {
        if (!Equals(actual, expected))
            throw new Exception($"Assertion failed: {message}. Expected '{expected}', got '{actual}'.");
        Console.WriteLine($"  [PASS] {message}");
    }
}
