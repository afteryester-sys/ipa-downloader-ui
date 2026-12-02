namespace IPAStudio.Core.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using IPAStudio.Core.Models;
using IPAStudio.Core.Services;
using IPAStudio.Core.Tools;

/// <summary>
/// Unit and filesystem integration tests for:
///  - Direct Download Purchases parsing &amp; filtering (Day / 90d / All / search)
///  - On-Device app uninstall error parsing
///  - Device &amp; local cache scanning and cleanup
/// </summary>
public static class PurchasesAndDeviceToolsTests
{
    public static void RunAll()
    {
        TestParsePurchasesJsonBasicAndNoisyStdout();
        TestParsePurchasesJsonTopLevelArrayAndSnakeCase();
        TestParsePurchasesJsonAppleEtcGmtDates();
        TestParsePurchasesJsonDeduplicatesAndFiltersNonApps();
        TestParsePurchasesJsonMalformedAndEmpty();
        TestPurchasedAppToAppEntry();
        TestFilterListTimeWindowsAndSearch();
        TestListPurchasesAndUninstallValidation();
        TestParseUninstallFailure();
        TestDeviceCacheScanAndCleanLocalGroups();
    }

    private static void TestParsePurchasesJsonBasicAndNoisyStdout()
    {
        var output = """
            Checking keychain...
            [info] querying store history
            {"apps":[{"id":310633997,"name":"WhatsApp Messenger","bundleId":"net.whatsapp.WhatsApp","price":0,"purchaseDate":"2026-11-30T10:15:00Z","kind":"software"},{"id":"389801252","name":"Instagram","price":"Free","purchase_date":"2026-10-01T08:00:00Z","developer":"Instagram, Inc."},{"id":"999999999","name":"Paid App","price":"4.99","purchaseDate":"2023-05-12T00:00:00Z"}],"count":3}
            done.
            """;

        var parsed = DownloadService.ParsePurchasesJson(output);
        AssertEqual(parsed.Count, 3, "Parsed 3 purchased apps despite noisy stdout lines");

        var whatsapp = parsed.First(a => a.AppStoreId == 310633997);
        AssertEqual(whatsapp.Name, "WhatsApp Messenger", "WhatsApp name parsed");
        AssertEqual(whatsapp.BundleId, "net.whatsapp.WhatsApp", "WhatsApp bundleId parsed");
        AssertEqual<string?>(whatsapp.Price, "0", "WhatsApp numeric 0 price parsed");

        var ig = parsed.First(a => a.AppStoreId == 389801252);
        AssertEqual(ig.Name, "Instagram", "String numeric AppStoreId parsed");
        AssertEqual<string?>(ig.Price, "Free", "String 'Free' parsed as 'Free'");
        AssertEqual(ig.Developer, "Instagram, Inc.", "Developer parsed");
        AssertEqual(ig.PurchaseDate is not null, true, "Snake_case purchase_date parsed");

        var paid = parsed.First(a => a.AppStoreId == 999999999);
        AssertEqual<string?>(paid.Price, "4.99", "Decimal string price parsed");
    }

    private static void TestParsePurchasesJsonTopLevelArrayAndSnakeCase()
    {
        var arrayJson = """
            [info] querying Apple Store...
            [{"id":686449807,"name":"Telegram","bundle_id":"ph.telegra.Telegraph","price":0,"purchaseDate":1733000000},{"app_id":"310633997","name":"WhatsApp","bundle_id":"net.whatsapp.WhatsApp","purchase_date":"2026-11-30T12:00:00Z"}]
            done
            """;

        var parsed = DownloadService.ParsePurchasesJson(arrayJson);
        AssertEqual(parsed.Count, 2, "Top-level JSON array with 2 objects parsed cleanly");

        var tg = parsed.First(a => a.AppStoreId == 686449807);
        AssertEqual(tg.BundleId, "ph.telegra.Telegraph", "Snake_case bundle_id parsed");
        AssertEqual(tg.PurchaseDate is not null, true, "Unix timestamp purchaseDate parsed");

        var wa = parsed.First(a => a.AppStoreId == 310633997);
        AssertEqual(wa.Name, "WhatsApp", "Snake_case app_id parsed");

        var singleArray = "[{\"id\":12345,\"name\":\"SoloApp\"}]";
        var single = DownloadService.ParsePurchasesJson(singleArray);
        AssertEqual(single.Count, 1, "Single-element top-level JSON array parsed");
        AssertEqual(single[0].AppStoreId, 12345L, "Single-element array item id preserved");
    }

    private static void TestParsePurchasesJsonAppleEtcGmtDates()
    {
        var etcGmt = DownloadService.ParsePurchaseDate("2026-11-28 14:22:10 Etc/GMT");
        AssertEqual(etcGmt is not null, true, "Apple Etc/GMT date parsed");
        AssertEqual(etcGmt!.Value.UtcDateTime, new DateTime(2026, 11, 28, 14, 22, 10, DateTimeKind.Utc), "Etc/GMT UTC time matches");
        AssertEqual(etcGmt.Value.Offset, TimeSpan.Zero, "Etc/GMT offset is zero");

        var etcGmtMillis = DownloadService.ParsePurchaseDate("2026-11-28 14:22:10.456 Etc/GMT");
        AssertEqual(etcGmtMillis is not null, true, "Apple Etc/GMT with milliseconds parsed");

        var etcUtc = DownloadService.ParsePurchaseDate("2026-11-28 14:22:10 Etc/UTC");
        AssertEqual(etcUtc, etcGmt, "Etc/UTC matches Etc/GMT");

        var gmtToken = DownloadService.ParsePurchaseDate("2026-11-28 14:22:10 GMT");
        AssertEqual(gmtToken, etcGmt, "GMT suffix matches Etc/GMT");

        var laTime = DownloadService.ParsePurchaseDate("2026-11-28 06:22:10 America/Los_Angeles");
        AssertEqual(laTime is not null, true, "IANA America/Los_Angeles date parsed");
        AssertEqual(laTime!.Value.UtcDateTime, new DateTime(2026, 11, 28, 14, 22, 10, DateTimeKind.Utc), "America/Los_Angeles converts to matching UTC instant");

        AssertEqual(DownloadService.ParsePurchaseDate("2026-11-28 14:22:10 Not/AZone"), null, "Unknown timezone suffix rejected cleanly");
        AssertEqual(DownloadService.ParsePurchaseDate(""), null, "Empty date returns null");

        var commerceJson = """
            {"apps":[
              {"id":686449807,"name":"Telegram","purchaseDate":"2026-11-28 14:22:10 Etc/GMT","kind":"software"},
              {"id":310633997,"name":"WhatsApp","purchase-date":"2026-11-28 10:00:00 Etc/GMT","kind":"software"}
            ]}
            """;

        var parsed = DownloadService.ParsePurchasesJson(commerceJson);
        AssertEqual(parsed.Count, 2, "Commerce API Etc/GMT payload parsed");
        AssertEqual(parsed[0].PurchaseDate, etcGmt, "First item keeps parsed Etc/GMT PurchaseDate");

        var now = new DateTimeOffset(2026, 11, 29, 0, 0, 0, TimeSpan.Zero);
        var dayFiltered = PurchasedApp.FilterList(parsed, PurchaseTimeFilter.Day, null, now);
        AssertEqual(dayFiltered.Count, 2, "Etc/GMT purchases survive 24h Day filter when within 24h");

        var ninetyFiltered = PurchasedApp.FilterList(parsed, PurchaseTimeFilter.NinetyDays, null, now);
        AssertEqual(ninetyFiltered.Count, 2, "Etc/GMT purchases survive 90-day filter");
    }

    private static void TestPurchasedAppToAppEntry()
    {
        var withBundle = new PurchasedApp
        {
            AppStoreId = 686449807,
            Name = "Telegram",
            BundleId = "ph.telegra.Telegraph",
            Developer = "Telegram FZ-LLC",
            Version = "11.1",
        };
        var entry = withBundle.ToAppEntry();
        AssertEqual(entry.AppStoreId, 686449807L, "ToAppEntry keeps AppStoreId");
        AssertEqual(entry.BundleId, "ph.telegra.Telegraph", "ToAppEntry keeps BundleId");
        AssertEqual(entry.License, LicenseState.Owned, "ToAppEntry marks Owned");
        AssertEqual(entry.IsProvisional, false, "ToAppEntry non-provisional when BundleId present");

        var noBundle = new PurchasedApp { AppStoreId = 999, Name = "Delisted" };
        AssertEqual(noBundle.ToAppEntry().IsProvisional, true, "ToAppEntry provisional when BundleId absent");
    }

    private static void TestListPurchasesAndUninstallValidation()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "IPAStudioSvcTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var tools = new ToolLocator(tempRoot) { UseBetaAppleAuthentication = true };
            var runner = new ProcessRunner();
            var auth = new AuthService(tools, runner, new AuthSecretStore(tools));
            using var http = new System.Net.Http.HttpClient();
            var download = new DownloadService(tools, runner, http, auth);
            var install = new InstallService(tools, runner);

            var missingIpatool = download.ListPurchasesAsync(includeAllHistory: false).GetAwaiter().GetResult();
            AssertEqual(missingIpatool.Success, false, "ListPurchasesAsync fails cleanly when ipatool missing");

            var emptyUdid = install.UninstallAsync("", "com.example.app").GetAwaiter().GetResult();
            AssertEqual(emptyUdid.Success, false, "UninstallAsync rejects empty UDID");

            var missingInstaller = install.UninstallAsync("00008110", "com.example.app").GetAwaiter().GetResult();
            AssertEqual(missingInstaller.Success, false, "UninstallAsync fails cleanly when ideviceinstaller missing");
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void TestParsePurchasesJsonDeduplicatesAndFiltersNonApps()
    {
        var output = """
            {"purchases":[
              {"id":1001,"name":"Old Copy","purchaseDate":"2024-01-01T00:00:00Z","kind":"iosApp"},
              {"id":1001,"name":"Telegram","purchaseDate":"2026-06-15T12:00:00Z","kind":"software"},
              {"id":2002,"name":"Some Ebook","purchaseDate":"2026-06-15T12:00:00Z","kind":"ebook"},
              {"id":2003,"name":"Some Song","purchaseDate":"2026-06-15T12:00:00Z","kind":"song"},
              {"id":3003,"name":"Podcast Player","purchaseDate":"2026-06-15T12:00:00Z","kind":""}
            ]}
            """;

        var parsed = DownloadService.ParsePurchasesJson(output);
        AssertEqual(parsed.Count, 2, "Non-app kinds excluded and duplicate store id collapsed");

        var tg = parsed.First(a => a.AppStoreId == 1001);
        AssertEqual(tg.Name, "Telegram", "Newest entry wins on duplicate id");
        AssertEqual(parsed.Any(a => a.AppStoreId == 3003), true, "Empty kind retained as app");
    }

    private static void TestParsePurchasesJsonMalformedAndEmpty()
    {
        AssertEqual(DownloadService.ParsePurchasesJson("").Count, 0, "Empty output returns 0");
        AssertEqual(DownloadService.ParsePurchasesJson("not json at all").Count, 0, "Non-JSON returns 0");
        AssertEqual(DownloadService.ParsePurchasesJson("{\"apps\":[{\"id\":0,\"name\":\"Bad\"}]}").Count, 0, "Zero ID skipped");
    }

    private static void TestFilterListTimeWindowsAndSearch()
    {
        var now = new DateTimeOffset(2026, 12, 01, 12, 0, 0, TimeSpan.Zero);
        var items = new List<PurchasedApp>
        {
            new() { AppStoreId = 1, Name = "Telegram", BundleId = "ph.telegra.Telegraph", Developer = "Telegram FZ-LLC", PurchaseDate = now.AddHours(-12) },
            new() { AppStoreId = 2, Name = "VK", BundleId = "com.vk.vkclient", Developer = "VK", PurchaseDate = now.AddHours(-30) },
            new() { AppStoreId = 3, Name = "Sber", BundleId = "ru.sberbank.sberbankonline", Developer = "Sberbank", PurchaseDate = now.AddDays(-89) },
            new() { AppStoreId = 4, Name = "Ancient App", BundleId = "com.old.app", Developer = "Old Dev", PurchaseDate = now.AddDays(-95) },
            new() { AppStoreId = 5, Name = "Undated App", BundleId = "com.nodate.app", Developer = "Mystery", PurchaseDate = null },
        };

        var day = PurchasedApp.FilterList(items, PurchaseTimeFilter.Day, null, now);
        AssertEqual(day.Count, 1, "Day filter keeps <= 24h only");
        AssertEqual(day[0].AppStoreId, 1L, "Day filter kept Telegram");

        var ninety = PurchasedApp.FilterList(items, PurchaseTimeFilter.NinetyDays, null, now);
        AssertEqual(ninety.Count, 3, "90-day filter keeps <= 90d and excludes >90d and null");

        var all = PurchasedApp.FilterList(items, PurchaseTimeFilter.All, null, now);
        AssertEqual(all.Count, 5, "All filter retains everything including undated");

        var byDev = PurchasedApp.FilterList(items, PurchaseTimeFilter.All, "sberbank", now);
        AssertEqual(byDev.Count, 1, "Search matches developer/bundleId");
        AssertEqual(byDev[0].AppStoreId, 3L, "Search found Sber");

        var byId = PurchasedApp.FilterList(items, PurchaseTimeFilter.All, "4", now);
        AssertEqual(byId.Any(a => a.AppStoreId == 4), true, "Search matches numeric AppStoreId");
    }

    private static void TestParseUninstallFailure()
    {
        AssertEqual(InstallService.ParseUninstallFailure("Uninstalling 'com.example.app'\nComplete"), null, "Complete succeeds");
        AssertEqual(InstallService.ParseUninstallFailure(""), null, "Empty stdout returns null");

        var err = InstallService.ParseUninstallFailure("ERROR: Could not find app com.missing.app");
        AssertEqual(!string.IsNullOrWhiteSpace(err), true, "ERROR line parsed");
        AssertEqual(err!.Contains("Could not find app", StringComparison.Ordinal), true, "ERROR detail preserved");

        var noDev = InstallService.ParseUninstallFailure("No device found with udid 00008110");
        AssertEqual(!string.IsNullOrWhiteSpace(noDev), true, "No device error detected");
    }

    private static void TestDeviceCacheScanAndCleanLocalGroups()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "IPAStudioTest_" + Guid.NewGuid().ToString("N"));
        var appsFolder = Path.Combine(tempRoot, "Apps");
        var subDir = Path.Combine(tempRoot, "CacheGroupA", "nested");
        var unselectedDir = Path.Combine(tempRoot, "CacheGroupB");
        Directory.CreateDirectory(appsFolder);
        Directory.CreateDirectory(subDir);
        Directory.CreateDirectory(unselectedDir);

        try
        {
            var ipaPath = Path.Combine(appsFolder, "sample.ipa");
            var cacheFile1 = Path.Combine(subDir, "icon1.png");
            var cacheFile2 = Path.Combine(subDir, "locked.tmp");
            var keptFile = Path.Combine(unselectedDir, "keep-me.bin");

            File.WriteAllBytes(ipaPath, new byte[4096]);
            File.WriteAllBytes(cacheFile1, new byte[1024]);
            File.WriteAllBytes(cacheFile2, new byte[512]);
            File.WriteAllBytes(keptFile, new byte[2048]);

            var tools = new ToolLocator(tempRoot) { AppsFolder = appsFolder };
            var service = new DeviceCacheService(tools);

            var localGroups = service.ScanLocalGroups("TEST-UDID");
            var ipaGroup = localGroups.First(g => g.Kind == DeviceCacheKind.LocalDownloadedIpas);
            AssertEqual(ipaGroup.DefaultSelected, false, "Downloaded IPAs group must NOT be selected by default");
            AssertEqual(ipaGroup.FileCount, 1, "Downloaded IPAs scan found 1 file");
            AssertEqual(ipaGroup.Bytes, 4096L, "Downloaded IPAs scan measured exact byte count");

            // Test CleanAsync with real files including one open/locked file on Windows.
            var groupA = new DeviceCacheGroup
            {
                Kind = DeviceCacheKind.LocalAppCaches,
                Scope = DeviceCacheScope.LocalPc,
                TitleKey = "L.OnDevice.Cache.Group.AppCaches",
                DisplayPath = Path.Combine(tempRoot, "CacheGroupA"),
                DefaultSelected = true,
                Bytes = 1536,
                Entries = new[]
                {
                    new DeviceCacheEntry(cacheFile1, 1024),
                    new DeviceCacheEntry(cacheFile2, 512),
                },
            };

            using var lockStream = new FileStream(cacheFile2, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var cleanResult = service.CleanAsync("TEST-UDID", new[] { groupA }).GetAwaiter().GetResult();
            lockStream.Dispose();

            AssertEqual(cleanResult.DeletedFiles, 1, "CleanAsync deleted unlocked file");
            AssertEqual(cleanResult.FreedBytes, 1024L, "CleanAsync recorded exact freed bytes");
            AssertEqual(cleanResult.SkippedFiles, 1, "CleanAsync tolerated locked file and counted SkippedFiles");
            AssertEqual(File.Exists(cacheFile1), false, "Unlocked cache file deleted on disk");
            AssertEqual(File.Exists(cacheFile2), true, "Locked cache file skipped safely");
            AssertEqual(File.Exists(keptFile), true, "Unselected group file remained untouched");

            // Now clean the previously-locked file and confirm empty folder pruning works cleanly.
            var groupAAgain = new DeviceCacheGroup
            {
                Kind = DeviceCacheKind.LocalAppCaches,
                Scope = DeviceCacheScope.LocalPc,
                TitleKey = "L.OnDevice.Cache.Group.AppCaches",
                DisplayPath = Path.Combine(tempRoot, "CacheGroupA"),
                DefaultSelected = true,
                Bytes = 512,
                Entries = new[] { new DeviceCacheEntry(cacheFile2, 512) },
            };

            var secondClean = service.CleanAsync("TEST-UDID", new[] { groupAAgain }).GetAwaiter().GetResult();
            AssertEqual(secondClean.DeletedFiles, 1, "Unlocked file removed on retry");
            AssertEqual(File.Exists(cacheFile2), false, "Second file deleted on disk");
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void AssertEqual<T>(T actual, T expected, string label)
    {
        if (!EqualityComparer<T>.Default.Equals(actual, expected))
            throw new Exception($"FAIL [{label}]: expected '{expected}', got '{actual}'");
        Console.WriteLine($"  PASS: {label}");
    }
}
