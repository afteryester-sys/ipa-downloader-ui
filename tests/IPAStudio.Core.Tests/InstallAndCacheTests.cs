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
