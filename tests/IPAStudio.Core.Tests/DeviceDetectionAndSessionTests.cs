namespace IPAStudio.Core.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using IPAStudio.Core.Models;
using IPAStudio.Core.Services;
using IPAStudio.Core.Services.ICloud;
using IPAStudio.Core.Tools;
using Microsoft.Data.Sqlite;

public static class DeviceDetectionAndSessionTests
{
    public static void RunAll()
    {
        TestDeviceModelMappings();
        TestICloudSessionStoreClientIdAndCookies();
        TestBackupAppleIdExtraction();
    }

    private static void TestDeviceModelMappings()
    {
        AssertEqual(DeviceModels.MarketingName("iPhone17,1"), "iPhone 16 Pro", "iPhone17,1 -> iPhone 16 Pro");
        AssertEqual(DeviceModels.MarketingName("iPhone17,2"), "iPhone 16 Pro Max", "iPhone17,2 -> iPhone 16 Pro Max");
        AssertEqual(DeviceModels.MarketingName("iPhone17,5"), "iPhone 16e", "iPhone17,5 -> iPhone 16e");
        AssertEqual(DeviceModels.MarketingName("iPhone18,1"), "iPhone 17 Pro", "iPhone18,1 -> iPhone 17 Pro");
        AssertEqual(DeviceModels.MarketingName("iPhone18,2"), "iPhone 17 Pro Max", "iPhone18,2 -> iPhone 17 Pro Max");
        AssertEqual(DeviceModels.MarketingName("iPhone18,3"), "iPhone 17", "iPhone18,3 -> iPhone 17");
        AssertEqual(DeviceModels.MarketingName("iPhone18,4"), "iPhone Air", "iPhone18,4 -> iPhone Air");
        AssertEqual(DeviceModels.MarketingName("iPhone18,5"), "iPhone 17e", "iPhone18,5 -> iPhone 17e");
        AssertEqual(DeviceModels.MarketingName("iPhone19,1"), "iPhone 18 Pro", "iPhone19,1 -> iPhone 18 Pro");
        AssertEqual(DeviceModels.MarketingName("iPhone19,2"), "iPhone 18 Pro", "iPhone19,2 -> iPhone 18 Pro");
        AssertEqual(DeviceModels.MarketingName("iPhone19,3"), "iPhone 18 Pro Max", "iPhone19,3 -> iPhone 18 Pro Max");
        AssertEqual(DeviceModels.MarketingName("iPhone19,7"), "iPhone 18 Pro Max", "iPhone19,7 -> iPhone 18 Pro Max");
        AssertEqual(DeviceModels.MarketingName("iPhone19,4"), "iPhone Duo", "iPhone19,4 -> iPhone Duo");
        AssertEqual(DeviceModels.MarketingName("iPhone19,5"), "iPhone Duo", "iPhone19,5 -> iPhone Duo");
        AssertEqual(DeviceModels.MarketingName("iPhone19,6"), "iPhone Duo", "iPhone19,6 -> iPhone Duo");
        AssertEqual(DeviceModels.MarketingName("iPhone19,99"), "iPhone", "Unknown iPhone19,x falls back safely to iPhone");
        AssertEqual(DeviceModels.MarketingName("iPad16,8"), "iPad Air (11\", M4)", "iPad16,8 -> iPad Air (11\", M4)");
        AssertEqual(DeviceModels.MarketingName("iPad16,10"), "iPad Air (13\", M4)", "iPad16,10 -> iPad Air (13\", M4)");
        AssertEqual(DeviceModels.MarketingName("iPad17,1"), "iPad Pro (11\", M5)", "iPad17,1 -> iPad Pro (11\", M5)");
        AssertEqual(DeviceModels.MarketingName("iPad17,3"), "iPad Pro (13\", M5)", "iPad17,3 -> iPad Pro (13\", M5)");

        var proShape = DeviceModels.Silhouette("iPhone19,2");
        var proMaxShape = DeviceModels.Silhouette("iPhone19,3");
        var duoShape = DeviceModels.Silhouette("iPhone19,4");
        var e16Shape = DeviceModels.Silhouette("iPhone17,5");
        var e17Shape = DeviceModels.Silhouette("iPhone18,5");
        var airShape = DeviceModels.Silhouette("iPhone18,4");
        AssertEqual(proMaxShape.HeightMm > proShape.HeightMm, true, "iPhone 18 Pro Max silhouette taller than 18 Pro");
        AssertEqual(airShape.HeightMm > proShape.HeightMm && airShape.HeightMm < proMaxShape.HeightMm, true, "iPhone Air silhouette sits between Pro and Pro Max");
        AssertEqual(proShape.Front, DeviceFront.DynamicIsland, "iPhone 18 Pro uses DynamicIsland");
        AssertEqual(proMaxShape.Front, DeviceFront.DynamicIsland, "iPhone 18 Pro Max uses DynamicIsland");
        AssertEqual(duoShape.Front, DeviceFront.Foldable, "iPhone Duo uses Foldable front");
        AssertEqual(duoShape.WidthMm > duoShape.HeightMm, true, "iPhone Duo unfolded silhouette is landscape book shape");
        AssertEqual(e16Shape.Front, DeviceFront.Notch, "iPhone 16e uses Notch");
        AssertEqual(e17Shape.Front, DeviceFront.Notch, "iPhone 17e uses Notch");

        var duoOutline = DeviceOutlines.For(duoShape);
        AssertEqual(!string.IsNullOrWhiteSpace(duoOutline.Body), true, "iPhone Duo outline has body");
        AssertEqual(!string.IsNullOrWhiteSpace(duoOutline.Screen), true, "iPhone Duo outline has center hinge crease");
        AssertEqual(!string.IsNullOrWhiteSpace(duoOutline.Island), true, "iPhone Duo outline has Dynamic Island pill");
    }

    private static void TestICloudSessionStoreClientIdAndCookies()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"ipastudio-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var originalLocalAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        try
        {
            var tools = new ToolLocator(tempRoot);
            var store = new ICloudSessionStore(tools, $"test-{Guid.NewGuid():N}");

            var cookies = new CookieContainer();
            cookies.Add(new Uri("https://icloud.com"), new Cookie("X-APPLE-WEBAUTH-TOKEN", "tok123", "/", ".icloud.com"));
            cookies.Add(new Uri("https://setup.icloud.com"), new Cookie("X-APPLE-WEBAUTH-USER", "usr123", "/", ".icloud.com"));
            cookies.Add(new Uri("https://idmsa.apple.com"), new Cookie("myacinfo", "myac123", "/", ".apple.com"));

            var expectedClientId = "ABCD1234-5678-90EF-ABCD-1234567890AB";
            store.Save(new ICloudSessionStore.SessionData
            {
                AccountName = "user@icloud.com",
                SessionToken = "sess-tok",
                TrustToken = "trust-tok",
                AccountCountry = "USA",
                Dsid = "123456789",
                ClientId = expectedClientId,
            }, cookies);

            var loadedCookies = new CookieContainer();
            var loaded = store.Load(loadedCookies);
            AssertEqual(loaded is not null, true, "SessionData loaded from disk");
            AssertEqual(loaded!.ClientId, expectedClientId, "ClientId persisted and restored");
            AssertEqual(loaded.Dsid, "123456789", "Dsid persisted and restored");
            AssertEqual(loaded.TrustToken, "trust-tok", "TrustToken persisted and restored");
            AssertEqual(loadedCookies.GetCookies(new Uri("https://www.icloud.com"))["X-APPLE-WEBAUTH-TOKEN"]?.Value, "tok123", "Root .icloud.com cookie restored");
            AssertEqual(loadedCookies.GetCookies(new Uri("https://idmsa.apple.com"))["myacinfo"]?.Value, "myac123", "idmsa.apple.com cookie restored");

            store.Clear();
        }
        finally
        {
            Environment.SetEnvironmentVariable("LOCALAPPDATA", originalLocalAppData);
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void TestBackupAppleIdExtraction()
    {
        var tempBackup = Path.Combine(Path.GetTempPath(), $"ipastudio-backup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempBackup);
        try
        {
            // Missing/empty dir returns null
            AssertEqual(DeviceService.TryReadAppleIdFromBackupDirectory(Path.Combine(tempBackup, "missing")), null, "Missing backup returns null");

            const string fileId = "943624fd0123456789abcdef0123456789abcdef";
            var manifestDb = Path.Combine(tempBackup, "Manifest.db");
            using (var conn = new SqliteConnection($"Data Source={manifestDb};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE Files (fileID TEXT, domain TEXT, relativePath TEXT, flags INTEGER, file BLOB);
                    INSERT INTO Files (fileID, domain, relativePath, flags, file)
                    VALUES ($id, 'HomeDomain', 'Library/Accounts/Accounts3.sqlite', 1, NULL);
                    """;
                cmd.Parameters.AddWithValue("$id", fileId);
                cmd.ExecuteNonQuery();
            }

            var subDir = Path.Combine(tempBackup, fileId[..2]);
            Directory.CreateDirectory(subDir);
            var accountsDb = Path.Combine(subDir, fileId);
            using (var conn = new SqliteConnection($"Data Source={accountsDb};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE ZACCOUNTTYPE (Z_PK INTEGER PRIMARY KEY, ZIDENTIFIER TEXT);
                    CREATE TABLE ZACCOUNT (Z_PK INTEGER PRIMARY KEY, ZACCOUNTTYPE INTEGER, ZUSERNAME TEXT);
                    INSERT INTO ZACCOUNTTYPE (Z_PK, ZIDENTIFIER) VALUES (1, 'com.apple.account.iTunesStore');
                    INSERT INTO ZACCOUNTTYPE (Z_PK, ZIDENTIFIER) VALUES (2, 'com.apple.account.AppleAccount');
                    INSERT INTO ZACCOUNT (Z_PK, ZACCOUNTTYPE, ZUSERNAME) VALUES (1, 1, 'store@example.com');
                    INSERT INTO ZACCOUNT (Z_PK, ZACCOUNTTYPE, ZUSERNAME) VALUES (2, 2, 'icloud.owner@icloud.com');
                    """;
                cmd.ExecuteNonQuery();
            }

            File.WriteAllText(Path.Combine(tempBackup, "Manifest.plist"), "<plist><dict><key>IsEncrypted</key><false/></dict></plist>");

            var extracted = DeviceService.TryReadAppleIdFromBackupDirectory(tempBackup);
            AssertEqual(extracted, "icloud.owner@icloud.com", "Extracted primary AppleAccount email from backup Accounts3.sqlite");

            // Encrypted backup must be skipped
            File.WriteAllText(Path.Combine(tempBackup, "Manifest.plist"), "<plist><dict><key>IsEncrypted</key><true/></dict></plist>");
            var encryptedResult = DeviceService.TryReadAppleIdFromBackupDirectory(tempBackup);
            AssertEqual(encryptedResult, null, "Encrypted backup returns null");
        }
        finally
        {
            try { Directory.Delete(tempBackup, recursive: true); } catch { }
        }
    }

    private static void AssertEqual<T>(T actual, T expected, string testName)
    {
        if (!EqualityComparer<T>.Default.Equals(actual, expected))
        {
            throw new InvalidOperationException($"FAILED: {testName}. Expected '{expected}', got '{actual}'.");
        }
        Console.WriteLine($"  [PASS] {testName}");
    }
}
