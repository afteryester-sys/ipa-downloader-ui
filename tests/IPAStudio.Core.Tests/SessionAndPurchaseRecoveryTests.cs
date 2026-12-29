namespace IPAStudio.Core.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using IPAStudio.Core.Localization;
using IPAStudio.Core.Models;
using IPAStudio.Core.Services;
using IPAStudio.Core.Tools;

/// <summary>
/// Unit tests covering session expiry detection, store purchase recovery,
/// list-versions error propagation, cookie-jar reset retries, empty songList handling,
/// and purchases cache invalidation on account changes/logout.
/// </summary>
public static class SessionAndPurchaseRecoveryTests
{
    private sealed record RecordedCall(string FileName, IReadOnlyList<string> Arguments, bool Streaming);

    private sealed class FakeProcessRunner : ProcessRunner
    {
        private readonly Func<RecordedCall, ProcessResult> _handler;

        public List<RecordedCall> Calls { get; } = new();

        public FakeProcessRunner(Func<RecordedCall, ProcessResult> handler)
        {
            _handler = handler;
        }

        public override Task<ProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            Action<string>? onOutputLine = null,
            Action<string>? onErrorLine = null,
            IReadOnlyList<string>? stdinLines = null,
            Action<StreamWriter>? onStdinReady = null,
            IReadOnlyDictionary<string, string>? environment = null,
            bool closeStdin = false,
            string? workingDirectory = null,
            bool quiet = false,
            CancellationToken ct = default)
        {
            var call = new RecordedCall(fileName, arguments.ToArray(), Streaming: false);
            Calls.Add(call);
            var res = _handler(call);
            if (!string.IsNullOrEmpty(res.StdOut))
                onOutputLine?.Invoke(res.StdOut);
            if (!string.IsNullOrEmpty(res.StdErr))
                onErrorLine?.Invoke(res.StdErr);
            return Task.FromResult(res);
        }

        public override Task<ProcessResult> RunStreamingAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            Action<string>? onSegment = null,
            IReadOnlyDictionary<string, string>? environment = null,
            string? workingDirectory = null,
            bool closeStdin = true,
            CancellationToken ct = default)
        {
            var call = new RecordedCall(fileName, arguments.ToArray(), Streaming: true);
            Calls.Add(call);
            var res = _handler(call);
            if (!string.IsNullOrEmpty(res.StdOut))
                onSegment?.Invoke(res.StdOut);
            if (!string.IsNullOrEmpty(res.StdErr))
                onSegment?.Invoke(res.StdErr);
            return Task.FromResult(res);
        }
    }

    private sealed class NotFoundHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }

    private sealed class TestHarness : IDisposable
    {
        public string TempRoot { get; }
        public string AppsFolder { get; }
        public ToolLocator Tools { get; }
        public FakeProcessRunner Runner { get; }
        public AuthService Auth { get; }
        public HttpClient Http { get; }
        public DownloadService Download { get; }

        public TestHarness(
            Func<RecordedCall, ProcessResult> handler,
            bool useBeta = true,
            int ipatoolVersion = 2)
        {
            TempRoot = Path.Combine(Path.GetTempPath(), "IPAStudioRecoveryTest_" + Guid.NewGuid().ToString("N"));
            AppsFolder = Path.Combine(TempRoot, "Apps");
            Directory.CreateDirectory(AppsFolder);

            Tools = new ToolLocator(TempRoot)
            {
                // Isolate DataFolderOverride so even UseBetaAppleAuthentication = true never
                // touches the user's real %LOCALAPPDATA%\IPAStudio\ipatool-rs profile.
                DataFolderOverride = Path.Combine(TempRoot, "Data"),
                UseBetaAppleAuthentication = useBeta,
                IpatoolVersion = ipatoolVersion,
                AppsFolder = AppsFolder,
            };

            // Ensure File.Exists(_tools.IpatoolPath) returns true for list-purchases checks.
            var ipatoolDir = Path.GetDirectoryName(Tools.IpatoolPath)!;
            Directory.CreateDirectory(ipatoolDir);
            File.WriteAllText(Tools.IpatoolPath, "");

            Runner = new FakeProcessRunner(handler);
            var secrets = new AuthSecretStore(Tools);
            Auth = new AuthService(Tools, Runner, secrets);
            Http = new HttpClient(new NotFoundHttpHandler());
            Download = new DownloadService(Tools, Runner, Http, Auth)
            {
                MaxAttempts = 1,
            };
        }

        public string EnsureDummyCookieJar()
        {
            var path = IpatoolProfile.CookieJarPath(Tools);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "# Netscape HTTP Cookie File\n.apple.com\tTRUE\t/\tTRUE\t0\ttest\t1\n");
            return path;
        }

        public void Dispose()
        {
            Http.Dispose();
            try
            {
                if (Directory.Exists(TempRoot))
                    Directory.Delete(TempRoot, recursive: true);
            }
            catch { }
        }
    }

    public static void RunAll()
    {
        var prevUserProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        var isolatedHome = Path.Combine(Path.GetTempPath(), "IPAStudioHome_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(isolatedHome);
        Environment.SetEnvironmentVariable("USERPROFILE", isolatedHome);

        try
        {
            TestSessionExpiredSignaturesAndNegatives();
            TestStoreSessionExpiredSignaturesAndNegatives();
            TestLoginAndClassifySafety();
            TestDescribeStoreFailureOwnedVsUnownedEmptySongList();
            TestCheckLicenseFlagsAndSessionExpiry();
            TestPurchasePrefersAppIdAndUsesForceFallback();
            TestPurchaseRespectsV2AndV3FlagCompatibility();
            TestPurchaseChecksExpiryBeforeAlreadyAndReauthenticates();
            TestPurchaseRetriesOnCookieJarFailure();
            TestListVersionsStatusAndReauth();
            TestDownloadCookieJarFailureAndEmptySongListCookieReset();
            TestDownloadEmptySongListPurchaseExpiredAndSilentReauth();
            TestDownloadBundleIdOnlyRunsPurchaseRecovery();
            TestDownloadPreservesPurchaseErrorAndRetrySessionExpired();
            TestDownloadPreservesOuterPurchaseErrorOnPinnedEmptySongList();
            TestDownloadPinnedRetryDoesNotDuplicatePurchaseLoop();
            TestDownloadEmptySongListOwnedAppReportsNotInStore();
            TestDownloadListVersions403BubblesSessionExpired();
            TestPurchasesCacheInvalidatedOnAccountChangeAndLogout();
            TestPurchasesCacheDoesNotWriteUnderSwitchedAccount();
            TestListPurchasesAllUsesYearlyRangesAndReportsProgress();
            TestListPurchasesAllFallsBackWhenRangeUnsupported();
            TestListPurchasesAllSurvivesSingleYearFailure();
            TestListPurchasesAllAbortsEarlyOnRateLimit();
            TestListPurchasesAllAbortsEarlyOnHardNetworkFailure();
        }
        finally
        {
            Environment.SetEnvironmentVariable("USERPROFILE", prevUserProfile);
            try { if (Directory.Exists(isolatedHome)) Directory.Delete(isolatedHome, recursive: true); } catch { }
        }
    }

    private static void TestSessionExpiredSignaturesAndNegatives()
    {
        string[] positives =
        {
            "account file is not protected. Please run 'auth login' again.",
            "not logged in",
            "Please run 'auth login' again",
            "Please run \"auth login\" again",
            "password token is expired",
            "Password token has expired",
            "passwordTokenExpired",
            "token is expired",
            "token has expired",
            "Session expired",
            "session has expired",
            "Sign in to the iTunes Store",
            "failureType 2034",
            "failureType: \"2034\"",
            "failureType=2034",
            "{\"failureType\":\"2034\"}",
            "{\"failureType\": 2034}",
            "{\"code\":2034}",
            "error code 2034",
            "errorCode=2034",
            "code: 2034",
        };
        foreach (var msg in positives)
            AssertEqual(AuthService.IsSessionExpiredError(msg), true, $"IsSessionExpiredError should match: {msg}");

        string?[] negatives =
        {
            null,
            "",
            "2034",
            "App ID 1203456 not found",
            "Version 2034 released",
            "Downloaded 2034 bytes",
            "Purchase error: Your password has changed.",
            "Error: received unexpected update status code: 403",
            "status code: 401",
            "HTTP 403",
            "HTTP 401",
        };
        foreach (var msg in negatives)
            AssertEqual(AuthService.IsSessionExpiredError(msg), false, $"IsSessionExpiredError must NOT match: {msg ?? "<null>"}");
    }

    private static void TestStoreSessionExpiredSignaturesAndNegatives()
    {
        string[] positives =
        {
            "passwordTokenExpired",
            "Session expired",
            "Sign in to the iTunes Store",
            "failureType 2034",
            "Purchase error: Your password has changed.",
            "Error: received unexpected update status code: 403",
            "status code: 401",
            "HTTP 401",
            "HTTP 403",
            "HTTP/1.1 403 Forbidden",
            "401 Unauthorized",
            "403 Forbidden",
            "{\"status\":403}",
            "{\"status_code\":401}",
            "status=401",
            "status=403",
        };
        foreach (var msg in positives)
            AssertEqual(AuthService.IsStoreSessionExpiredError(msg), true, $"IsStoreSessionExpiredError should match: {msg}");

        string?[] negatives =
        {
            null,
            "",
            "2034",
            "App 4031 not found",
            "1403 bytes transferred",
            "download status: 403 KB/s",
            "status: 403 ms",
            "Download error: invalid response: empty songList",
        };
        foreach (var msg in negatives)
            AssertEqual(AuthService.IsStoreSessionExpiredError(msg), false, $"IsStoreSessionExpiredError must NOT match: {msg ?? "<null>"}");
    }

    private static void TestLoginAndClassifySafety()
    {
        AssertEqual(
            AuthService.Classify("Purchase error: Your password has changed.") != AuthFailureReason.SessionExpired,
            true,
            "Classify must not map 'Your password has changed.' to SessionExpired");
        AssertEqual(
            AuthService.Classify("Error: received unexpected update status code: 403") != AuthFailureReason.SessionExpired,
            true,
            "Classify must not map HTTP 403 to SessionExpired");

        using var h1 = new TestHarness(_ => new ProcessResult
        {
            ExitCode = 1,
            StdErr = "Error: Your password has changed.",
        });
        var login1 = h1.Auth.LoginAsync("user@example.com", "pw").GetAwaiter().GetResult();
        AssertEqual(login1.Success, false, "LoginAsync fails on changed-password error");
        AssertEqual(login1.Reason != AuthFailureReason.SessionExpired, true,
            "LoginAsync must not misclassify 'Your password has changed.' as SessionExpired");

        using var h2 = new TestHarness(_ => new ProcessResult
        {
            ExitCode = 1,
            StdErr = "Error: received unexpected update status code: 403",
        });
        var login2 = h2.Auth.LoginAsync("user@example.com", "pw").GetAwaiter().GetResult();
        AssertEqual(login2.Success, false, "LoginAsync fails on status code 403");
        AssertEqual(login2.Reason != AuthFailureReason.SessionExpired, true,
            "LoginAsync must not misclassify status code 403 as SessionExpired");
    }

    private static void TestDescribeStoreFailureOwnedVsUnownedEmptySongList()
    {
        AssertEqual(
            DownloadService.DescribeStoreFailure("Download error: invalid response: empty songList", LicenseState.Owned),
            Loc.Get("L.Error.NotInStore"),
            "Owned app with empty songList maps to NotInStore");
        AssertEqual(
            DownloadService.DescribeStoreFailure("failureType 5002", LicenseState.Owned),
            Loc.Get("L.Error.NotInStore"),
            "Owned app with failureType 5002 maps to NotInStore");
        AssertEqual(
            DownloadService.DescribeStoreFailure("Download error: invalid response: empty songList", LicenseState.Unknown),
            Loc.Get("L.Error.NotPurchased"),
            "Unknown license app with empty songList maps to NotPurchased");
        AssertEqual(
            DownloadService.DescribeStoreFailure("Download error: invalid response: empty songList", LicenseState.NotOwned),
            Loc.Get("L.Error.NotPurchased"),
            "NotOwned app with empty songList maps to NotPurchased");
        AssertEqual(
            DownloadService.DescribeStoreFailure("Purchase error: Your password has changed.", LicenseState.Owned),
            Loc.Get("L.Error.SessionExpired"),
            "Changed password maps to SessionExpired");
        AssertEqual(
            DownloadService.DescribeStoreFailure("Error: received unexpected update status code: 403", LicenseState.Owned),
            Loc.Get("L.Error.SessionExpired"),
            "Status code 403 maps to SessionExpired");
    }

    private static void TestCheckLicenseFlagsAndSessionExpiry()
    {
        using var h = new TestHarness(call =>
        {
            if (call.Arguments.Contains("-i") && call.Arguments.Contains("389801252"))
                return new ProcessResult { ExitCode = 1, StdErr = "Purchase error: Your password has changed." };
            return new ProcessResult { ExitCode = 1, StdErr = "Error: status code: 403" };
        });

        var s1 = h.Download.CheckLicenseAsync(389801252, "com.burbn.instagram").GetAwaiter().GetResult();
        AssertEqual(s1, LicenseState.SessionExpired, "CheckLicenseAsync detects changed password");
        AssertEqual(h.Runner.Calls[0].Arguments.Contains("-i"), true, "CheckLicenseAsync prefers -i when appId > 0");
        AssertEqual(h.Runner.Calls[0].Arguments.Contains("-b"), false, "CheckLicenseAsync does not pass -b when appId > 0");

        var s2 = h.Download.CheckLicenseAsync(0, "com.example.onlybundle").GetAwaiter().GetResult();
        AssertEqual(s2, LicenseState.SessionExpired, "CheckLicenseAsync detects status code 403");
        AssertEqual(h.Runner.Calls[1].Arguments.Contains("-b"), true, "CheckLicenseAsync falls back to -b when appId <= 0");
    }

    private static void TestPurchasePrefersAppIdAndUsesForceFallback()
    {
        var calls = 0;
        using var h = new TestHarness(call =>
        {
            calls++;
            if (calls == 1)
                return new ProcessResult { ExitCode = 1, StdErr = "Purchase error: app not found" };
            return new ProcessResult { ExitCode = 0, StdOut = "{\"success\":true}" };
        });

        var (ok, err, expired) = h.Download.PurchaseAsync(6756371742, "ru.bak.bonus").GetAwaiter().GetResult();
        AssertEqual(ok, true, "PurchaseAsync succeeds on -f fallback");
        AssertEqual(err, null, "PurchaseAsync error is null on success");
        AssertEqual(expired, false, "PurchaseAsync expired is false on success");
        AssertEqual(h.Runner.Calls.Count, 2, "PurchaseAsync called twice (normal + -f)");
        AssertEqual(h.Runner.Calls[0].Arguments.Contains("-i"), true, "First call prefers -i");
        AssertEqual(h.Runner.Calls[0].Arguments.Contains("6756371742"), true, "First call passes appId");
        AssertEqual(h.Runner.Calls[0].Arguments.Contains("-f"), false, "First call does not pass -f");
        AssertEqual(h.Runner.Calls[1].Arguments.Contains("-f"), true, "Retry passes -f");
    }

    private static void TestPurchaseRespectsV2AndV3FlagCompatibility()
    {
        // Legacy ipatool v2 `purchase` only supports -b and hard-fails on -i and -f.
        using (var h = new TestHarness(_ => new ProcessResult { ExitCode = 1, StdErr = "Purchase error: app not found" }, useBeta: false, ipatoolVersion: 2))
        {
            var (ok, _, expired) = h.Download.PurchaseAsync(6756371742, "ru.bak.bonus").GetAwaiter().GetResult();
            AssertEqual(ok, false, "v2 purchase fails on app not found");
            AssertEqual(expired, false, "v2 app not found is not session expired");
            AssertEqual(h.Runner.Calls.Count, 1, "v2 purchase must NOT retry with unsupported -f");
            AssertEqual(h.Runner.Calls[0].Arguments.Contains("-b"), true, "v2 purchase uses -b");
            AssertEqual(h.Runner.Calls[0].Arguments.Contains("-i"), false, "v2 purchase must NOT pass unsupported -i");
            AssertEqual(h.Runner.Calls[0].Arguments.Contains("-f"), false, "v2 purchase must NOT pass unsupported -f");

            var lic = h.Download.CheckLicenseAsync(6756371742, "ru.bak.bonus").GetAwaiter().GetResult();
            AssertEqual(lic, LicenseState.CheckFailed, "v2 CheckLicenseAsync returns CheckFailed");
            AssertEqual(h.Runner.Calls[1].Arguments.Contains("-b"), true, "v2 CheckLicenseAsync uses -b");
            AssertEqual(h.Runner.Calls[1].Arguments.Contains("-i"), false, "v2 CheckLicenseAsync must NOT pass unsupported -i");
        }

        // ipatool v3 `purchase` supports -i and -b, but does not document -f.
        using (var h = new TestHarness(_ => new ProcessResult { ExitCode = 1, StdErr = "Purchase error: app not found" }, useBeta: false, ipatoolVersion: 3))
        {
            var (ok, _, _) = h.Download.PurchaseAsync(6756371742, "ru.bak.bonus").GetAwaiter().GetResult();
            AssertEqual(ok, false, "v3 purchase fails on app not found");
            AssertEqual(h.Runner.Calls.Count, 1, "v3 purchase must NOT retry with -f");
            AssertEqual(h.Runner.Calls[0].Arguments.Contains("-i"), true, "v3 purchase prefers -i");
            AssertEqual(h.Runner.Calls[0].Arguments.Contains("-b"), false, "v3 purchase does not pass -b when appId > 0");
            AssertEqual(h.Runner.Calls[0].Arguments.Contains("-f"), false, "v3 purchase must NOT pass -f");
        }
    }

    private static void TestPurchaseChecksExpiryBeforeAlreadyAndReauthenticates()
    {
        // "session already expired" must NOT be treated as already purchased.
        using (var h = new TestHarness(_ => new ProcessResult
        {
            ExitCode = 1,
            StdErr = "Error: session already expired",
        }))
        {
            var (ok, _, expired) = h.Download.PurchaseAsync(12345, "com.example.app").GetAwaiter().GetResult();
            AssertEqual(ok, false, "session already expired is not success");
            AssertEqual(expired, true, "session already expired sets SessionExpired");
        }

        // Unrelated "already" message must NOT be treated as already purchased.
        using (var h = new TestHarness(_ => new ProcessResult
        {
            ExitCode = 1,
            StdErr = "Error: request already aborted",
        }))
        {
            var (ok, _, expired) = h.Download.PurchaseAsync(12345, "com.example.app").GetAwaiter().GetResult();
            AssertEqual(ok, false, "unrelated 'already' error is not success");
            AssertEqual(expired, false, "unrelated 'already' error is not SessionExpired");
        }

        // Genuine ownership message still counts as success.
        using (var h = new TestHarness(_ => new ProcessResult
        {
            ExitCode = 1,
            StdErr = "Purchase error: you already own this item",
        }))
        {
            var (ok, _, expired) = h.Download.PurchaseAsync(12345, "com.example.app").GetAwaiter().GetResult();
            AssertEqual(ok, true, "'already own' counts as success");
            AssertEqual(expired, false, "'already own' is not SessionExpired");
        }

        // Silent re-authentication on store expiry.
        var purchaseAttempt = 0;
        using (var h = new TestHarness(call =>
        {
            if (call.Arguments.Contains("auth") && call.Arguments.Contains("login"))
                return new ProcessResult { ExitCode = 0, StdOut = "{\"email\":\"user@example.com\",\"name\":\"User\"}" };

            purchaseAttempt++;
            if (purchaseAttempt == 1)
                return new ProcessResult { ExitCode = 1, StdErr = "Purchase error: Your password has changed." };

            return new ProcessResult { ExitCode = 0, StdOut = "{\"success\":true}" };
        }))
        {
            var login = h.Auth.LoginAsync("user@example.com", "pw").GetAwaiter().GetResult();
            AssertEqual(login.Success, true, "Seed login succeeded");

            var (ok, err, expired) = h.Download.PurchaseAsync(389801252, "com.burbn.instagram").GetAwaiter().GetResult();
            AssertEqual(ok, true, "PurchaseAsync succeeds after silent re-auth");
            AssertEqual(err, null, "PurchaseAsync error null after silent re-auth");
            AssertEqual(expired, false, "PurchaseAsync expired false after silent re-auth");
            AssertEqual(purchaseAttempt, 2, "PurchaseAsync retried once after silent re-auth");
        }
    }

    private static void TestPurchaseRetriesOnCookieJarFailure()
    {
        var attempt = 0;
        using var h = new TestHarness(_ =>
        {
            attempt++;
            if (attempt == 1)
                return new ProcessResult { ExitCode = 2, StdErr = "panic: cannot load cookies: invalid character '#' looking for beginning of value" };
            return new ProcessResult { ExitCode = 0, StdOut = "{\"success\":true}" };
        });

        h.EnsureDummyCookieJar();
        var (ok, _, expired) = h.Download.PurchaseAsync(123, "com.example.cookie").GetAwaiter().GetResult();
        AssertEqual(ok, true, "PurchaseAsync recovers from cookie-jar failure");
        AssertEqual(expired, false, "Cookie jar failure is not session expired");
        AssertEqual(attempt, 2, "PurchaseAsync retried once");
    }

    private static void TestListVersionsStatusAndReauth()
    {
        using (var h = new TestHarness(_ => new ProcessResult
        {
            ExitCode = 1,
            StdErr = "Error: received unexpected update status code: 403",
        }))
        {
            var res = h.Download.ListVersionsWithStatusAsync(389801252).GetAwaiter().GetResult();
            AssertEqual(res.Success, false, "ListVersionsWithStatusAsync fails on 403");
            AssertEqual(res.SessionExpired, true, "ListVersionsWithStatusAsync marks 403 as SessionExpired");
            AssertEqual(res.Versions.Count, 0, "No versions returned on 403");
        }

        using (var h = new TestHarness(_ => new ProcessResult
        {
            ExitCode = 0,
            StdOut = "Error: invalid response: empty songList",
        }))
        {
            var res = h.Download.ListVersionsWithStatusAsync(6756371742).GetAwaiter().GetResult();
            AssertEqual(res.Success, false, "ListVersionsWithStatusAsync fails on empty songList");
            AssertEqual(res.SessionExpired, false, "Empty songList alone is not SessionExpired");
        }

        var listAttempt = 0;
        using (var h = new TestHarness(call =>
        {
            if (call.Arguments.Contains("auth") && call.Arguments.Contains("login"))
                return new ProcessResult { ExitCode = 0, StdOut = "{\"email\":\"user@example.com\"}" };

            listAttempt++;
            if (listAttempt == 1)
                return new ProcessResult { ExitCode = 1, StdErr = "Error: received unexpected update status code: 403" };
            return new ProcessResult { ExitCode = 0, StdOut = "{\"externalVersionIdentifiers\":[\"8700001\",\"8700002\"]}" };
        }))
        {
            h.Auth.LoginAsync("user@example.com", "pw").GetAwaiter().GetResult();
            var res = h.Download.ListVersionsWithStatusAsync(389801252).GetAwaiter().GetResult();
            AssertEqual(res.Success, true, "ListVersionsWithStatusAsync recovers via silent re-auth");
            AssertEqual(res.Versions.Count, 2, "Parsed 2 versions after re-auth");
            AssertEqual(res.Versions[0], "8700001", "First version matches");
        }
    }

    private static string? GetArgValue(IReadOnlyList<string> args, string flag)
    {
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (args[i] == flag) return args[i + 1];
        }
        return null;
    }

    private static void TestDownloadCookieJarFailureAndEmptySongListCookieReset()
    {
        var dlCalls = 0;
        using (var h = new TestHarness(call =>
        {
            if (call.Arguments.Contains("download"))
            {
                dlCalls++;
                if (dlCalls == 1)
                    return new ProcessResult { ExitCode = 2, StdErr = "panic: cannot load cookies: invalid character '#' looking for beginning of value" };

                var outPath = GetArgValue(call.Arguments, "-o")!;
                Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
                File.WriteAllBytes(outPath, new byte[] { 0x50, 0x4B, 0x03, 0x04 });
                return new ProcessResult { ExitCode = 0, StdOut = "done" };
            }
            return new ProcessResult { ExitCode = 1, StdErr = "unexpected" };
        }))
        {
            h.EnsureDummyCookieJar();
            var app = new AppEntry { Name = "TestCookieApp", AppStoreId = 111, BundleId = "com.test.cookie" };
            var res = h.Download.DownloadAsync(app, autoPurchase: true, destinationFolder: h.AppsFolder).GetAwaiter().GetResult();
            AssertEqual(res.Success, true, "DownloadAsync recovers from cookie-jar failure");
            AssertEqual(dlCalls, 2, "Download retried once after cookie jar reset");
        }

        // Empty songList with existing cookie jar resets cookie jar and retries once.
        var emptyCalls = 0;
        using (var h = new TestHarness(call =>
        {
            if (call.Arguments.Contains("download"))
            {
                emptyCalls++;
                if (emptyCalls == 1)
                    return new ProcessResult { ExitCode = 1, StdErr = "Download error: invalid response: empty songList" };

                var outPath = GetArgValue(call.Arguments, "-o")!;
                Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
                File.WriteAllBytes(outPath, new byte[] { 0x50, 0x4B, 0x03, 0x04 });
                return new ProcessResult { ExitCode = 0, StdOut = "done" };
            }
            return new ProcessResult { ExitCode = 1, StdErr = "unexpected" };
        }))
        {
            var jar = h.EnsureDummyCookieJar();
            var app = new AppEntry { Name = "TestEmptyCookie", AppStoreId = 222, BundleId = "com.test.emptycookie", License = LicenseState.Owned };
            var res = h.Download.DownloadAsync(app, autoPurchase: true, destinationFolder: h.AppsFolder).GetAwaiter().GetResult();
            AssertEqual(res.Success, true, "DownloadAsync recovers from empty songList after cookie jar reset");
            AssertEqual(File.Exists(jar), false, "Stale cookie jar was quarantined");
            AssertEqual(emptyCalls, 2, "Download retried once after cookie jar reset on empty songList");
        }
    }

    private static void TestDownloadEmptySongListPurchaseExpiredAndSilentReauth()
    {
        var reauthed = false;
        var dlCalls = 0;
        using var h = new TestHarness(call =>
        {
            if (call.Arguments.Contains("auth") && call.Arguments.Contains("login"))
            {
                reauthed = true;
                return new ProcessResult { ExitCode = 0, StdOut = "{\"email\":\"user@example.com\"}" };
            }
            if (call.Arguments.Contains("purchase"))
            {
                if (!reauthed)
                    return new ProcessResult { ExitCode = 1, StdErr = "Purchase error: Your password has changed." };
                return new ProcessResult { ExitCode = 0, StdOut = "{\"success\":true}" };
            }
            if (call.Arguments.Contains("download"))
            {
                dlCalls++;
                if (dlCalls == 1)
                    return new ProcessResult { ExitCode = 1, StdErr = "Download error: invalid response: empty songList" };

                var outPath = GetArgValue(call.Arguments, "-o")!;
                Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
                File.WriteAllBytes(outPath, new byte[] { 0x50, 0x4B, 0x03, 0x04 });
                return new ProcessResult { ExitCode = 0, StdOut = "done" };
            }
            return new ProcessResult { ExitCode = 1, StdErr = "unexpected" };
        });

        h.Auth.LoginAsync("user@example.com", "pw").GetAwaiter().GetResult();
        var app = new AppEntry { Name = "Instagram", AppStoreId = 389801252, BundleId = "com.burbn.instagram", License = LicenseState.Owned };
        var res = h.Download.DownloadAsync(app, autoPurchase: true, destinationFolder: h.AppsFolder).GetAwaiter().GetResult();
        AssertEqual(res.Success, true, "DownloadAsync recovers from empty songList + expired purchase via silent re-auth");
        AssertEqual(reauthed, true, "Silent re-authentication was triggered");
    }

    private static void TestDownloadBundleIdOnlyRunsPurchaseRecovery()
    {
        var purchaseSawBundle = false;
        var dlCalls = 0;
        using var h = new TestHarness(call =>
        {
            if (call.Arguments.Contains("purchase"))
            {
                purchaseSawBundle = call.Arguments.Contains("-b") && call.Arguments.Contains("com.example.bundleonly");
                return new ProcessResult { ExitCode = 0, StdOut = "{\"success\":true}" };
            }
            if (call.Arguments.Contains("download"))
            {
                dlCalls++;
                if (dlCalls == 1)
                    return new ProcessResult { ExitCode = 1, StdErr = "Download error: invalid response: empty songList" };

                var outPath = GetArgValue(call.Arguments, "-o")!;
                Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
                File.WriteAllBytes(outPath, new byte[] { 0x50, 0x4B, 0x03, 0x04 });
                return new ProcessResult { ExitCode = 0, StdOut = "done" };
            }
            return new ProcessResult { ExitCode = 1, StdErr = "unexpected" };
        });

        var app = new AppEntry { Name = "BundleOnly", AppStoreId = 0, BundleId = "com.example.bundleonly" };
        var res = h.Download.DownloadAsync(app, autoPurchase: true, destinationFolder: h.AppsFolder).GetAwaiter().GetResult();
        AssertEqual(res.Success, true, "Bundle-ID-only download runs purchase recovery and succeeds");
        AssertEqual(purchaseSawBundle, true, "Purchase recovery passed -b com.example.bundleonly");
    }

    private static void TestDownloadPreservesPurchaseErrorAndRetrySessionExpired()
    {
        // Case 1: purchaseError (StoreUnavailable / 503) must not be discarded.
        using (var h = new TestHarness(call =>
        {
            if (call.Arguments.Contains("purchase"))
                return new ProcessResult { ExitCode = 1, StdErr = "Error: 503 temporarily unavailable" };
            if (call.Arguments.Contains("list-versions"))
                return new ProcessResult { ExitCode = 0, StdOut = "{}" };
            return new ProcessResult { ExitCode = 1, StdErr = "Download error: invalid response: empty songList" };
        }))
        {
            var app = new AppEntry { Name = "StoreDown", AppStoreId = 555, BundleId = "com.test.down" };
            var res = h.Download.DownloadAsync(app, autoPurchase: true, destinationFolder: h.AppsFolder).GetAwaiter().GetResult();
            AssertEqual(res.Success, false, "Download fails when purchase returned 503");
            AssertEqual(res.Error, Loc.Get("L.Error.StoreUnavailable"), "Real purchase error (StoreUnavailable) preserved");
        }

        // Case 2: purchasedRetry.SessionExpired must not be discarded.
        var dlCalls = 0;
        using (var h = new TestHarness(call =>
        {
            if (call.Arguments.Contains("purchase"))
                return new ProcessResult { ExitCode = 0, StdOut = "{\"success\":true}" };
            if (call.Arguments.Contains("download"))
            {
                dlCalls++;
                if (dlCalls == 1)
                    return new ProcessResult { ExitCode = 1, StdErr = "Download error: license required (9610)" };
                return new ProcessResult { ExitCode = 1, StdErr = "Error: received unexpected update status code: 403" };
            }
            return new ProcessResult { ExitCode = 1, StdErr = "unexpected" };
        }))
        {
            var app = new AppEntry { Name = "RetryExpired", AppStoreId = 666, BundleId = "com.test.retryexp" };
            var res = h.Download.DownloadAsync(app, autoPurchase: true, destinationFolder: h.AppsFolder).GetAwaiter().GetResult();
            AssertEqual(res.Success, false, "Download fails when retry expires session");
            AssertEqual(res.SessionExpired, true, "Retry SessionExpired preserved");
        }

        // Case 3: Purchase returning SessionExpired keeps raw download output in Detail (not localized Error).
        using (var h = new TestHarness(call =>
        {
            if (call.Arguments.Contains("purchase"))
                return new ProcessResult { ExitCode = 1, StdErr = "Purchase error: Your password has changed." };
            return new ProcessResult { ExitCode = 1, StdErr = "Download error: invalid response: empty songList" };
        }))
        {
            var app = new AppEntry { Name = "PurchaseExpiredDetail", AppStoreId = 667, BundleId = "com.test.pexpdetail" };
            var res = h.Download.DownloadAsync(app, autoPurchase: true, destinationFolder: h.AppsFolder).GetAwaiter().GetResult();
            AssertEqual(res.SessionExpired, true, "Purchase session expiry bubbles up");
            AssertEqual(res.Detail != Loc.Get("L.Error.SessionExpired"), true, "Detail must not be overwritten with localized Error");
            AssertEqual(res.Detail?.Contains("empty songList", StringComparison.OrdinalIgnoreCase) == true, true, "Detail retains raw download output");
        }
    }

    private static void TestDownloadPreservesOuterPurchaseErrorOnPinnedEmptySongList()
    {
        using var h = new TestHarness(call =>
        {
            if (call.Arguments.Contains("purchase"))
                return new ProcessResult { ExitCode = 1, StdErr = "Error: 503 temporarily unavailable" };
            if (call.Arguments.Contains("list-versions"))
                return new ProcessResult { ExitCode = 0, StdOut = "{\"externalVersionIdentifiers\":[\"9990001\"]}" };
            return new ProcessResult { ExitCode = 1, StdErr = "Download error: invalid response: empty songList" };
        });

        var app = new AppEntry { Name = "PinnedStoreDown", AppStoreId = 556, BundleId = "com.test.pinneddown", License = LicenseState.Unknown };
        var res = h.Download.DownloadAsync(app, autoPurchase: true, destinationFolder: h.AppsFolder).GetAwaiter().GetResult();
        AssertEqual(res.Success, false, "Download fails when both unpinned and pinned fail");
        AssertEqual(res.Error, Loc.Get("L.Error.StoreUnavailable"), "Outer purchase error (StoreUnavailable) preserved across pinned retry");
    }

    private static void TestDownloadPinnedRetryDoesNotDuplicatePurchaseLoop()
    {
        var purchaseCalls = 0;
        var listVersionsCalls = 0;
        var dlCalls = 0;
        var pinnedAutoPurchase = true;

        using var h = new TestHarness(call =>
        {
            if (call.Arguments.Contains("purchase"))
            {
                purchaseCalls++;
                return new ProcessResult { ExitCode = 1, StdErr = "Error: some unmapped purchase refusal" };
            }
            if (call.Arguments.Contains("list-versions"))
            {
                listVersionsCalls++;
                return new ProcessResult { ExitCode = 0, StdOut = "{\"externalVersionIdentifiers\":[\"9990001\"]}" };
            }
            if (call.Arguments.Contains("download"))
            {
                dlCalls++;
                if (call.Arguments.Contains("--external-version-id"))
                {
                    pinnedAutoPurchase = call.Arguments.Contains("--purchase");
                    return new ProcessResult { ExitCode = 1, StdErr = "Download error: invalid response: empty songList" };
                }
                return new ProcessResult { ExitCode = 1, StdErr = "Download error: invalid response: empty songList" };
            }
            return new ProcessResult { ExitCode = 1, StdErr = "unexpected" };
        });

        var app = new AppEntry { Name = "NoLoopApp", AppStoreId = 777, BundleId = "com.test.noloop", License = LicenseState.Owned };
        var res = h.Download.DownloadAsync(app, autoPurchase: true, destinationFolder: h.AppsFolder).GetAwaiter().GetResult();
        AssertEqual(res.Success, false, "Download fails when both unpinned and pinned return empty songList");
        AssertEqual(purchaseCalls, 1, "Purchase called strictly once (no duplicate loop on pinned retry)");
        AssertEqual(listVersionsCalls, 1, "list-versions called exactly once");
        AssertEqual(dlCalls, 2, "download called exactly twice (unpinned + pinned)");
        AssertEqual(pinnedAutoPurchase, false, "Pinned retry must not pass --purchase");
    }

    private static void TestDownloadEmptySongListOwnedAppReportsNotInStore()
    {
        using var h = new TestHarness(call =>
        {
            if (call.Arguments.Contains("purchase"))
                return new ProcessResult { ExitCode = 1, StdErr = "Error: license required" };
            if (call.Arguments.Contains("list-versions"))
                return new ProcessResult { ExitCode = 0, StdOut = "{}" };
            return new ProcessResult { ExitCode = 1, StdErr = "Download error: invalid response: empty songList" };
        });

        var app = new AppEntry { Name = "OwnedApp", AppStoreId = 888, BundleId = "com.test.owned", License = LicenseState.Owned };
        var res = h.Download.DownloadAsync(app, autoPurchase: true, destinationFolder: h.AppsFolder).GetAwaiter().GetResult();
        AssertEqual(res.Success, false, "Download fails");
        AssertEqual(res.Error, Loc.Get("L.Error.NotInStore"), "Owned app must report NotInStore instead of NotPurchased");
    }

    private static void TestDownloadListVersions403BubblesSessionExpired()
    {
        using var h = new TestHarness(call =>
        {
            if (call.Arguments.Contains("purchase"))
                return new ProcessResult { ExitCode = 1, StdErr = "Error: some refusal" };
            if (call.Arguments.Contains("list-versions"))
                return new ProcessResult { ExitCode = 1, StdErr = "Error: received unexpected update status code: 403" };
            return new ProcessResult { ExitCode = 1, StdErr = "Download error: invalid response: empty songList" };
        });

        var app = new AppEntry { Name = "ExpiredOnListVersions", AppStoreId = 999, BundleId = "com.test.lv403", License = LicenseState.Owned };
        var res = h.Download.DownloadAsync(app, autoPurchase: true, destinationFolder: h.AppsFolder).GetAwaiter().GetResult();
        AssertEqual(res.Success, false, "Download fails when list-versions returns 403");
        AssertEqual(res.SessionExpired, true, "list-versions 403 bubbles up as SessionExpired");
    }

    private static void TestPurchasesCacheInvalidatedOnAccountChangeAndLogout()
    {
        var activeEmail = "first@example.com";
        using var h = new TestHarness(call =>
        {
            if (call.Arguments.Contains("auth") && call.Arguments.Contains("login"))
                return new ProcessResult { ExitCode = 0, StdOut = $"{{\"email\":\"{activeEmail}\"}}" };
            if (call.Arguments.Contains("auth") && call.Arguments.Contains("revoke"))
                return new ProcessResult { ExitCode = 0, StdOut = "{}" };
            if (call.Arguments.Contains("list-purchases"))
                return new ProcessResult { ExitCode = 0, StdOut = "{\"apps\":[{\"id\":101,\"name\":\"CachedApp\",\"bundleId\":\"com.test.cached\"}]}" };
            return new ProcessResult { ExitCode = 0, StdOut = "{}" };
        });

        h.Auth.LoginAsync("first@example.com", "pw").GetAwaiter().GetResult();
        var loaded = h.Download.ListPurchasesAsync(includeAllHistory: true).GetAwaiter().GetResult();
        AssertEqual(loaded.Success, true, "Loaded purchases for first account");
        AssertEqual(h.Download.TryGetCachedFullPurchases(out var cached1, out var email1), true, "Cache warm for first account");
        AssertEqual(email1, "first@example.com", "Cache email matches first account");
        AssertEqual(cached1.Count, 1, "Cache contains 1 app");

        // InvalidateSession clears cache.
        h.Auth.InvalidateSession();
        AssertEqual(h.Download.TryGetCachedFullPurchases(out _, out _), false, "InvalidateSession clears purchases cache");

        // Populate again, then switch account -> cache cleared.
        activeEmail = "first@example.com";
        h.Auth.LoginAsync("first@example.com", "pw").GetAwaiter().GetResult();
        h.Download.ListPurchasesAsync(includeAllHistory: true).GetAwaiter().GetResult();
        AssertEqual(h.Download.TryGetCachedFullPurchases(out _, out _), true, "Cache warm again");

        activeEmail = "second@example.com";
        h.Auth.LoginAsync("second@example.com", "pw").GetAwaiter().GetResult();
        AssertEqual(h.Download.TryGetCachedFullPurchases(out _, out _), false, "Switching account clears purchases cache");

        // Populate for second account, then LogoutAsync -> cache cleared.
        h.Download.ListPurchasesAsync(includeAllHistory: true).GetAwaiter().GetResult();
        AssertEqual(h.Download.TryGetCachedFullPurchases(out _, out _), true, "Cache warm for second account");
        h.Auth.LogoutAsync().GetAwaiter().GetResult();
        AssertEqual(h.Download.TryGetCachedFullPurchases(out _, out _), false, "LogoutAsync clears purchases cache");
    }

    private static void TestPurchasesCacheDoesNotWriteUnderSwitchedAccount()
    {
        TestHarness? holder = null;
        var switched = false;
        holder = new TestHarness(call =>
        {
            if (call.Arguments.Contains("auth") && call.Arguments.Contains("login"))
            {
                var email = switched ? "second@example.com" : "first@example.com";
                return new ProcessResult { ExitCode = 0, StdOut = $"{{\"email\":\"{email}\"}}" };
            }
            if (call.Arguments.Contains("list-purchases"))
            {
                // Simulate account switch completing while list-purchases for first@example.com is in flight.
                if (!switched)
                {
                    switched = true;
                    holder!.Auth.LoginAsync("second@example.com", "pw").GetAwaiter().GetResult();
                }
                return new ProcessResult { ExitCode = 0, StdOut = "{\"apps\":[{\"id\":101,\"name\":\"FirstAccountApp\",\"bundleId\":\"com.test.first\"}]}" };
            }
            return new ProcessResult { ExitCode = 0, StdOut = "{}" };
        });

        using var h = holder;
        h.Auth.LoginAsync("first@example.com", "pw").GetAwaiter().GetResult();
        var loaded = h.Download.ListPurchasesAsync(includeAllHistory: true).GetAwaiter().GetResult();
        AssertEqual(loaded.Success, true, "In-flight list-purchases still returned data");
        AssertEqual(h.Download.TryGetCachedFullPurchases(out _, out _), false, "First account purchases must NOT be cached under second account");
    }

    private static void TestListPurchasesAllUsesYearlyRangesAndReportsProgress()
    {
        var currentYear = Math.Max(2008, DateTime.UtcNow.Year);
        var expectedYears = currentYear - 2008 + 1;
        var reported = new List<PurchaseLoadProgress>();
        var syncProgress = new ImmediateProgress<PurchaseLoadProgress>(p => reported.Add(p));

        using var h = new TestHarness(call =>
        {
            if (call.Arguments.Contains("auth") && call.Arguments.Contains("login"))
                return new ProcessResult { ExitCode = 0, StdOut = "{\"email\":\"range@example.com\"}" };

            if (call.Arguments.Contains("list-purchases"))
            {
                var rangeIdx = call.Arguments.ToList().IndexOf("--range");
                if (rangeIdx >= 0 && rangeIdx + 1 < call.Arguments.Count)
                {
                    var range = call.Arguments[rangeIdx + 1];
                    if (range == "2024-all")
                        return new ProcessResult { ExitCode = 0, StdOut = "{\"apps\":[{\"id\":1,\"name\":\"OldApp\",\"bundleId\":\"com.test.one\",\"purchaseDate\":\"2024-05-01T00:00:00Z\"},{\"id\":2,\"name\":\"App2024\",\"bundleId\":\"com.test.two\",\"purchaseDate\":\"2024-03-01T00:00:00Z\"}]}" };
                    if (range == "2025-all")
                        return new ProcessResult { ExitCode = 0, StdOut = "{\"apps\":[{\"id\":1,\"name\":\"NewerApp\",\"bundleId\":\"com.test.one\",\"purchaseDate\":\"2025-07-10T00:00:00Z\"}]}" };
                    return new ProcessResult { ExitCode = 0, StdOut = "{\"apps\":[]}" };
                }
            }
            return new ProcessResult { ExitCode = 0, StdOut = "{}" };
        });

        h.Auth.LoginAsync("range@example.com", "pw").GetAwaiter().GetResult();
        var res = h.Download.ListPurchasesAsync(includeAllHistory: true, progress: syncProgress).GetAwaiter().GetResult();
        AssertEqual(res.Success, true, "Yearly range list-purchases succeeded");
        AssertEqual(res.Apps.Count, 2, "Deduplicated across years");
        AssertEqual(res.Apps.First(a => a.AppStoreId == 1).Name, "NewerApp", "Kept newer purchase date entry");
        AssertEqual(reported.Any(p => p.TotalYears == expectedYears && p.CompletedYears == expectedYears && p.LoadedCount == 2), true, "Progress reached totalYears with accurate count");
        AssertEqual(reported.Any(p => p.CurrentYear == 2024), true, "Progress reported year 2024");
        AssertEqual(h.Runner.Calls.Count(c => c.Arguments.Contains("--range")), expectedYears, "Called --range once per year");
        AssertEqual(h.Download.TryGetCachedFullPurchases(out var cached, out _), true, "Clean full yearly scan populates cache");
        AssertEqual(cached.Count, 2, "Cached count matches full yearly scan");
    }

    private static void TestListPurchasesAllFallsBackWhenRangeUnsupported()
    {
        using var h = new TestHarness(call =>
        {
            if (call.Arguments.Contains("auth") && call.Arguments.Contains("login"))
                return new ProcessResult { ExitCode = 0, StdOut = "{\"email\":\"fallback@example.com\"}" };

            if (call.Arguments.Contains("list-purchases"))
            {
                if (call.Arguments.Contains("--range"))
                    return new ProcessResult { ExitCode = 1, StdErr = "Error: unknown flag: --range" };
                if (call.Arguments.Contains("--all"))
                    return new ProcessResult { ExitCode = 0, StdOut = "{\"apps\":[{\"id\":77,\"name\":\"FallbackApp\",\"bundleId\":\"com.test.fb\"}]}" };
            }
            return new ProcessResult { ExitCode = 0, StdOut = "{}" };
        });

        h.Auth.LoginAsync("fallback@example.com", "pw").GetAwaiter().GetResult();
        var res = h.Download.ListPurchasesAsync(includeAllHistory: true).GetAwaiter().GetResult();
        AssertEqual(res.Success, true, "Fallback to --all succeeded");
        AssertEqual(res.Apps.Count, 1, "Fallback returned app from --all");
        AssertEqual(h.Runner.Calls.Any(c => c.Arguments.Contains("--all")), true, "Executed --all fallback");
    }

    private static void TestListPurchasesAllSurvivesSingleYearFailure()
    {
        using var h = new TestHarness(call =>
        {
            if (call.Arguments.Contains("auth") && call.Arguments.Contains("login"))
                return new ProcessResult { ExitCode = 0, StdOut = "{\"email\":\"partial@example.com\"}" };

            if (call.Arguments.Contains("list-purchases"))
            {
                var rangeIdx = call.Arguments.ToList().IndexOf("--range");
                if (rangeIdx >= 0 && rangeIdx + 1 < call.Arguments.Count)
                {
                    var range = call.Arguments[rangeIdx + 1];
                    if (range == "2020-all")
                        return new ProcessResult { ExitCode = 1, StdErr = "HTTP 500 internal server error" };
                    if (range == "2023-all")
                        return new ProcessResult { ExitCode = 0, StdOut = "{\"apps\":[{\"id\":42,\"name\":\"KeptApp\",\"bundleId\":\"com.test.kept\"}]}" };
                    return new ProcessResult { ExitCode = 0, StdOut = "{\"apps\":[]}" };
                }
            }
            return new ProcessResult { ExitCode = 0, StdOut = "{}" };
        });

        h.Auth.LoginAsync("partial@example.com", "pw").GetAwaiter().GetResult();
        var res = h.Download.ListPurchasesAsync(includeAllHistory: true).GetAwaiter().GetResult();
        AssertEqual(res.Success, true, "Survived single failed year");
        AssertEqual(res.Apps.Count, 1, "Preserved successful year app");
        AssertEqual(res.Apps[0].AppStoreId, 42L, "Returned KeptApp");
        AssertEqual(h.Download.TryGetCachedFullPurchases(out _, out _), false, "Partial yearly scan must NOT poison full-purchases cache");
    }

    private static void TestListPurchasesAllAbortsEarlyOnRateLimit()
    {
        using var h = new TestHarness(call =>
        {
            if (call.Arguments.Contains("auth") && call.Arguments.Contains("login"))
                return new ProcessResult { ExitCode = 0, StdOut = "{\"email\":\"ratelimit@example.com\"}" };

            if (call.Arguments.Contains("list-purchases"))
                return new ProcessResult { ExitCode = 1, StdErr = "list-purchases failed for 2026-all: HTTP 429 Too Many Requests" };

            return new ProcessResult { ExitCode = 0, StdOut = "{}" };
        });

        h.Auth.LoginAsync("ratelimit@example.com", "pw").GetAwaiter().GetResult();
        var res = h.Download.ListPurchasesAsync(includeAllHistory: true).GetAwaiter().GetResult();
        AssertEqual(res.Success, false, "Rate limit fails yearly scan");
        AssertEqual(h.Runner.Calls.Count(c => c.Arguments.Contains("--range")), 1, "Aborts immediately after HTTP 429 instead of hitting 19 years");
    }

    private static void TestListPurchasesAllAbortsEarlyOnHardNetworkFailure()
    {
        using var h = new TestHarness(call =>
        {
            if (call.Arguments.Contains("auth") && call.Arguments.Contains("login"))
                return new ProcessResult { ExitCode = 0, StdOut = "{\"email\":\"offline@example.com\"}" };

            if (call.Arguments.Contains("list-purchases"))
                return new ProcessResult { ExitCode = 1, StdErr = "Could not resolve host: buy.itunes.apple.com" };

            return new ProcessResult { ExitCode = 0, StdOut = "{}" };
        });

        h.Auth.LoginAsync("offline@example.com", "pw").GetAwaiter().GetResult();
        var res = h.Download.ListPurchasesAsync(includeAllHistory: true).GetAwaiter().GetResult();
        AssertEqual(res.Success, false, "Offline hard network failure fails yearly scan");
        AssertEqual(h.Runner.Calls.Count(c => c.Arguments.Contains("--range")), 2, "Aborts after 2 consecutive hard network failures instead of hitting 19 years");
    }

    private sealed class ImmediateProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private static void AssertEqual<T>(T actual, T expected, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(actual, expected))
            throw new Exception($"Assertion failed: {message}. Expected: '{expected}', Actual: '{actual}'");
    }
}
