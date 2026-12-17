namespace IPAStudio.Core.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using IPAStudio.Core.Models;
using IPAStudio.Core.Services;
using IPAStudio.Core.Tools;

/// <summary>
/// Unit tests for Cloud / Offloaded App Recovery:
///  - Parsing IsDemotedApp, IsPlaceholder, PlaceholderFailureReason, missing Path, and IsAppClip
///  - SpringBoard icon state parsing for Home Screen placeholders
///  - Owner Apple ID detection prioritizing cloud apps
///  - App Store availability batch lookup (available vs unavailable vs offline failure)
///  - Cloud app filtering ("unavailable only" vs "show all" + search)
///  - Restore entry building (original first, manual catalog replacement override)
///  - RefreshDownloadedFlags guard against AppStoreId == 0 ("_0") false match
/// </summary>
public static class CloudAppRecoveryTests
{
    public static void RunAll()
    {
        TestParseListingDetectsCloudPlaceholdersAndIgnoresAppClipsAndSystem();
        TestParseListingDoesNotMisclassifyMinimalXmlWithoutPaths();
        TestParseSpringBoardIconState();
        TestDetectOwnerAppleIdPrioritizesCloudApps();
        TestStoreAvailabilityCheckAndBuildScanResult();
        TestStoreAvailabilityCheckHandlesOfflineNetworkGracefully();
        TestStoreAvailabilityPartialRateLimitMarksOnlyFailedAppAsCheckFailed();
        TestFilterCloudAppsDefaultAndShowAllAndSearch();
        TestBuildRestoreEntryOriginalFirstAndManualReplacement();
        TestRefreshDownloadedFlagsIgnoresZeroAppStoreId();
        TestGetCachedDeviceIconPathValidatesPng();
        TestParseListingSupportsInstproxyLookupMapAndIgnoresNestedPlugins();
        TestParseListingDetectsPathlessOffloadedWithoutStoreMetadata();
        TestParseListingHandlesIntegerPlaceholderFailureReasonAndZero();
        TestParseListingHandlesDemotedInstallTypeAndHiddenAppTags();
        TestStoreAvailabilityScopedToRegionalStorefront();
        TestCloudPurchaseMatchingAndOwnershipEnrichment();
    }

    private static void TestParseListingDetectsCloudPlaceholdersAndIgnoresAppClipsAndSystem()
    {
        var metaText = """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0"><dict>
              <key>itemId</key><integer>6769745089</integer>
              <key>AppleID</key><string>owner@icloud.com</string>
              <key>itemName</key><string>Онлайн</string>
            </dict></plist>
            """;
        var metaBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(metaText));

        var xml = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0">
            <array>
              <dict>
                <key>CFBundleIdentifier</key><string>net.whatsapp.WhatsApp</string>
                <key>CFBundleDisplayName</key><string>WhatsApp</string>
                <key>CFBundleShortVersionString</key><string>24.1.0</string>
                <key>ApplicationType</key><string>User</string>
                <key>Path</key><string>/private/var/containers/Bundle/Application/1111/WhatsApp.app</string>
                <key>ITunesMetadataItemId</key><integer>310633997</integer>
                <key>ITunesMetadataAppleID</key><string>other@icloud.com</string>
              </dict>
              <dict>
                <key>CFBundleIdentifier</key><string>com.inv.gen</string>
                <key>CFBundleShortVersionString</key><string>15.2</string>
                <key>ApplicationType</key><string>User</string>
                <key>IsDemotedApp</key><true/>
                <key>iTunesMetadata</key><data>{metaBase64}</data>
              </dict>
              <dict>
                <key>CFBundleIdentifier</key><string>ru.tbank.client</string>
                <key>CFBundleDisplayName</key><string>Т-Банк</string>
                <key>ApplicationType</key><string>User</string>
                <key>IsPlaceholder</key><true/>
                <key>PlaceholderFailureReason</key><string>ItemNotAvailable</string>
                <key>ITunesMetadataAppleID</key><string>owner@icloud.com</string>
              </dict>
              <dict>
                <key>CFBundleIdentifier</key><string>ru.alfabank.mobile</string>
                <key>CFBundleDisplayName</key><string>Альфа-Банк</string>
                <key>ApplicationType</key><string>User</string>
                <key>LSInstallType</key><string>Placeholder</string>
                <key>ITunesMetadataAppleID</key><string>owner@icloud.com</string>
              </dict>
              <dict>
                <key>CFBundleIdentifier</key><string>com.example.inferred</string>
                <key>CFBundleDisplayName</key><string>Inferred Offload</string>
                <key>ApplicationType</key><string>User</string>
                <key>ITunesMetadataItemId</key><integer>555555</integer>
              </dict>
              <dict>
                <key>CFBundleIdentifier</key><string>com.example.clip</string>
                <key>CFBundleDisplayName</key><string>Quick Clip</string>
                <key>ApplicationType</key><string>User</string>
                <key>IsAppClip</key><true/>
                <key>IsPlaceholder</key><true/>
              </dict>
              <dict>
                <key>CFBundleIdentifier</key><string>com.apple.mobilesafari</string>
                <key>CFBundleDisplayName</key><string>Safari</string>
                <key>ApplicationType</key><string>System</string>
              </dict>
            </array>
            </plist>
            """;

        var parsed = InstallService.ParseListing(xml);

        AssertEqual(parsed.Any(a => a.BundleId == "com.apple.mobilesafari"), false, "System app excluded");

        var wa = parsed.First(a => a.BundleId == "net.whatsapp.WhatsApp");
        AssertEqual(wa.IsCloudPlaceholder, false, "Normal installed app with Path is not cloud");

        var sber = parsed.First(a => a.BundleId == "com.inv.gen");
        AssertEqual(sber.IsDemoted, true, "IsDemotedApp parsed");
        AssertEqual(sber.IsCloudPlaceholder, true, "Demoted app marked IsCloudPlaceholder");
        AssertEqual(sber.StoreItemId, 6769745089L, "StoreItemId decoded from iTunesMetadata");
        AssertEqual(sber.StoreAccount, "owner@icloud.com", "StoreAccount decoded from iTunesMetadata");
        AssertEqual(sber.Name, "Онлайн", "Fallback itemName used when display name absent");

        var tbank = parsed.First(a => a.BundleId == "ru.tbank.client");
        AssertEqual(tbank.IsPlaceholder, true, "IsPlaceholder parsed");
        AssertEqual(tbank.IsCloudPlaceholder, true, "Placeholder app marked IsCloudPlaceholder");
        AssertEqual(tbank.PlaceholderFailureReason, "ItemNotAvailable", "PlaceholderFailureReason preserved");

        var alfa = parsed.First(a => a.BundleId == "ru.alfabank.mobile");
        AssertEqual(alfa.IsPlaceholder, true, "LSInstallType=Placeholder parsed");
        AssertEqual(alfa.IsCloudPlaceholder, true, "LSInstallType=Placeholder marked IsCloudPlaceholder");

        var inferred = parsed.First(a => a.BundleId == "com.example.inferred");
        AssertEqual(inferred.IsDemoted, true, "Missing Path with StoreItemId inferred as offloaded when siblings have Path");
        AssertEqual(inferred.IsCloudPlaceholder, true, "Inferred offloaded app marked IsCloudPlaceholder");

        var clip = parsed.First(a => a.BundleId == "com.example.clip");
        AssertEqual(clip.IsCloudPlaceholder, false, "App Clip never marked as cloud app");
    }

    private static void TestParseListingDoesNotMisclassifyMinimalXmlWithoutPaths()
    {
        var xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0">
            <array>
              <dict>
                <key>CFBundleIdentifier</key><string>com.example.one</string>
                <key>CFBundleDisplayName</key><string>App One</string>
                <key>ITunesMetadataItemId</key><integer>111111</integer>
              </dict>
            </array>
            </plist>
            """;

        var parsed = InstallService.ParseListing(xml);
        AssertEqual(parsed.Count, 1, "Parsed 1 app from minimal listing");
        AssertEqual(parsed[0].IsCloudPlaceholder, false, "Minimal listing without any Path keys does not infer IsCloudPlaceholder");
    }

    private static void TestParseSpringBoardIconState()
    {
        var sbXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0">
            <array>
              <array>
                <dict>
                  <key>displayIdentifier</key><string>com.apple.camera</string>
                  <key>displayName</key><string>Camera</string>
                </dict>
                <dict>
                  <key>displayIdentifier</key><string>ru.sberbank.sberbankonline</string>
                  <key>displayName</key><string>СберБанк</string>
                </dict>
                <dict>
                  <key>displayIdentifier</key><string>com.example.web</string>
                  <key>displayName</key><string>Web Clip</string>
                  <key>iconType</key><string>webClip</string>
                </dict>
                <dict>
                  <key>displayIdentifier</key><string>com.example.widgethost</string>
                  <key>displayName</key><string>Weather Widget</string>
                  <key>widgetIdentifier</key><string>com.example.widgethost.today</string>
                </dict>
                <dict>
                  <key>displayIdentifier</key><string>com.example.urlclip</string>
                  <key>displayName</key><string>URL Bookmark</string>
                  <key>webClipURL</key><string>https://example.com</string>
                </dict>
                <dict>
                  <key>displayName</key><string>Finance</string>
                  <key>iconLists</key>
                  <array>
                    <array>
                      <dict>
                        <key>displayIdentifier</key><string>com.idamob.tinkoff.android</string>
                        <key>displayName</key><string>Т-Банк</string>
                        <key>iconType</key><string>app</string>
                      </dict>
                      <dict>
                        <key>displayIdentifier</key><string>ru.sberbank.sberbankonline</string>
                        <key>displayName</key><string>СберБанк</string>
                      </dict>
                    </array>
                  </array>
                </dict>
              </array>
            </array>
            </plist>
            """;

        var apps = InstallService.ParseSpringBoardIconState(sbXml);
        AssertEqual(apps.Count, 2, "SpringBoard extracted 2 unique third-party apps (skipped Apple & webClip)");
        AssertEqual(apps.Any(a => a.BundleId == "ru.sberbank.sberbankonline" && a.Name == "СберБанк" && a.IsCloudPlaceholder), true, "Cyrillic SpringBoard app parsed");
        AssertEqual(apps.Any(a => a.BundleId == "com.idamob.tinkoff.android" && a.Name == "Т-Банк"), true, "Nested folder SpringBoard app parsed");
    }

    private static void TestDetectOwnerAppleIdPrioritizesCloudApps()
    {
        var allApps = new[]
        {
            new InstalledApp { BundleId = "a.1", Name = "A1", StoreAccount = "tech@icloud.com", IsCloudPlaceholder = false },
            new InstalledApp { BundleId = "a.2", Name = "A2", StoreAccount = "tech@icloud.com", IsCloudPlaceholder = false },
            new InstalledApp { BundleId = "a.3", Name = "A3", StoreAccount = "owner@icloud.com", IsCloudPlaceholder = true },
        };
        var cloudApps = allApps.Where(a => a.IsCloudPlaceholder).ToList();

        AssertEqual(InstallService.DetectOwnerAppleId(cloudApps, allApps), "owner@icloud.com",
            "Cloud app StoreAccount wins over more frequent non-cloud app account");

        var noAccountCloud = new[]
        {
            new InstalledApp { BundleId = "c.1", Name = "C1", StoreAccount = "not-an-email", IsCloudPlaceholder = true },
        };
        AssertEqual(InstallService.DetectOwnerAppleId(noAccountCloud, allApps), "tech@icloud.com",
            "Falls back to valid email in allApps when cloud apps lack valid email");
    }

    private static void TestStoreAvailabilityCheckAndBuildScanResult()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"IPAStudioCloudTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var handler = new FakeHttpHandler(req =>
            {
                var uri = req.RequestUri!.ToString();
                if (uri.Contains("id=", StringComparison.Ordinal))
                {
                    // Return WhatsApp (310633997) as available; omit Sber (6769745089)
                    var json = """
                        {
                          "resultCount": 1,
                          "results": [
                            { "trackId": 310633997, "trackName": "WhatsApp Messenger", "bundleId": "net.whatsapp.WhatsApp", "version": "24.1" }
                          ]
                        }
                        """;
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(json, Encoding.UTF8, "application/json")
                    };
                }

                if (uri.Contains("bundleId=org.telegram.Telegram", StringComparison.OrdinalIgnoreCase))
                {
                    var json = """
                        {
                          "resultCount": 1,
                          "results": [
                            { "trackId": 686449807, "trackName": "Telegram", "bundleId": "org.telegram.Telegram", "version": "11.0" }
                          ]
                        }
                        """;
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(json, Encoding.UTF8, "application/json")
                    };
                }

                // Empty results for delisted apps
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"resultCount":0,"results":[]}""", Encoding.UTF8, "application/json")
                };
            });

            using var http = new HttpClient(handler);
            var tools = new ToolLocator(tempRoot);
            var runner = new ProcessRunner();
            var auth = new AuthService(tools, runner, new AuthSecretStore(tools));
            var catalog = new CatalogService(tools, http, auth);

            var cloudApps = new[]
            {
                new InstalledApp { BundleId = "net.whatsapp.WhatsApp", Name = "WhatsApp", StoreItemId = 310633997, IsCloudPlaceholder = true },
                new InstalledApp { BundleId = "com.inv.gen", Name = "Онлайн", StoreItemId = 6769745089, IsCloudPlaceholder = true },
                new InstalledApp { BundleId = "org.telegram.Telegram", Name = "Telegram", IsCloudPlaceholder = true },
                new InstalledApp { BundleId = "ru.bank.delisted", Name = "Delisted Bank", IsCloudPlaceholder = true },
            };

            var availability = catalog.CheckStoreAvailabilityAsync(
                new long[] { 310633997, 6769745089 },
                new[] { "net.whatsapp.WhatsApp", "com.inv.gen", "org.telegram.Telegram", "ru.bank.delisted" })
                .GetAwaiter().GetResult();

            AssertEqual(availability.NetworkSucceeded, true, "NetworkSucceeded is true");

            var scan = CloudAppService.BuildScanResult("UDID-1", cloudApps, "owner@icloud.com", availability, catalog);
            AssertEqual(scan.TotalCloudCount, 4, "TotalCloudCount is 4");
            AssertEqual(scan.UnavailableCount, 2, "UnavailableCount is 2 (Онлайн + Delisted Bank)");
            AssertEqual(scan.DetectedOwnerAppleId, "owner@icloud.com", "Owner Apple ID preserved");

            var sberItem = scan.CloudApps.First(c => c.DeviceApp.BundleId == "com.inv.gen");
            AssertEqual(sberItem.Availability, CloudAppAvailability.UnavailableInAppStore, "Sber marked UnavailableInAppStore");
            AssertEqual(sberItem.KnownCatalogStoreId, 6769745089L, "KnownCatalogStoreId resolved for com.inv.gen");

            var tgItem = scan.CloudApps.First(c => c.DeviceApp.BundleId == "org.telegram.Telegram");
            AssertEqual(tgItem.Availability, CloudAppAvailability.AvailableInAppStore, "Telegram resolved by BundleId marked AvailableInAppStore");
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void TestStoreAvailabilityCheckHandlesOfflineNetworkGracefully()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"IPAStudioCloudOffline_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var handler = new FakeHttpHandler(_ => throw new HttpRequestException("No internet"));
            using var http = new HttpClient(handler);
            var tools = new ToolLocator(tempRoot);
            var runner = new ProcessRunner();
            var auth = new AuthService(tools, runner, new AuthSecretStore(tools));
            var catalog = new CatalogService(tools, http, auth);

            var cloudApps = new[]
            {
                new InstalledApp { BundleId = "net.whatsapp.WhatsApp", Name = "WhatsApp", StoreItemId = 310633997, IsCloudPlaceholder = true },
            };

            var availability = catalog.CheckStoreAvailabilityAsync(
                new long[] { 310633997 }, new[] { "net.whatsapp.WhatsApp" }).GetAwaiter().GetResult();

            AssertEqual(availability.NetworkSucceeded, false, "NetworkSucceeded is false when offline");

            var scan = CloudAppService.BuildScanResult("UDID-OFFLINE", cloudApps, null, availability, catalog);
            AssertEqual(scan.StoreCheckSucceeded, false, "StoreCheckSucceeded is false");
            AssertEqual(scan.CloudApps[0].Availability, CloudAppAvailability.CheckFailed, "Offline check yields CheckFailed instead of false Unavailable");
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void TestStoreAvailabilityPartialRateLimitMarksOnlyFailedAppAsCheckFailed()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"IPAStudioCloudPartial_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var handler = new FakeHttpHandler(req =>
            {
                var uri = req.RequestUri!.ToString();
                if (uri.Contains("bundleId=ru.bank.delisted", StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"resultCount":0,"results":[]}""", Encoding.UTF8, "application/json")
                    };
                }

                // Simulate Apple 503 / rate-limit for the second app
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            });

            using var http = new HttpClient(handler);
            var tools = new ToolLocator(tempRoot);
            var runner = new ProcessRunner();
            var auth = new AuthService(tools, runner, new AuthSecretStore(tools));
            var catalog = new CatalogService(tools, http, auth);

            var cloudApps = new[]
            {
                new InstalledApp { BundleId = "ru.bank.delisted", Name = "Delisted Bank", IsCloudPlaceholder = true },
                new InstalledApp { BundleId = "com.example.ratelimited", Name = "Rate Limited App", IsCloudPlaceholder = true },
            };

            var availability = catalog.CheckStoreAvailabilityAsync(
                Array.Empty<long>(),
                new[] { "ru.bank.delisted", "com.example.ratelimited" }).GetAwaiter().GetResult();

            AssertEqual(availability.NetworkSucceeded, true, "Overall NetworkSucceeded is true when 1 lookup responded");
            AssertEqual(availability.FailedBundleIds?.Contains("com.example.ratelimited") ?? false, true, "FailedBundleIds tracks 503 app");

            var scan = CloudAppService.BuildScanResult("UDID-PARTIAL", cloudApps, null, availability, catalog);
            AssertEqual(scan.StoreCheckSucceeded, false, "Partial failure sets StoreCheckSucceeded=false");
            AssertEqual(scan.CloudApps.First(c => c.DeviceApp.BundleId == "ru.bank.delisted").Availability,
                CloudAppAvailability.UnavailableInAppStore, "Confirmed absent app marked UnavailableInAppStore");
            AssertEqual(scan.CloudApps.First(c => c.DeviceApp.BundleId == "com.example.ratelimited").Availability,
                CloudAppAvailability.CheckFailed, "503 rate-limited app marked CheckFailed instead of false Unavailable");
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void TestFilterCloudAppsDefaultAndShowAllAndSearch()
    {
        var items = new[]
        {
            new CloudAppItem
            {
                DeviceApp = new InstalledApp { BundleId = "com.bank.sber", Name = "СберБанк", IsCloudPlaceholder = true },
                Availability = CloudAppAvailability.UnavailableInAppStore,
            },
            new CloudAppItem
            {
                DeviceApp = new InstalledApp { BundleId = "net.whatsapp.WhatsApp", Name = "WhatsApp", IsCloudPlaceholder = true },
                Availability = CloudAppAvailability.AvailableInAppStore,
            },
            new CloudAppItem
            {
                DeviceApp = new InstalledApp { BundleId = "com.offline.app", Name = "Offline App", IsCloudPlaceholder = true },
                Availability = CloudAppAvailability.CheckFailed,
            },
        };

        var defaultFiltered = CloudAppService.FilterCloudApps(items, showAllCloudApps: false, searchText: "");
        AssertEqual(defaultFiltered.Count, 2, "Default filter hides AvailableInAppStore and keeps Unavailable & CheckFailed");
        AssertEqual(defaultFiltered.Any(i => i.DeviceApp.BundleId == "net.whatsapp.WhatsApp"), false, "Available app hidden by default");

        var showAllFiltered = CloudAppService.FilterCloudApps(items, showAllCloudApps: true, searchText: "");
        AssertEqual(showAllFiltered.Count, 3, "ShowAll toggle reveals all 3 cloud apps");

        var searched = CloudAppService.FilterCloudApps(items, showAllCloudApps: true, searchText: "сбер");
        AssertEqual(searched.Count, 1, "Search matches Cyrillic name");
        AssertEqual(searched[0].DeviceApp.BundleId, "com.bank.sber", "Matched Sber");

        var searchedByBundle = CloudAppService.FilterCloudApps(items, showAllCloudApps: true, searchText: "whatsapp");
        AssertEqual(searchedByBundle.Count, 1, "Search matches BundleId");
    }

    private static void TestBuildRestoreEntryOriginalFirstAndManualReplacement()
    {
        var withStoreId = new CloudAppItem
        {
            DeviceApp = new InstalledApp { BundleId = "com.orig.app", Name = "Orig App", Version = "1.0", StoreItemId = 123456, IsCloudPlaceholder = true },
            Availability = CloudAppAvailability.UnavailableInAppStore,
        };
        var origEntry = CloudAppService.BuildRestoreEntry(withStoreId);
        AssertEqual(origEntry.AppStoreId, 123456L, "Original StoreItemId preserved first");
        AssertEqual(origEntry.BundleId, "com.orig.app", "Original BundleId preserved");

        var bundleOnly = new CloudAppItem
        {
            DeviceApp = new InstalledApp { BundleId = "com.delisted.app", Name = "Delisted", Version = "2.0", IsCloudPlaceholder = true },
            Availability = CloudAppAvailability.UnavailableInAppStore,
            KnownCatalogStoreId = null,
        };
        var bundleEntry = CloudAppService.BuildRestoreEntry(bundleOnly);
        AssertEqual(bundleEntry.AppStoreId, 0L, "No StoreItemId uses 0 so DownloadService tries -b BundleId against Apple first");
        AssertEqual(bundleEntry.BundleId, "com.delisted.app", "BundleId passed for direct Apple attempt");

        var knownIdItem = new CloudAppItem
        {
            DeviceApp = new InstalledApp { BundleId = "com.inv.gen", Name = "Онлайн", IsCloudPlaceholder = true },
            Availability = CloudAppAvailability.UnavailableInAppStore,
            KnownCatalogStoreId = 6769745089,
        };
        var knownEntry = CloudAppService.BuildRestoreEntry(knownIdItem);
        AssertEqual(knownEntry.AppStoreId, 6769745089L, "KnownCatalogStoreId used when device omitted StoreItemId");

        var manualReplacement = new AppEntry
        {
            Name = "Сбербанк Онлайн (Оригинал)",
            AppStoreId = 987654321,
            BundleId = "com.replacement.sber",
            LatestVersion = "16.0",
        };
        var replaced = CloudAppService.BuildRestoreEntry(bundleOnly, manualReplacement);
        AssertEqual(replaced.AppStoreId, 987654321L, "Manual catalog replacement overrides AppStoreId");
        AssertEqual(replaced.Name, "Сбербанк Онлайн (Оригинал)", "Manual catalog replacement overrides Name");
        AssertEqual(replaced.BundleId, "com.replacement.sber", "Manual catalog replacement overrides BundleId");
    }

    private static void TestRefreshDownloadedFlagsIgnoresZeroAppStoreId()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"IPAStudioZeroId_{Guid.NewGuid():N}");
        var appsFolder = Path.Combine(tempRoot, "Apps");
        Directory.CreateDirectory(appsFolder);
        try
        {
            File.WriteAllBytes(Path.Combine(appsFolder, "Unrelated_12345_0.1.ipa"), new byte[] { 1, 2, 3 });

            var tools = new ToolLocator(tempRoot) { AppsFolder = appsFolder };
            var runner = new ProcessRunner();
            var auth = new AuthService(tools, runner, new AuthSecretStore(tools));
            using var http = new HttpClient();
            var catalog = new CatalogService(tools, http, auth);

            var zeroEntry = new AppEntry { Name = "CloudBank", AppStoreId = 0, BundleId = "ru.bank.app" };
            catalog.RefreshDownloadedFlags(new[] { zeroEntry });

            AssertEqual(zeroEntry.IsDownloaded, false, "AppStoreId == 0 must not falsely match '_0' in filenames");
            AssertEqual(zeroEntry.LocalIpaPath, (string?)null, "LocalIpaPath remains null for AppStoreId == 0");
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void TestGetCachedDeviceIconPathValidatesPng()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"IPAStudioDevIcon_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var udid = $"UDID-ICON-{Guid.NewGuid():N}";
        string? devFolder = null;
        try
        {
            var tools = new ToolLocator(tempRoot);
            var runner = new ProcessRunner();
            var install = new InstallService(tools, runner);

            devFolder = Path.Combine(tools.DeviceIconCacheFolder, udid);
            Directory.CreateDirectory(devFolder);

            var validPng = Path.Combine(devFolder, "com.example.valid.png");
            File.WriteAllBytes(validPng, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 });

            var corruptPng = Path.Combine(devFolder, "com.example.corrupt.png");
            File.WriteAllBytes(corruptPng, new byte[] { 0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08 });

            AssertEqual(install.GetCachedDeviceIconPath(udid, "com.example.valid"), validPng, "Valid cached PNG path returned");
            AssertEqual(install.GetCachedDeviceIconPath(udid, "com.example.corrupt"), (string?)null, "Corrupt PNG ignored");
            AssertEqual(install.GetCachedDeviceIconPath(udid, "com.example.missing"), (string?)null, "Missing PNG returns null");
        }
        finally
        {
            try { if (devFolder is not null && Directory.Exists(devFolder)) Directory.Delete(devFolder, recursive: true); } catch { }
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void TestParseListingSupportsInstproxyLookupMapAndIgnoresNestedPlugins()
    {
        var xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0">
            <dict>
              <key>com.example.installed</key>
              <dict>
                <key>CFBundleIdentifier</key><string>com.example.installed</string>
                <key>CFBundleDisplayName</key><string>Main App</string>
                <key>ApplicationType</key><string>User</string>
                <key>Path</key><string>/private/var/containers/Bundle/Application/1/Main.app</string>
                <key>PlugIns</key>
                <dict>
                  <key>com.example.installed.widget</key>
                  <dict>
                    <key>CFBundleIdentifier</key><string>com.example.installed.widget</string>
                    <key>CFBundleDisplayName</key><string>Nested Widget</string>
                  </dict>
                </dict>
              </dict>
              <key>ru.offloaded.fromkey</key>
              <dict>
                <key>CFBundleDisplayName</key><string>Offloaded By Key</string>
                <key>ApplicationType</key><string>User</string>
                <key>IsDemotedApp</key><true/>
              </dict>
            </dict>
            </plist>
            """;

        var apps = InstallService.ParseListing(xml);
        AssertEqual(apps.Count, 2, "instproxy_lookup dict parsed 2 top-level apps and ignored nested PlugIns");
        AssertEqual(apps.Any(a => a.BundleId == "com.example.installed.widget"), false, "Nested widget dict not emitted as app");

        var byKey = apps.Single(a => a.BundleId == "ru.offloaded.fromkey");
        AssertEqual(byKey.Name, "Offloaded By Key", "Lookup entry resolved BundleId from outer dictionary key");
        AssertEqual(byKey.IsCloudPlaceholder, true, "Lookup offloaded entry marked IsCloudPlaceholder");
    }

    private static void TestParseListingDetectsPathlessOffloadedWithoutStoreMetadata()
    {
        var xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0">
            <array>
              <dict>
                <key>CFBundleIdentifier</key><string>com.example.normal</string>
                <key>CFBundleDisplayName</key><string>Normal App</string>
                <key>ApplicationType</key><string>User</string>
                <key>Path</key><string>/private/var/containers/Bundle/Application/1/Normal.app</string>
              </dict>
              <dict>
                <key>CFBundleIdentifier</key><string>ru.stripped.offloaded</string>
                <key>CFBundleDisplayName</key><string>Stripped Offloaded</string>
                <key>ApplicationType</key><string>User</string>
              </dict>
            </array>
            </plist>
            """;

        var apps = InstallService.ParseListing(xml);
        var normal = apps.Single(a => a.BundleId == "com.example.normal");
        var stripped = apps.Single(a => a.BundleId == "ru.stripped.offloaded");

        AssertEqual(normal.IsCloudPlaceholder, false, "Normal app with Path is not cloud");
        AssertEqual(stripped.IsDemoted, true, "Path-less app without store metadata inferred as demoted when siblings have Path");
        AssertEqual(stripped.IsCloudPlaceholder, true, "Path-less app without store metadata marked IsCloudPlaceholder");
    }

    private static void TestParseListingHandlesIntegerPlaceholderFailureReasonAndZero()
    {
        var xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0">
            <array>
              <dict>
                <key>CFBundleIdentifier</key><string>ru.failed.intcode</string>
                <key>CFBundleDisplayName</key><string>Failed Int Code</string>
                <key>ApplicationType</key><string>User</string>
                <key>Path</key><string>/var/app/1</string>
                <key>PlaceholderFailureReason</key><integer>12</integer>
              </dict>
              <dict>
                <key>CFBundleIdentifier</key><string>ru.ok.zerocode</string>
                <key>CFBundleDisplayName</key><string>Zero Code Normal</string>
                <key>ApplicationType</key><string>User</string>
                <key>Path</key><string>/var/app/2</string>
                <key>PlaceholderFailureReason</key><integer>0</integer>
              </dict>
            </array>
            </plist>
            """;

        var apps = InstallService.ParseListing(xml);
        var failed = apps.Single(a => a.BundleId == "ru.failed.intcode");
        var zero = apps.Single(a => a.BundleId == "ru.ok.zerocode");

        AssertEqual(failed.PlaceholderFailureReason, "12", "Positive integer PlaceholderFailureReason parsed");
        AssertEqual(failed.IsCloudPlaceholder, true, "Positive integer failure reason marks IsCloudPlaceholder");
        AssertEqual(zero.PlaceholderFailureReason, (string?)null, "Zero integer PlaceholderFailureReason ignored");
        AssertEqual(zero.IsCloudPlaceholder, false, "Zero integer failure reason does not mark IsCloudPlaceholder");
    }

    private static void TestParseListingHandlesDemotedInstallTypeAndHiddenAppTags()
    {
        var xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0">
            <array>
              <dict>
                <key>CFBundleIdentifier</key><string>ru.demoted.installtype</string>
                <key>CFBundleDisplayName</key><string>Demoted Type</string>
                <key>ApplicationType</key><string>User</string>
                <key>LSInstallType</key><string>Demoted</string>
              </dict>
              <dict>
                <key>CFBundleIdentifier</key><string>com.example.hiddenhelper</string>
                <key>CFBundleDisplayName</key><string>Hidden Helper</string>
                <key>ApplicationType</key><string>User</string>
                <key>SBAppTags</key>
                <array>
                  <string>hidden</string>
                </array>
              </dict>
            </array>
            </plist>
            """;

        var apps = InstallService.ParseListing(xml);
        AssertEqual(apps.Count, 1, "Hidden SBAppTags app excluded");
        AssertEqual(apps[0].BundleId, "ru.demoted.installtype", "Demoted LSInstallType app kept");
        AssertEqual(apps[0].IsCloudPlaceholder, true, "LSInstallType=Demoted marked IsCloudPlaceholder");
    }

    private static void TestStoreAvailabilityScopedToRegionalStorefront()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"IPAStudioRegion_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var handler = new FakeHttpHandler(req =>
            {
                var uri = req.RequestUri?.ToString() ?? "";
                // Simulate app 999001 deleted from RU App Store but still available in US App Store
                if (uri.Contains("country=ru", StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"resultCount":0,"results":[]}""", Encoding.UTF8, "application/json")
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"resultCount":1,"results":[{"trackId":999001,"bundleId":"com.us.only","trackName":"US Only App"}]}""",
                        Encoding.UTF8, "application/json")
                };
            });

            var tools = new ToolLocator(tempRoot);
            var runner = new ProcessRunner();
            var auth = new AuthService(tools, runner, new AuthSecretStore(tools));
            using var http = new HttpClient(handler);
            var catalog = new CatalogService(tools, http, auth);

            var ruOnly = catalog.CheckStoreAvailabilityAsync(
                new[] { 999001L },
                new[] { "com.us.only" },
                CancellationToken.None,
                storefronts: new[] { "ru" }).GetAwaiter().GetResult();

            AssertEqual(ruOnly.NetworkSucceeded, true, "RU storefront availability check succeeded");
            AssertEqual(ruOnly.FoundById.ContainsKey(999001L), false, "US-only app is unavailable in RU storefront");
            AssertEqual(ruOnly.FoundByBundleId.ContainsKey("com.us.only"), false, "US-only bundle is unavailable in RU storefront");
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void TestCloudPurchaseMatchingAndOwnershipEnrichment()
    {
        var purchases = new List<PurchasedApp>
        {
            new() { AppStoreId = 1431720653, Name = "DJI Mimo", BundleId = "com.dji.mimo" },
            new() { AppStoreId = 1467701468, Name = "Авито (Аукцион Au.ru)", BundleId = null },
            new() { AppStoreId = 6741827600, Name = "MAX: мессенджер", BundleId = null },
            new() { AppStoreId = 474500851, Name = "Яндекс Навигатор", BundleId = "ru.yandex.mobile.navigator" },
            new() { AppStoreId = 555000111, Name = "Other MAX App", BundleId = "com.other.max" },
        };

        var dji = new CloudAppItem
        {
            DeviceApp = new InstalledApp { BundleId = "com.dji.mimo", Name = "DJI Mimo", IsDemoted = true, IsCloudPlaceholder = true },
            Availability = CloudAppAvailability.UnavailableInAppStore,
        };
        var au = new CloudAppItem
        {
            DeviceApp = new InstalledApp { BundleId = "org.reactjs.native.prod.AuReactNativeApp", Name = "Au", IsDemoted = true, IsCloudPlaceholder = true },
            Availability = CloudAppAvailability.UnavailableInAppStore,
        };
        var max = new CloudAppItem
        {
            DeviceApp = new InstalledApp { BundleId = "ru.oneme.app", Name = "MAX", IsDemoted = true, IsCloudPlaceholder = true },
            Availability = CloudAppAvailability.UnavailableInAppStore,
        };
        var foreignApp = new CloudAppItem
        {
            DeviceApp = new InstalledApp { BundleId = "com.foreign.other", Name = "Other MAX App", IsDemoted = true, IsCloudPlaceholder = true },
            Availability = CloudAppAvailability.UnavailableInAppStore,
            GlobalLookupStoreId = 777888999,
        };

        var items = new[] { dji, au, max, foreignApp };
        CloudAppService.ApplyPurchaseMatches(items, purchases, "sergei_axe@mail.ru");

        AssertEqual(dji.IsOwnedBySignedInAccount, true, "DJI Mimo matched in purchases by BundleId");
        AssertEqual(dji.PurchasedAppStoreId, 1431720653L, "DJI Mimo resolved numeric AppStoreId 1431720653");
        AssertEqual(dji.PurchasedByAccount, "sergei_axe@mail.ru", "DJI Mimo records signed-in Apple ID");

        AssertEqual(au.IsOwnedBySignedInAccount, true, "Au matched in purchases by token + BundleId corroboration");
        AssertEqual(au.PurchasedAppStoreId, 1467701468L, "Au resolved numeric AppStoreId 1467701468");

        AssertEqual(max.IsOwnedBySignedInAccount, true, "MAX matched in purchases by delimited prefix");
        AssertEqual(max.PurchasedAppStoreId, 6741827600L, "MAX resolved numeric AppStoreId 6741827600");

        // Conflicting BundleId ("com.other.max" vs "com.foreign.other") MUST NOT match by name
        AssertEqual(foreignApp.IsOwnedBySignedInAccount, false, "Conflicting BundleId prevented false name match");
        AssertEqual(foreignApp.WasCheckedAgainstPurchases, true, "Checked account recorded even when not purchased");
        AssertEqual(foreignApp.EffectiveStoreItemId, 777888999L, "GlobalLookupStoreId used as EffectiveStoreItemId fallback");

        // BuildRestoreEntry uses PurchasedAppStoreId + LicenseState.Owned (identical to Purchases tab)
        var auEntry = CloudAppService.BuildRestoreEntry(au);
        AssertEqual(auEntry.AppStoreId, 1467701468L, "BuildRestoreEntry uses PurchasedAppStoreId for -i download");
        AssertEqual(auEntry.License, LicenseState.Owned, "BuildRestoreEntry marks purchased app as Owned");

        var foreignEntry = CloudAppService.BuildRestoreEntry(foreignApp);
        AssertEqual(foreignEntry.AppStoreId, 777888999L, "BuildRestoreEntry falls back to GlobalLookupStoreId");

        // Compact alphanumeric match handles hyphen/punctuation variants like "T-Birds" <-> "TBirds"
        var hyphenPurchases = new List<PurchasedApp>
        {
            new() { AppStoreId = 6475807912, Name = "T-Birds", BundleId = null },
        };
        var tbirdsMatch = CloudAppService.MatchPurchase("com.birds.voices.app", "TBirds", null, hyphenPurchases);
        AssertEqual(tbirdsMatch?.AppStoreId, 6475807912L, "Compact alphanumeric match resolves TBirds <-> T-Birds");
    }

    private sealed class FakeHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_responder(request));
    }

    private static void AssertEqual<T>(T actual, T expected, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(actual, expected))
            throw new Exception($"Assertion failed: {message}. Expected '{expected}', got '{actual}'.");
        Console.WriteLine($"  [PASS] {message}");
    }
}
