using System.Net;
using System.Net.Http;
using System.Text;
using IPAStudio.Core.Services;
using IPAStudio.Core.Tools;

namespace IPAStudio.Core.Tests;

internal static class DependencyServiceTests
{
    public static void RunAll()
    {
        TestCleanPc();
        TestClassicITunesRunning();
        TestClassicITunesStopped();
        TestStandaloneAmdsRunning();
        TestOrphanedRegistryKeyDoesNotFalsePositive();
        TestOrphanedAmdsFilesDoNotFalsePositive();
        TestStoreITunesRunning();
        TestStoreITunesInactive();
        TestStoreAppleDevicesRunning();
        TestStoreAppleDevicesInactive();
        TestLegacyITunesConflictRules();
        TestICloudDetection();
        TestParseScQueryState();
        TestParseAppxPackages();
        TestDisplayNameMatching();
        TestLegacyVersionCheck();
        TestIsValidExecutableFile();
        TestDependencyStatusCanAutoContinue();
        TestCheckAllReportsMissingToolsWithoutCrash();
        TestInstallCliToolsSkipsUnusedV2AndV3WhenBetaActive();
        TestInstallCliToolsPropagatesFailureWhenDownloadFails();
        TestToolLocatorFallbackRootAndZeroByteCheck();
        TestParseUninstallCommand();
        TestInstallCliToolsCleansUpCorruptedArchive();
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception($"Assertion failed: {message}");
    }

    private static void TestCleanPc()
    {
        var eval = DependencyService.EvaluateEnvironment(new AppleEnvironmentSnapshot());
        Assert(eval.AppleDrivers == DependencyState.Missing, "Clean PC drivers should be Missing");
        Assert(eval.ITunes == DependencyState.Missing, "Clean PC iTunes should be Missing");
        Assert(eval.ICloud == DependencyState.Missing, "Clean PC iCloud should be Missing");
        Assert(eval.AppleDriversDetail == "missing", "Clean PC drivers detail mismatch");
        Assert(eval.ITunesDetail == "missing", "Clean PC iTunes detail mismatch");
        Assert(!eval.IsAppleServiceRunning, "Clean PC service should not be running");
        Assert(!eval.IsAppleServiceStopped, "Clean PC service should not be stopped");
        Assert(!eval.HasLegacyConflict, "Clean PC should have no legacy conflict");
        Console.WriteLine("  [PASS] Clean PC evaluation");
    }

    private static void TestClassicITunesRunning()
    {
        var eval = DependencyService.EvaluateEnvironment(new AppleEnvironmentSnapshot
        {
            ClassicServiceName = "Apple Mobile Device Service",
            ClassicServiceKeyExists = true,
            ClassicServiceRunning = true,
            ClassicAmdsRegistryExists = true,
            ClassicAmdsExeExists = true,
            ClassicITunesExeExists = true,
            ClassicITunesUninstallExists = true,
            ClassicITunesVersion = "12.13.4.4",
            UsbmuxPortListening = true,
        });
        Assert(eval.AppleDrivers == DependencyState.Ok, "Classic running drivers should be Ok");
        Assert(eval.ITunes == DependencyState.Ok, "Classic running iTunes should be Ok");
        Assert(eval.AppleDriversDetail == "service_running", "Detail should be service_running");
        Assert(eval.ITunesDetail == "desktop", "iTunes detail should be desktop");
        Assert(eval.InstalledITunesVersion == "12.13.4.4", "Version mismatch");
        Assert(eval.IsAppleServiceRunning, "Should be running");
        Assert(!eval.IsAppleServiceStopped, "Should not be stopped");
        Assert(!eval.IsStoreITunes, "Should not be marked Store");
        Console.WriteLine("  [PASS] Classic iTunes + AMDS running");
    }

    private static void TestClassicITunesStopped()
    {
        var eval = DependencyService.EvaluateEnvironment(new AppleEnvironmentSnapshot
        {
            ClassicServiceName = "Apple Mobile Device Service",
            ClassicServiceKeyExists = true,
            ClassicServiceRunning = false,
            ClassicServiceStopped = true,
            ClassicAmdsExeExists = true,
            ClassicITunesExeExists = true,
            ClassicITunesVersion = "12.13.4.4",
            UsbmuxPortListening = false,
        });
        Assert(eval.AppleDrivers == DependencyState.Ok, "Stopped service should still be Ok (installed)");
        Assert(eval.ITunes == DependencyState.Ok, "iTunes should be Ok");
        Assert(eval.AppleDriversDetail == "service_stopped", "Detail should be service_stopped");
        Assert(eval.IsAppleServiceStopped, "IsAppleServiceStopped should be true");
        Assert(!eval.IsAppleServiceRunning, "IsAppleServiceRunning should be false");
        Console.WriteLine("  [PASS] Classic iTunes + AMDS stopped (does not ask to reinstall)");
    }

    private static void TestStandaloneAmdsRunning()
    {
        var eval = DependencyService.EvaluateEnvironment(new AppleEnvironmentSnapshot
        {
            ClassicServiceName = "Apple Mobile Device Service",
            ClassicServiceKeyExists = true,
            ClassicServiceRunning = true,
            ClassicAmdsExeExists = true,
            UsbmuxPortListening = true,
        });
        Assert(eval.AppleDrivers == DependencyState.Ok, "Standalone AMDS drivers should be Ok");
        Assert(eval.ITunes == DependencyState.Ok, "Standalone AMDS should satisfy iTunes row");
        Assert(eval.ITunesDetail == "drivers_only", "Detail should be drivers_only");
        Assert(eval.IsAppleServiceRunning, "Should be running");
        Console.WriteLine("  [PASS] Standalone AMDS running");
    }

    private static void TestOrphanedRegistryKeyDoesNotFalsePositive()
    {
        var eval = DependencyService.EvaluateEnvironment(new AppleEnvironmentSnapshot
        {
            ClassicAmdsRegistryExists = true,
            ClassicAmdsExeExists = false,
            ClassicServiceKeyExists = false,
            ClassicITunesExeExists = false,
            ClassicITunesUninstallExists = false,
        });
        Assert(eval.AppleDrivers == DependencyState.Missing, "Orphaned AMDS reg key must not report Ok");
        Assert(eval.ITunes == DependencyState.Missing, "Orphaned reg key must not report iTunes Ok");
        Console.WriteLine("  [PASS] Orphaned registry key does not false-positive");
    }

    private static void TestOrphanedAmdsFilesDoNotFalsePositive()
    {
        var leftoverOnly = DependencyService.EvaluateEnvironment(new AppleEnvironmentSnapshot
        {
            ClassicAmdsExeExists = true,
            ClassicServiceKeyExists = false,
            ClassicServiceRunning = false,
            StoreITunesInstalled = false,
            StoreAppleDevicesInstalled = false,
            UsbmuxPortListening = false,
        });
        Assert(leftoverOnly.AppleDrivers == DependencyState.Missing,
            "Leftover AMDS exe without service/process/Store/port must be Missing");
        Assert(leftoverOnly.AppleDriversDetail == "files_present",
            $"Expected files_present detail, got {leftoverOnly.AppleDriversDetail}");
        Assert(leftoverOnly.ITunes == DependencyState.Missing,
            "Leftover AMDS exe without service must not satisfy iTunes row");

        var itunesWithoutService = DependencyService.EvaluateEnvironment(new AppleEnvironmentSnapshot
        {
            ClassicAmdsExeExists = true,
            ClassicITunesExeExists = true,
            ClassicITunesVersion = "12.13.4.4",
            ClassicServiceKeyExists = false,
            UsbmuxPortListening = false,
        });
        Assert(itunesWithoutService.AppleDrivers == DependencyState.Missing,
            "Classic iTunes exe without registered service must still flag missing drivers");
        Assert(itunesWithoutService.ITunes == DependencyState.Ok,
            "Classic iTunes exe should still be recognized as installed");
        Console.WriteLine("  [PASS] Leftover AMDS files without service do not false-positive");
    }

    private static void TestStoreITunesRunning()
    {
        var eval = DependencyService.EvaluateEnvironment(new AppleEnvironmentSnapshot
        {
            StoreITunesInstalled = true,
            StoreITunesVersion = "12134.4.57019.0",
            StoreProcessRunning = true,
            UsbmuxPortListening = true,
        });
        Assert(eval.AppleDrivers == DependencyState.Ok, "Store iTunes running drivers should be Ok");
        Assert(eval.ITunes == DependencyState.Ok, "Store iTunes should be Ok");
        Assert(eval.AppleDriversDetail == "store_process_running", "Detail should be store_process_running");
        Assert(eval.ITunesDetail == "store", "iTunes detail should be store");
        Assert(eval.IsStoreITunes, "Should be flagged as Store iTunes");
        Assert(eval.InstalledITunesVersion == "12134.4.57019.0", "Store version mismatch");
        Assert(eval.IsAppleServiceRunning, "Should be running");
        Console.WriteLine("  [PASS] Microsoft Store iTunes running");
    }

    private static void TestStoreITunesInactive()
    {
        var eval = DependencyService.EvaluateEnvironment(new AppleEnvironmentSnapshot
        {
            StoreITunesInstalled = true,
            StoreITunesVersion = "12134.4.57019.0",
            StoreProcessRunning = false,
            UsbmuxPortListening = false,
        });
        Assert(eval.AppleDrivers == DependencyState.Ok, "Installed Store iTunes must not claim Missing");
        Assert(eval.ITunes == DependencyState.Ok, "Installed Store iTunes must be Ok");
        Assert(eval.AppleDriversDetail == "store_installed_inactive", "Detail should be store_installed_inactive");
        Assert(eval.ITunesDetail == "store", "iTunes detail should be store");
        Assert(!eval.IsAppleServiceRunning, "Process is not running");
        Assert(!eval.IsAppleServiceStopped, "Not classic stopped service");
        Console.WriteLine("  [PASS] Microsoft Store iTunes inactive (does not ask to reinstall)");
    }

    private static void TestStoreAppleDevicesRunning()
    {
        var eval = DependencyService.EvaluateEnvironment(new AppleEnvironmentSnapshot
        {
            StoreAppleDevicesInstalled = true,
            StoreAppleDevicesVersion = "1.1284.1045.0",
            UsbmuxPortListening = true,
        });
        Assert(eval.AppleDrivers == DependencyState.Ok, "Apple Devices drivers should be Ok");
        Assert(eval.ITunes == DependencyState.Ok, "Apple Devices should satisfy iTunes/Apple Devices row");
        Assert(eval.AppleDriversDetail == "store_process_running", "Detail should be store_process_running");
        Assert(eval.ITunesDetail == "apple_devices", "Detail should be apple_devices");
        Assert(eval.HasAppleDevicesApp, "HasAppleDevicesApp should be true");
        Assert(eval.InstalledAppleDevicesVersion == "1.1284.1045.0", "Version mismatch");
        Assert(eval.IsAppleServiceRunning, "Should be running");
        Console.WriteLine("  [PASS] Microsoft Store Apple Devices running");
    }

    private static void TestStoreAppleDevicesInactive()
    {
        var eval = DependencyService.EvaluateEnvironment(new AppleEnvironmentSnapshot
        {
            StoreAppleDevicesInstalled = true,
            StoreAppleDevicesVersion = "1.1284.1045.0",
        });
        Assert(eval.AppleDrivers == DependencyState.Ok, "Installed Apple Devices must be Ok");
        Assert(eval.ITunes == DependencyState.Ok, "Installed Apple Devices must satisfy row");
        Assert(eval.AppleDriversDetail == "store_installed_inactive", "Detail should be store_installed_inactive");
        Assert(eval.ITunesDetail == "apple_devices", "Detail should be apple_devices");
        Assert(eval.HasAppleDevicesApp, "HasAppleDevicesApp should be true");
        Console.WriteLine("  [PASS] Microsoft Store Apple Devices inactive");
    }

    private static void TestLegacyITunesConflictRules()
    {
        var conflict = DependencyService.EvaluateEnvironment(new AppleEnvironmentSnapshot
        {
            ClassicITunesUninstallExists = true,
            ClassicITunesVersion = "12.6.5.3",
            IsLegacyITunes = true,
            ClassicServiceKeyExists = false,
        });
        Assert(conflict.HasLegacyConflict, "Legacy iTunes without working drivers must flag conflict");

        var noConflict = DependencyService.EvaluateEnvironment(new AppleEnvironmentSnapshot
        {
            ClassicITunesUninstallExists = true,
            ClassicITunesVersion = "12.6.5.3",
            IsLegacyITunes = true,
            ClassicServiceKeyExists = true,
            ClassicServiceRunning = true,
        });
        Assert(!noConflict.HasLegacyConflict, "Legacy iTunes with working drivers should not flag conflict");
        Console.WriteLine("  [PASS] Legacy iTunes conflict rules");
    }

    private static void TestICloudDetection()
    {
        var classic = DependencyService.EvaluateEnvironment(new AppleEnvironmentSnapshot { ClassicICloudInstalled = true });
        Assert(classic.ICloud == DependencyState.Ok, "Classic iCloud should be Ok");

        var store = DependencyService.EvaluateEnvironment(new AppleEnvironmentSnapshot { StoreICloudInstalled = true });
        Assert(store.ICloud == DependencyState.Ok, "Store iCloud should be Ok");

        var missing = DependencyService.EvaluateEnvironment(new AppleEnvironmentSnapshot());
        Assert(missing.ICloud == DependencyState.Missing, "Missing iCloud should be Missing");
        Console.WriteLine("  [PASS] iCloud detection evaluation");
    }

    private static void TestParseScQueryState()
    {
        var running = DependencyService.ParseScQueryState(
            "SERVICE_NAME: Apple Mobile Device Service\r\n" +
            "        TYPE               : 10  WIN32_OWN_PROCESS\r\n" +
            "        STATE              : 4  RUNNING\r\n");
        Assert(running.isRunning && !running.isStopped, "STATE 4 must parse as running");

        var stoppedRu = DependencyService.ParseScQueryState(
            "ИМЯ_СЛУЖБЫ: Apple Mobile Device Service\r\n" +
            "        STATE              : 1  ОСТАНОВЛЕНА\r\n");
        Assert(!stoppedRu.isRunning && stoppedRu.isStopped, "STATE 1 must parse as stopped regardless of locale");

        var pending = DependencyService.ParseScQueryState("        STATE              : 2  START_PENDING\r\n");
        Assert(!pending.isRunning && !pending.isStopped, "STATE 2 must be neither running nor stopped");

        var empty = DependencyService.ParseScQueryState("");
        Assert(!empty.isRunning && !empty.isStopped, "Empty sc output must return false/false");
        Console.WriteLine("  [PASS] sc.exe query state parser");
    }

    private static void TestParseAppxPackages()
    {
        var parsed = DependencyService.ParseAppxPackages(
            "AppleInc.iTunes|12134.4.57019.0\r\n" +
            "AppleInc.AppleDevices|1.1284.1045.0\r\n" +
            "AppleInc.iCloud\r\n" +
            "   \r\n");
        Assert(parsed.Count == 3, $"Expected 3 packages, got {parsed.Count}");
        Assert(parsed["appleinc.itunes"] == "12134.4.57019.0", "Case-insensitive lookup failed for iTunes");
        Assert(parsed["AppleInc.AppleDevices"] == "1.1284.1045.0", "AppleDevices version mismatch");
        Assert(parsed["AppleInc.iCloud"] is null, "Package without version should map to null");
        Assert(DependencyService.ParseAppxPackages("").Count == 0, "Empty output should yield empty dictionary");
        Console.WriteLine("  [PASS] Get-AppxPackage output parser");
    }

    private static void TestDisplayNameMatching()
    {
        Assert(DependencyService.IsMatchingITunesDisplayName("iTunes"), "Exact 'iTunes' should match");
        Assert(DependencyService.IsMatchingITunesDisplayName("iTunes 12.6.5.3"), "'iTunes 12.6.5.3' should match");
        Assert(DependencyService.IsMatchingITunesDisplayName("iTunes (64-bit)"), "'iTunes (64-bit)' should match");
        Assert(DependencyService.IsMatchingITunesDisplayName("iTunes 64-bit"), "'iTunes 64-bit' should match");
        Assert(DependencyService.IsMatchingITunesDisplayName("Apple iTunes"), "'Apple iTunes' should match");
        Assert(DependencyService.IsMatchingITunesDisplayName("Apple iTunes 12.13.4.4"), "'Apple iTunes 12.13.4.4' should match");
        Assert(!DependencyService.IsMatchingITunesDisplayName("iTunes Fixer Utility"), "Unrelated app should not match");
        Assert(!DependencyService.IsMatchingITunesDisplayName("iTunes Backup Explorer"), "Unrelated backup tool should not match");
        Assert(!DependencyService.IsMatchingITunesDisplayName("My iTunes Backup"), "Unrelated app should not match");
        Assert(!DependencyService.IsMatchingITunesDisplayName(""), "Empty name should not match");
        Assert(!DependencyService.IsMatchingITunesDisplayName(null), "Null name should not match");
        Console.WriteLine("  [PASS] iTunes DisplayName matching");
    }

    private static void TestLegacyVersionCheck()
    {
        Assert(DependencyService.IsLegacyITunesVersion("12.6.5.3"), "12.6.5.3 should be legacy");
        Assert(DependencyService.IsLegacyITunesVersion("12.6.4.3"), "12.6.4.3 should be legacy");
        Assert(DependencyService.IsLegacyITunesVersion("12.6-custom"), "12.6-custom should be legacy");
        Assert(!DependencyService.IsLegacyITunesVersion("12.13.4.4"), "12.13.4.4 should not be legacy");
        Assert(!DependencyService.IsLegacyITunesVersion("12.6.5.4"), "12.6.5.4 should not be legacy");
        Assert(!DependencyService.IsLegacyITunesVersion(""), "Empty version should not be legacy");
        Assert(!DependencyService.IsLegacyITunesVersion(null), "Null version should not be legacy");
        Console.WriteLine("  [PASS] Legacy iTunes version check");
    }

    private static void TestIsValidExecutableFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ipastudio-dep-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var good = Path.Combine(dir, "good.exe");
            var bytes = new byte[1024];
            bytes[0] = (byte)'M';
            bytes[1] = (byte)'Z';
            File.WriteAllBytes(good, bytes);
            Assert(DependencyService.IsValidExecutableFile(good, 512), "Valid MZ exe should pass");
            Assert(!DependencyService.IsValidExecutableFile(good, 2048), "Too-small MZ exe should fail");

            var html = Path.Combine(dir, "error.exe");
            File.WriteAllText(html, new string('x', 2000));
            Assert(!DependencyService.IsValidExecutableFile(html, 512), "Non-MZ file should fail");

            var missing = Path.Combine(dir, "nope.exe");
            Assert(!DependencyService.IsValidExecutableFile(missing, 1), "Missing file should fail");
            Console.WriteLine("  [PASS] Executable validation");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* ignore */ }
        }
    }

    private static void TestDependencyStatusCanAutoContinue()
    {
        var okRunning = new DependencyStatus
        {
            AppleDrivers = DependencyState.Ok,
            CliTools = DependencyState.Ok,
            AppleDriversDetail = "service_running",
            IsAppleServiceRunning = true,
        };
        Assert(okRunning.AllReady && okRunning.CanAutoContinue, "Running service + tools must auto-continue");

        var okStopped = new DependencyStatus
        {
            AppleDrivers = DependencyState.Ok,
            CliTools = DependencyState.Ok,
            AppleDriversDetail = "service_stopped",
            IsAppleServiceStopped = true,
        };
        Assert(okStopped.AllReady && !okStopped.CanAutoContinue, "Stopped service must pause on SetupView");

        var okStoreInactive = new DependencyStatus
        {
            AppleDrivers = DependencyState.Ok,
            CliTools = DependencyState.Ok,
            AppleDriversDetail = "store_installed_inactive",
        };
        Assert(okStoreInactive.AllReady && okStoreInactive.IsStoreInactive && !okStoreInactive.CanAutoContinue,
            "Inactive Store app must pause with info banner rather than auto-continue or claim Missing");

        var missingTools = new DependencyStatus
        {
            AppleDrivers = DependencyState.Ok,
            CliTools = DependencyState.Missing,
            AppleDriversDetail = "service_running",
            IsAppleServiceRunning = true,
        };
        Assert(!missingTools.AllReady && !missingTools.CanAutoContinue, "Missing tools must not auto-continue");
        Console.WriteLine("  [PASS] DependencyStatus auto-continue rules");
    }

    private static void TestCheckAllReportsMissingToolsWithoutCrash()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ipastudio-check-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var tools = new ToolLocator(dir)
            {
                DataFolderOverride = Path.Combine(dir, "data"),
                UseBetaAppleAuthentication = true,
            };
            using var http = new HttpClient();
            var svc = new DependencyService(tools, http);
            svc.CheckAllAsync().GetAwaiter().GetResult();

            Assert(svc.Status.CliTools == DependencyState.Missing, "Empty tools folder should be Missing");
            Assert(!string.IsNullOrEmpty(svc.Status.CliToolsDetail), "CliToolsDetail should list missing files");
            Assert(svc.Status.CliToolsDetail!.Contains("ipatool.exe", StringComparison.OrdinalIgnoreCase),
                "CliToolsDetail should include ipatool.exe");
            Assert(svc.Status.CliToolsDetail!.Contains("ideviceinstaller.exe", StringComparison.OrdinalIgnoreCase),
                "CliToolsDetail should include ideviceinstaller.exe");
            Console.WriteLine("  [PASS] CheckAllAsync reports missing CLI tool details");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* ignore */ }
        }
    }

    private static void TestInstallCliToolsSkipsUnusedV2AndV3WhenBetaActive()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ipastudio-tools-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // Seed only the files needed for SAP beta + imobiledevice (NO v2, NO v3, NO anisette).
            var betaDir = Path.Combine(dir, "tools", "windows_amd64_sap_beta");
            var imobileDir = Path.Combine(dir, "tools", "imobiledevice");
            Directory.CreateDirectory(betaDir);
            Directory.CreateDirectory(imobileDir);
            File.WriteAllBytes(Path.Combine(betaDir, "ipatool.exe"), [1, 2, 3]);
            foreach (var exe in new[]
            {
                "ideviceinstaller.exe",
                "idevice_id.exe",
                "ideviceinfo.exe",
                "idevicepair.exe",
                "idevicediagnostics.exe",
            })
            {
                File.WriteAllBytes(Path.Combine(imobileDir, exe), [1, 2, 3]);
            }

            var requestedUrls = new List<string>();
            var handler = new FakeHttpHandler(req =>
            {
                requestedUrls.Add(req.RequestUri!.ToString());
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            var tools = new ToolLocator(dir)
            {
                DataFolderOverride = Path.Combine(dir, "data"),
                UseBetaAppleAuthentication = true,
                IpatoolVersion = 2,
            };
            using var http = new HttpClient(handler);
            var svc = new DependencyService(tools, http);

            var ok = svc.InstallCliToolsAsync().GetAwaiter().GetResult();
            Assert(ok, "InstallCliToolsAsync should succeed without v2/v3 when SAP beta is active");
            Assert(svc.Status.CliTools == DependencyState.Ok, "CliTools should be Ok");
            Assert(requestedUrls.Count == 0,
                $"Expected 0 network calls, got: {string.Join(", ", requestedUrls)}");
            Console.WriteLine("  [PASS] InstallCliToolsAsync skips unused v2/v3 when SAP beta active");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* ignore */ }
        }
    }

    private static void TestInstallCliToolsPropagatesFailureWhenDownloadFails()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ipastudio-tools-fail-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var handler = new FakeHttpHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("down", Encoding.UTF8),
                });

            var tools = new ToolLocator(dir)
            {
                DataFolderOverride = Path.Combine(dir, "data"),
                UseBetaAppleAuthentication = true,
                IpatoolVersion = 2,
            };
            using var http = new HttpClient(handler);
            var svc = new DependencyService(tools, http);

            var ok = svc.InstallCliToolsAsync().GetAwaiter().GetResult();
            Assert(!ok, "InstallCliToolsAsync should fail when download returns 503");
            Assert(svc.Status.CliTools == DependencyState.Failed, "CliTools should be Failed");
            Assert(!string.IsNullOrEmpty(svc.Status.LastError), "LastError should describe the failure");
            Console.WriteLine("  [PASS] InstallCliToolsAsync records failure cleanly on HTTP 503");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* ignore */ }
        }
    }

    private static void TestToolLocatorFallbackRootAndZeroByteCheck()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ipastudio-fallback-tests-" + Guid.NewGuid().ToString("N"));
        var dataDir = Path.Combine(dir, "data");
        try
        {
            static void SeedTools(string root, bool includeIpatool, bool zeroByteDiag = false)
            {
                var beta = Path.Combine(root, "windows_amd64_sap_beta");
                var imobile = Path.Combine(root, "imobiledevice");
                Directory.CreateDirectory(beta);
                Directory.CreateDirectory(imobile);
                if (includeIpatool) File.WriteAllBytes(Path.Combine(beta, "ipatool.exe"), [1, 2, 3]);
                File.WriteAllBytes(Path.Combine(imobile, "ideviceinstaller.exe"), [1, 2, 3]);
                File.WriteAllBytes(Path.Combine(imobile, "idevice_id.exe"), [1, 2, 3]);
                File.WriteAllBytes(Path.Combine(imobile, "ideviceinfo.exe"), [1, 2, 3]);
                File.WriteAllBytes(Path.Combine(imobile, "idevicediagnostics.exe"), zeroByteDiag ? [] : [1, 2, 3]);
            }

            var bundled = Path.Combine(dir, "tools");
            var fallback = Path.Combine(dataDir, "tools");

            // Case 1: bundled incomplete (empty), fallback complete -> switches to fallback.
            SeedTools(fallback, includeIpatool: true);
            var tools = new ToolLocator(dir)
            {
                DataFolderOverride = dataDir,
                UseBetaAppleAuthentication = true,
            };
            tools.TryUseFallbackToolsRoot();
            Assert(string.Equals(tools.ToolsRoot, fallback, StringComparison.OrdinalIgnoreCase),
                $"Expected fallback root '{fallback}', got '{tools.ToolsRoot}'");
            Assert(tools.ValidateTools().Count == 0, "Fallback root should pass ValidateTools");

            // Case 2: bundled becomes complete (e.g. after app update) -> switches back to bundled.
            SeedTools(bundled, includeIpatool: true);
            tools.TryUseFallbackToolsRoot();
            Assert(tools.ToolsRootOverride is null, "Complete bundled root must clear stale fallback override");

            // Case 3: 0-byte truncated tool binary must be flagged as missing by ValidateToolsNonEmpty!
            SeedTools(bundled, includeIpatool: true, zeroByteDiag: true);
            var missing = tools.ValidateToolsNonEmpty();
            Assert(missing.Count == 1 && missing[0].EndsWith("idevicediagnostics.exe", StringComparison.OrdinalIgnoreCase),
                $"Expected 0-byte idevicediagnostics.exe to be reported missing, got: {string.Join(", ", missing)}");

            // Case 4: custom caller override is not overwritten.
            var custom = Path.Combine(dir, "custom-tools");
            tools.ToolsRootOverride = custom;
            tools.TryUseFallbackToolsRoot();
            Assert(string.Equals(tools.ToolsRootOverride, custom, StringComparison.OrdinalIgnoreCase),
                "Custom ToolsRootOverride must not be overwritten");

            Console.WriteLine("  [PASS] ToolLocator fallback persistence and 0-byte check");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* ignore */ }
        }
    }

    private static void TestParseUninstallCommand()
    {
        var (exe1, args1) = DependencyService.ParseUninstallCommand("MsiExec.exe /I{12345678-1234-1234-1234-1234567890AB}");
        Assert(exe1 == "msiexec.exe" && args1 == "/x {12345678-1234-1234-1234-1234567890AB} /passive /norestart",
            $"Unexpected msiexec GUID parse: {exe1} | {args1}");

        var (exe2, args2) = DependencyService.ParseUninstallCommand("\"C:\\Program Files\\Vendor\\unins000.exe\" /SILENT");
        Assert(exe2 == "C:\\Program Files\\Vendor\\unins000.exe" && args2 == "/SILENT",
            $"Unexpected quoted exe parse: {exe2} | {args2}");

        var (exe3, args3) = DependencyService.ParseUninstallCommand("C:\\Vendor\\uninstall.exe /quiet");
        Assert(exe3 == "C:\\Vendor\\uninstall.exe" && args3 == "/quiet",
            $"Unexpected unquoted exe parse: {exe3} | {args3}");

        var (exe4, args4) = DependencyService.ParseUninstallCommand("{ABCDEF01-2345-6789-ABCD-EF0123456789}");
        Assert(exe4 == "msiexec.exe" && args4 == "/x {ABCDEF01-2345-6789-ABCD-EF0123456789} /passive /norestart",
            $"Unexpected bare GUID parse: {exe4} | {args4}");

        Console.WriteLine("  [PASS] Uninstall command parser");
    }

    private static void TestInstallCliToolsCleansUpCorruptedArchive()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ipastudio-tools-corrupt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var betaZip = Path.Combine(Path.GetTempPath(), "ipatool-cpp-1.0.10-store-amd.zip");
            try { if (File.Exists(betaZip)) File.Delete(betaZip); } catch { /* ignore */ }

            var handler = new FakeHttpHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([0x01, 0x02, 0x03, 0x04]),
                });

            var tools = new ToolLocator(dir)
            {
                DataFolderOverride = Path.Combine(dir, "data"),
                UseBetaAppleAuthentication = true,
                IpatoolVersion = 2,
            };
            using var http = new HttpClient(handler);
            var svc = new DependencyService(tools, http);

            var ok = svc.InstallCliToolsAsync().GetAwaiter().GetResult();
            Assert(!ok, "InstallCliToolsAsync should fail on corrupted archive");
            Assert(svc.Status.CliTools == DependencyState.Failed, "CliTools should be Failed");
            Assert(svc.Status.LastError!.Contains("checksum", StringComparison.OrdinalIgnoreCase),
                $"Expected checksum error, got: {svc.Status.LastError}");
            Assert(!File.Exists(betaZip), "Temporary ipatool-cpp zip must be cleaned up after checksum mismatch");
            Assert(!File.Exists(betaZip + ".part"), "Temporary .part file must be cleaned up");
            Console.WriteLine("  [PASS] InstallCliToolsAsync cleans up corrupted temp zip on failure");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* ignore */ }
        }
    }

    private sealed class FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
